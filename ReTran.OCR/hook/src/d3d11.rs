//! D3D11 swapchain detours and bounded, nonblocking staging readback.

use std::{
    cell::Cell,
    ffi::c_void,
    mem::{size_of, transmute_copy},
    ptr::null_mut,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicPtr, Ordering},
    },
};

use windows::{
    Win32::{
        Foundation::{E_FAIL, E_INVALIDARG, HMODULE, S_FALSE, S_OK},
        Graphics::{
            Direct3D::D3D_DRIVER_TYPE_HARDWARE,
            Direct3D11::{
                D3D11_ASYNC_GETDATA_DONOTFLUSH, D3D11_CPU_ACCESS_READ,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT, D3D11_MAP_READ, D3D11_MAPPED_SUBRESOURCE,
                D3D11_QUERY_DESC, D3D11_QUERY_EVENT, D3D11_SDK_VERSION, D3D11_TEXTURE2D_DESC,
                D3D11_USAGE_STAGING, D3D11CreateDeviceAndSwapChain, ID3D11Device,
                ID3D11DeviceContext, ID3D11Query, ID3D11Texture2D,
            },
            Dxgi::{
                Common::{DXGI_FORMAT, DXGI_FORMAT_B8G8R8A8_UNORM},
                DXGI_ERROR_DEVICE_REMOVED, DXGI_ERROR_DEVICE_RESET, DXGI_PRESENT,
                DXGI_PRESENT_PARAMETERS, DXGI_SWAP_CHAIN_DESC, DXGI_SWAP_EFFECT_FLIP_DISCARD,
                DXGI_USAGE_RENDER_TARGET_OUTPUT, IDXGIAdapter, IDXGISwapChain1,
            },
        },
        System::{
            Memory::{PAGE_EXECUTE_READWRITE, PAGE_PROTECTION_FLAGS, VirtualProtect},
            Performance::QueryPerformanceFrequency,
        },
    },
    core::{HRESULT, Interface},
};

use crate::{
    control::{
        BackendApi, BackendState, Control, ControlError, RequestedState, SharedFrameMap,
        TerminalStatus, qpc,
    },
    dll::ffi_guard,
    protocol::{FrameMapLayout, ProtocolError},
};

#[cfg(test)]
use crate::ring::FrameRing;

const READBACK_SLOTS: usize = 3;
const PRESENT_SLOT: usize = 8;
const GET_DESC_SLOT: usize = 12;
const RESIZE_BUFFERS_SLOT: usize = 13;
const PRESENT1_SLOT: usize = 22;

// Test-only, inert unless both variables are present. The delay happens immediately
// before the real staging Map so live acceptance can exercise a bounded readback stall.
const TEST_READBACK_STALL_DELAY_MS_ENV: &str = "RETRAN_HOOK_TEST_MAP_DELAY_MS";
const TEST_READBACK_STALL_COUNT_ENV: &str = "RETRAN_HOOK_TEST_MAP_DELAY_COUNT";
const MAX_TEST_READBACK_STALL_MS: u64 = 5_000;
const MAX_TEST_READBACK_STALL_COUNT: u64 = 100;

type PresentFn = unsafe extern "system" fn(*mut c_void, u32, DXGI_PRESENT) -> HRESULT;
type Present1Fn = unsafe extern "system" fn(
    *mut c_void,
    u32,
    DXGI_PRESENT,
    *const DXGI_PRESENT_PARAMETERS,
) -> HRESULT;
type ResizeBuffersFn =
    unsafe extern "system" fn(*mut c_void, u32, u32, u32, DXGI_FORMAT, u32) -> HRESULT;

#[link(name = "user32")]
unsafe extern "system" {
    #[link_name = "CreateWindowExW"]
    fn create_window_ex_w(
        extended_style: u32,
        class_name: *const u16,
        window_name: *const u16,
        style: u32,
        x: i32,
        y: i32,
        width: i32,
        height: i32,
        parent: *mut c_void,
        menu: *mut c_void,
        instance: *mut c_void,
        parameter: *const c_void,
    ) -> *mut c_void;
    #[link_name = "DestroyWindow"]
    fn destroy_window(hwnd: *mut c_void) -> i32;
    #[cfg(test)]
    #[link_name = "IsWindow"]
    fn is_window(hwnd: *mut c_void) -> i32;
}

static ORIGINAL_PRESENT: AtomicPtr<c_void> = AtomicPtr::new(null_mut());
static ORIGINAL_PRESENT1: AtomicPtr<c_void> = AtomicPtr::new(null_mut());
static ORIGINAL_RESIZE_BUFFERS: AtomicPtr<c_void> = AtomicPtr::new(null_mut());
static DETOURS_INSTALLED: AtomicBool = AtomicBool::new(false);
#[cfg(test)]
static PANIC_AFTER_ORIGINAL: AtomicBool = AtomicBool::new(false);
static SESSION: Mutex<Option<Session>> = Mutex::new(None);

#[derive(Clone, Copy)]
struct SessionToken {
    generation: u64,
    nonce: [u8; 16],
}

#[derive(Clone, Copy)]
struct ProtectionRecord {
    entry: usize,
    previous: PAGE_PROTECTION_FLAGS,
}

static PROTECTION_RECORDS: Mutex<Vec<ProtectionRecord>> = Mutex::new(Vec::new());

struct ReadbackRing {
    pending: [Option<i64>; READBACK_SLOTS],
    dropped: u64,
}

impl ReadbackRing {
    fn new() -> Self {
        Self {
            pending: [None; READBACK_SLOTS],
            dropped: 0,
        }
    }

    fn submit(&mut self, timestamp_qpc: i64) -> Option<usize> {
        if let Some((slot, pending)) = self
            .pending
            .iter_mut()
            .enumerate()
            .find(|(_, pending)| pending.is_none())
        {
            *pending = Some(timestamp_qpc);
            return Some(slot);
        }
        self.dropped = self.dropped.saturating_add(1);
        None
    }

    fn poll_one(&mut self, slot: usize, status: HRESULT) -> Result<Option<i64>, HRESULT> {
        let Some(pending) = self.pending.get_mut(slot) else {
            return Err(E_INVALIDARG);
        };
        if status == S_FALSE {
            return Ok(None);
        }
        let timestamp = pending.take();
        if status == S_OK {
            Ok(timestamp)
        } else if status.is_err() {
            Err(status)
        } else {
            Ok(None)
        }
    }

    fn cancel(&mut self, slot: usize) {
        if let Some(pending) = self.pending.get_mut(slot) {
            *pending = None;
        }
    }

    fn invalidate(&mut self) {
        self.pending = [None; READBACK_SLOTS];
    }
}

struct RealSlot {
    staging: ID3D11Texture2D,
    query: ID3D11Query,
}

struct RealSession {
    control: Arc<Control>,
    target_hwnd: i64,
    capture_fps: u32,
    qpc_frequency: i64,
    enabled: bool,
    active: bool,
    width: u32,
    height: u32,
    device: Option<ID3D11Device>,
    context: Option<ID3D11DeviceContext>,
    slots: [Option<RealSlot>; READBACK_SLOTS],
    readback: ReadbackRing,
    frame_map: Option<SharedFrameMap>,
    next_capture_qpc: i64,
    test_readback_stall_delay: std::time::Duration,
    test_readback_stall_remaining: u64,
}

impl RealSession {
    fn new(control: Arc<Control>) -> Result<Self, ControlError> {
        let snapshot = control.snapshot()?;
        let mut qpc_frequency = 0;
        // SAFETY: qpc_frequency is writable for the duration of the call.
        unsafe { QueryPerformanceFrequency(&mut qpc_frequency) }?;
        if qpc_frequency <= 0 {
            return Err(ProtocolError::InvalidMetadata("QPC frequency").into());
        }
        control.set_backend_api(BackendApi::D3d11);
        control.set_state(BackendState::Initializing);
        let (test_readback_stall_delay, test_readback_stall_remaining) =
            test_readback_stall_from_env();
        Ok(Self {
            control,
            target_hwnd: snapshot.target_hwnd,
            capture_fps: snapshot.capture_fps,
            qpc_frequency,
            enabled: true,
            active: false,
            width: 0,
            height: 0,
            device: None,
            context: None,
            slots: std::array::from_fn(|_| None),
            readback: ReadbackRing::new(),
            frame_map: None,
            next_capture_qpc: 0,
            test_readback_stall_delay,
            test_readback_stall_remaining,
        })
    }

    fn disable(&mut self) {
        self.enabled = false;
        self.active = false;
        self.readback.invalidate();
        self.slots = std::array::from_fn(|_| None);
        self.frame_map = None;
        self.context = None;
        self.device = None;
    }

    fn attach_frame_map(&mut self) -> Result<(), ControlError> {
        self.attach_frame_map_with(SharedFrameMap::open)
    }

    fn attach_frame_map_with(
        &mut self,
        open: fn(Arc<Control>) -> Result<SharedFrameMap, ControlError>,
    ) -> Result<(), ControlError> {
        let frame_map = match open(self.control.clone()) {
            Ok(frame_map) => frame_map,
            Err(ControlError::Protocol(ProtocolError::FrameMapCapacity)) => {
                return self.reenter_frame_map_resize();
            }
            Err(error) => return Err(error),
        };
        let capacity = frame_map.capacity();
        if self.width > capacity.width || self.height > capacity.height {
            return self.reenter_frame_map_resize();
        }
        self.frame_map = Some(frame_map);
        self.active = true;
        self.control.set_state(BackendState::Active);
        Ok(())
    }

    fn reenter_frame_map_resize(&mut self) -> Result<(), ControlError> {
        self.frame_map = None;
        self.active = false;
        let snapshot = self.control.snapshot()?;
        if snapshot.requested_state != RequestedState::Enabled
            || snapshot.terminal_status != TerminalStatus::None
        {
            return Ok(());
        }
        let layout = FrameMapLayout::new(snapshot.required_width, snapshot.required_height)?;
        self.control
            .set_required(layout, BackendState::ResizeRequired)
    }

    fn ensure_geometry(
        &mut self,
        this: *mut c_void,
        desc: &DXGI_SWAP_CHAIN_DESC,
    ) -> Result<(), ControlError> {
        let width = desc.BufferDesc.Width;
        let height = desc.BufferDesc.Height;
        let layout = FrameMapLayout::new(width, height)?;
        if width == self.width && height == self.height && self.slots.iter().all(Option::is_some) {
            return Ok(());
        }

        self.active = false;
        self.readback.invalidate();
        self.slots = std::array::from_fn(|_| None);
        self.width = width;
        self.height = height;
        self.device = Some(get_device(this)?);
        self.context = Some(
            // SAFETY: the device is a live COM interface returned by the swapchain.
            unsafe {
                self.device
                    .as_ref()
                    .expect("device assigned above")
                    .GetImmediateContext()?
            },
        );
        self.create_slots(desc)?;

        let needs_larger_map = self.frame_map.as_ref().is_some_and(|frame_map| {
            let capacity = frame_map.capacity();
            width > capacity.width || height > capacity.height
        });
        if needs_larger_map {
            self.frame_map = None;
            self.control
                .set_required(layout, BackendState::ResizeRequired)?;
        } else if self.frame_map.is_none() {
            self.control
                .set_required(layout, BackendState::AwaitingFrameMap)?;
        } else {
            self.active = true;
            self.control.set_state(BackendState::Active);
        }
        Ok(())
    }

    fn create_slots(&mut self, desc: &DXGI_SWAP_CHAIN_DESC) -> Result<(), ControlError> {
        if desc.SampleDesc.Count != 1 {
            return Err(ProtocolError::InvalidMetadata("multisampled back buffer").into());
        }
        let texture_desc = D3D11_TEXTURE2D_DESC {
            Width: desc.BufferDesc.Width,
            Height: desc.BufferDesc.Height,
            MipLevels: 1,
            ArraySize: 1,
            Format: DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc: desc.SampleDesc,
            Usage: D3D11_USAGE_STAGING,
            BindFlags: 0,
            CPUAccessFlags: D3D11_CPU_ACCESS_READ.0 as u32,
            MiscFlags: 0,
        };
        let query_desc = D3D11_QUERY_DESC {
            Query: D3D11_QUERY_EVENT,
            MiscFlags: 0,
        };
        let device = self.device.as_ref().expect("device initialized");
        for slot in &mut self.slots {
            let mut staging = None;
            let mut query = None;
            // SAFETY: descriptors are initialized and output pointers are valid;
            // no initial texture data is supplied.
            unsafe {
                device.CreateTexture2D(&texture_desc, None, Some(&mut staging))?;
                device.CreateQuery(&query_desc, Some(&mut query))?;
            }
            *slot = Some(RealSlot {
                staging: staging.ok_or(ProtocolError::InvalidMetadata("staging texture"))?,
                query: query.ok_or(ProtocolError::InvalidMetadata("event query"))?,
            });
        }
        Ok(())
    }

    fn present(&mut self, this: *mut c_void, desc: &DXGI_SWAP_CHAIN_DESC, timestamp_qpc: i64) {
        if !self.enabled {
            return;
        }
        if let Err(error) = self.ensure_geometry(this, desc) {
            self.fail_control_error(error);
            return;
        }
        if !self.active || self.frame_map.is_none() {
            return;
        }
        for slot in 0..READBACK_SLOTS {
            if self.readback.pending[slot].is_none() {
                continue;
            }
            let status = self.query_status(slot);
            match self.readback.poll_one(slot, status) {
                Ok(Some(timestamp)) => {
                    if let Err(error) = self.complete_readback(slot, timestamp) {
                        self.fail_control_error(error);
                        return;
                    }
                }
                Ok(None) => {}
                Err(hresult) => {
                    let terminal = if is_device_error(hresult) {
                        TerminalStatus::DeviceLost
                    } else {
                        TerminalStatus::ProtocolError
                    };
                    self.control.fail(terminal, hresult);
                    self.disable();
                    return;
                }
            }
        }

        if timestamp_qpc < self.next_capture_qpc {
            return;
        }
        let interval = self.capture_interval_qpc();
        self.next_capture_qpc = timestamp_qpc.saturating_add(interval);
        let Some(slot) = self.readback.submit(timestamp_qpc) else {
            self.control.record_drop();
            return;
        };
        if let Err(hresult) = self.submit_copy(this, slot) {
            self.readback.cancel(slot);
            if is_device_error(hresult) {
                self.control.fail(TerminalStatus::DeviceLost, hresult);
                self.disable();
            }
        }
    }

    fn capture_interval_qpc(&self) -> i64 {
        (self.qpc_frequency / i64::from(self.capture_fps)).max(1)
    }

    fn fail_control_error(&mut self, error: ControlError) {
        self.control
            .fail(control_error_terminal(&error), error.hresult());
        self.disable();
    }

    fn query_status(&self, slot: usize) -> HRESULT {
        let (Some(context), Some(slot)) = (&self.context, &self.slots[slot]) else {
            return E_FAIL;
        };
        // SAFETY: both COM interfaces are live. A null/zero output requests only
        // event status and DONOTFLUSH guarantees this poll never drains the GPU.
        unsafe {
            (Interface::vtable(context).GetData)(
                Interface::as_raw(context),
                Interface::as_raw(&slot.query),
                null_mut(),
                0,
                D3D11_ASYNC_GETDATA_DONOTFLUSH.0 as u32,
            )
        }
    }

    fn submit_copy(&self, this: *mut c_void, slot: usize) -> Result<(), HRESULT> {
        let back_buffer = get_back_buffer(this)?;
        let slot = self.slots[slot].as_ref().ok_or(E_FAIL)?;
        let context = self.context.as_ref().ok_or(E_FAIL)?;
        // SAFETY: back buffer and staging have identical checked geometry and
        // format. End records completion after the copy on the same context.
        unsafe {
            context.CopySubresourceRegion(&slot.staging, 0, 0, 0, 0, &back_buffer, 0, None);
            context.End(&slot.query);
        }
        Ok(())
    }

    fn complete_readback(&mut self, slot: usize, timestamp_qpc: i64) -> Result<(), ControlError> {
        if let Some(delay) = self.take_test_readback_stall() {
            std::thread::sleep(delay);
        }
        let context = self
            .context
            .as_ref()
            .ok_or_else(|| windows::core::Error::from_hresult(E_FAIL))?;
        let slot = self.slots[slot]
            .as_ref()
            .ok_or_else(|| windows::core::Error::from_hresult(E_FAIL))?;
        let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
        // SAFETY: the event query completed and staging was created for READ.
        unsafe { context.Map(&slot.staging, 0, D3D11_MAP_READ, 0, Some(&mut mapped))? };
        let copy_result = copy_mapped_rows(&mapped, self.width, self.height);
        // SAFETY: every successful Map above is balanced exactly once here,
        // including malformed pointer/pitch and allocation-failure paths.
        unsafe { context.Unmap(&slot.staging, 0) };
        let pixels = copy_result?;
        let published = self
            .frame_map
            .as_mut()
            .ok_or(ProtocolError::InvalidMetadata("frame map"))?
            .publish(self.width, self.height, timestamp_qpc, &pixels)?;
        if let Some(sequence) = published {
            self.control
                .record_readback(sequence, qpc().unwrap_or(timestamp_qpc));
        }
        Ok(())
    }

    fn prepare_resize(&mut self, this: *mut c_void) {
        if !self.enabled || !is_consented(this, self.target_hwnd) {
            return;
        }
        self.active = false;
        self.readback.invalidate();
        self.slots = std::array::from_fn(|_| None);
        self.width = 0;
        self.height = 0;
    }

    fn finish_resize(&mut self, this: *mut c_void, result: HRESULT) {
        if !self.enabled || result.is_err() || !is_consented(this, self.target_hwnd) {
            if self.enabled {
                self.active = self.frame_map.is_some();
            }
            return;
        }
        // The next Present reads the resulting descriptor and performs the
        // capacity/generation handshake before any new write.
        self.next_capture_qpc = 0;
    }
}

fn parse_test_readback_stall(
    delay: Option<&str>,
    count: Option<&str>,
) -> (std::time::Duration, u64) {
    let delay_ms = delay
        .and_then(|value| value.parse::<u64>().ok())
        .unwrap_or(0)
        .min(MAX_TEST_READBACK_STALL_MS);
    let mut remaining = count
        .and_then(|value| value.parse::<u64>().ok())
        .unwrap_or(0)
        .min(MAX_TEST_READBACK_STALL_COUNT);
    if delay_ms == 0 {
        remaining = 0;
    }
    (std::time::Duration::from_millis(delay_ms), remaining)
}

fn test_readback_stall_from_env() -> (std::time::Duration, u64) {
    parse_test_readback_stall(
        std::env::var(TEST_READBACK_STALL_DELAY_MS_ENV).ok().as_deref(),
        std::env::var(TEST_READBACK_STALL_COUNT_ENV).ok().as_deref(),
    )
}

impl RealSession {
    fn take_test_readback_stall(&mut self) -> Option<std::time::Duration> {
        if self.test_readback_stall_remaining == 0 {
            return None;
        }
        self.test_readback_stall_remaining -= 1;
        Some(self.test_readback_stall_delay)
    }
}

#[cfg(test)]
struct TestSession {
    control: Arc<Control>,
    backend: TestBackend,
}

#[cfg(test)]
struct TestBackend {
    target_hwnd: i64,
    active: bool,
    readback: ReadbackRing,
    ring: FrameRing,
    query_results: [HRESULT; READBACK_SLOTS],
    pixels: Vec<u8>,
    published: Vec<Vec<u8>>,
    scheduled_hwnds: Vec<i64>,
    observed_markers: Vec<u32>,
    present_completed_sequences: Vec<(u64, u64)>,
    schedule_count: usize,
    panic_on_present: bool,
    resize_invalidations: usize,
}

#[cfg(test)]
impl TestBackend {
    fn new(_control: Arc<Control>, target_hwnd: i64) -> Self {
        Self {
            target_hwnd,
            active: true,
            readback: ReadbackRing::new(),
            ring: FrameRing::new(
                2,
                2,
                7,
                [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15],
            )
            .unwrap(),
            query_results: [S_FALSE; READBACK_SLOTS],
            pixels: vec![37; 16],
            published: Vec::new(),
            scheduled_hwnds: Vec::new(),
            observed_markers: Vec::new(),
            present_completed_sequences: Vec::new(),
            schedule_count: 0,
            panic_on_present: false,
            resize_invalidations: 0,
        }
    }

    fn present(
        &mut self,
        control: &Control,
        completed_sequence: u64,
        desc_hwnd: i64,
        marker: u32,
        timestamp_qpc: i64,
    ) {
        if self.panic_on_present {
            panic!("injected unit-test capture panic");
        }
        if !self.active || desc_hwnd != self.target_hwnd {
            return;
        }
        self.present_completed_sequences.push((
            completed_sequence,
            control.present_completed_sequence_for_test(),
        ));
        for slot in 0..READBACK_SLOTS {
            if let Ok(Some(timestamp)) = self.readback.poll_one(slot, self.query_results[slot]) {
                if let Ok(Some(sequence)) = self.ring.publish(2, 2, timestamp, &self.pixels) {
                    self.published.push(self.pixels.clone());
                    control.record_publication(sequence);
                    control.record_readback(sequence, qpc().unwrap_or(timestamp));
                }
            }
        }
        if self.readback.submit(timestamp_qpc).is_some() {
            self.schedule_count += 1;
            self.scheduled_hwnds.push(desc_hwnd);
            self.observed_markers.push(marker);
        }
    }
}

enum Session {
    Real(RealSession),
    #[cfg(test)]
    Test(TestSession),
}

pub(crate) fn enable_session(control: Arc<Control>) -> Result<(), ControlError> {
    let snapshot = control.snapshot()?;
    if !DETOURS_INSTALLED.load(Ordering::Acquire) {
        install_detours(snapshot.target_hwnd)?;
    }
    let session = RealSession::new(control)?;
    *lock_session() = Some(Session::Real(session));
    Ok(())
}

pub(crate) fn attach_frame_map(control: &Arc<Control>) -> Result<(), ControlError> {
    let mut guard = lock_session();
    match guard.as_mut() {
        Some(Session::Real(session)) if same_session(&session.control, control) => {
            session.attach_frame_map()
        }
        _ => Ok(()),
    }
}

pub(crate) fn disable_session(control: &Arc<Control>, dormant: bool) {
    let generation = control
        .snapshot()
        .ok()
        .map(|snapshot| snapshot.session_generation);
    let mut guard = lock_session();
    let matches = match guard.as_ref() {
        Some(Session::Real(session)) => {
            Some(
                session
                    .control
                    .snapshot()
                    .ok()
                    .map(|snapshot| snapshot.session_generation),
            ) == Some(generation)
        }
        #[cfg(test)]
        Some(Session::Test(session)) => {
            std::ptr::eq(Arc::as_ptr(&session.control), Arc::as_ptr(control))
        }
        None => false,
    };
    if matches {
        if let Some(Session::Real(session)) = guard.as_mut() {
            session.disable();
        }
        *guard = None;
        if dormant {
            control.set_state(BackendState::Dormant);
        }
    }
}

pub(crate) fn disable_after_panic() {
    let mut guard = lock_session();
    match guard.as_mut() {
        Some(Session::Real(session)) => {
            session.control.fail(TerminalStatus::BackendPanic, E_FAIL);
            session.disable();
        }
        #[cfg(test)]
        Some(Session::Test(session)) => {
            session.control.fail(TerminalStatus::BackendPanic, E_FAIL);
            session.backend.active = false;
            session.backend.readback.invalidate();
        }
        None => {}
    }
}

fn same_session(left: &Arc<Control>, right: &Arc<Control>) -> bool {
    match (left.snapshot(), right.snapshot()) {
        (Ok(left), Ok(right)) => {
            left.session_generation == right.session_generation
                && left.session_nonce == right.session_nonce
        }
        _ => false,
    }
}

fn lock_session() -> std::sync::MutexGuard<'static, Option<Session>> {
    SESSION.lock().unwrap_or_else(|error| error.into_inner())
}

unsafe extern "system" fn present_detour(
    this: *mut c_void,
    sync_interval: u32,
    flags: DXGI_PRESENT,
) -> HRESULT {
    let original_result = Cell::new(None);
    ffi_guard(
        || {
            let token = before_present(this);
            // SAFETY: installation stored the exact original vtable signature.
            let result = unsafe { call_original_present(this, sync_interval, flags) };
            original_result.set(Some(result));
            after_present_result(this, result, token);
            result
        },
        || {
            disable_after_panic();
            original_result.get().unwrap_or_else(|| {
                // SAFETY: capture panicked before the first original call.
                unsafe { call_original_present(this, sync_interval, flags) }
            })
        },
        E_FAIL,
    )
}

unsafe extern "system" fn present1_detour(
    this: *mut c_void,
    sync_interval: u32,
    flags: DXGI_PRESENT,
    present_parameters: *const DXGI_PRESENT_PARAMETERS,
) -> HRESULT {
    let original_result = Cell::new(None);
    ffi_guard(
        || {
            let token = before_present(this);
            // SAFETY: every argument is forwarded unchanged to the exact original ABI.
            let result =
                unsafe { call_original_present1(this, sync_interval, flags, present_parameters) };
            original_result.set(Some(result));
            after_present_result(this, result, token);
            result
        },
        || {
            disable_after_panic();
            original_result.get().unwrap_or_else(|| {
                // SAFETY: capture panicked before the first original call.
                unsafe { call_original_present1(this, sync_interval, flags, present_parameters) }
            })
        },
        E_FAIL,
    )
}

unsafe extern "system" fn resize_buffers_detour(
    this: *mut c_void,
    buffer_count: u32,
    width: u32,
    height: u32,
    new_format: DXGI_FORMAT,
    swap_chain_flags: u32,
) -> HRESULT {
    let original_result = Cell::new(None);
    ffi_guard(
        || {
            let token = before_resize(this);
            // SAFETY: all arguments are forwarded unchanged after our owned
            // back-buffer-independent readback resources are invalidated.
            let result = unsafe {
                call_original_resize_buffers(
                    this,
                    buffer_count,
                    width,
                    height,
                    new_format,
                    swap_chain_flags,
                )
            };
            original_result.set(Some(result));
            after_resize(this, result, token);
            result
        },
        || {
            disable_after_panic();
            original_result.get().unwrap_or_else(|| {
                // SAFETY: capture panicked before the first original call.
                unsafe {
                    call_original_resize_buffers(
                        this,
                        buffer_count,
                        width,
                        height,
                        new_format,
                        swap_chain_flags,
                    )
                }
            })
        },
        E_FAIL,
    )
}

fn before_present(this: *mut c_void) -> Option<SessionToken> {
    let mut guard = lock_session();
    let Some(session) = guard.as_mut() else {
        return None;
    };
    let token = match &*session {
        Session::Real(session) => session_token(&session.control),
        #[cfg(test)]
        Session::Test(session) => session_token(&session.control),
    };
    match session {
        Session::Real(session) => {
            let completed_sequence = session.control.record_detour_call();
            if !session.enabled
                || !matches!(
                    session.control.requested_state(),
                    Ok(RequestedState::Enabled)
                )
            {
                return token;
            }
            let Ok(desc) = swapchain_desc(this) else {
                return token;
            };
            if desc.OutputWindow.0 as i64 != session.target_hwnd {
                return token;
            }
            if desc.BufferDesc.Format != DXGI_FORMAT_B8G8R8A8_UNORM {
                session
                    .control
                    .fail(TerminalStatus::UnsupportedFormat, E_INVALIDARG);
                session.disable();
                return token;
            }
            let started = qpc().unwrap_or(0);
            session.present(this, &desc, started);
            session
                .control
                .record_present_duration(completed_sequence, qpc().unwrap_or(started) - started);
            session.control.heartbeat(started);
        }
        #[cfg(test)]
        Session::Test(session) => {
            let completed_sequence = session.control.record_detour_call();
            if !session.backend.active
                || !matches!(
                    session.control.requested_state(),
                    Ok(RequestedState::Enabled)
                )
            {
                return token;
            }
            let Ok(desc) = swapchain_desc(this) else {
                return token;
            };
            if desc.BufferDesc.Format != DXGI_FORMAT_B8G8R8A8_UNORM
                && desc.OutputWindow.0 as i64 == session.backend.target_hwnd
            {
                session
                    .control
                    .fail(TerminalStatus::UnsupportedFormat, E_INVALIDARG);
                session.backend.active = false;
                return token;
            }
            let started = qpc().unwrap_or(0);
            session.backend.present(
                &session.control,
                completed_sequence,
                desc.OutputWindow.0 as i64,
                desc.BufferDesc.RefreshRate.Numerator,
                started,
            );
            session
                .control
                .record_present_duration(completed_sequence, qpc().unwrap_or(started) - started);
        }
    }
    token
}

fn after_present_result(this: *mut c_void, result: HRESULT, token: Option<SessionToken>) {
    #[cfg(test)]
    if PANIC_AFTER_ORIGINAL.swap(false, Ordering::AcqRel) {
        panic!("injected post-original unit-test panic");
    }
    if !result.is_err() {
        return;
    }
    let mut guard = lock_session();
    match guard.as_mut() {
        Some(Session::Real(session))
            if session.enabled
                && session_matches(&session.control, token)
                && is_consented(this, session.target_hwnd) =>
        {
            session.control.record_native_error(result);
            if is_device_error(result) {
                session.control.fail(TerminalStatus::DeviceLost, result);
                session.disable();
            }
        }
        #[cfg(test)]
        Some(Session::Test(session)) if session_matches(&session.control, token) => {
            session.control.record_native_error(result);
            if is_device_error(result) {
                session.control.fail(TerminalStatus::DeviceLost, result);
                session.backend.active = false;
            }
        }
        _ => {}
    }
}

fn before_resize(this: *mut c_void) -> Option<SessionToken> {
    let mut guard = lock_session();
    let token = match guard.as_ref() {
        Some(Session::Real(session)) => session_token(&session.control),
        #[cfg(test)]
        Some(Session::Test(session)) => session_token(&session.control),
        None => None,
    };
    match guard.as_mut() {
        Some(Session::Real(session)) => session.prepare_resize(this),
        #[cfg(test)]
        Some(Session::Test(session)) if is_consented(this, session.backend.target_hwnd) => {
            session.backend.active = false;
            session.backend.readback.invalidate();
            session.backend.resize_invalidations += 1;
        }
        _ => {}
    }
    token
}

fn after_resize(this: *mut c_void, result: HRESULT, token: Option<SessionToken>) {
    let mut guard = lock_session();
    if result.is_err() {
        match guard.as_mut() {
            Some(Session::Real(session))
                if session.enabled
                    && session_matches(&session.control, token)
                    && is_consented(this, session.target_hwnd) =>
            {
                session.control.record_native_error(result);
                if is_device_error(result) {
                    session.control.fail(TerminalStatus::DeviceLost, result);
                    session.disable();
                }
            }
            #[cfg(test)]
            Some(Session::Test(session)) if session_matches(&session.control, token) => {
                session.control.record_native_error(result);
                if is_device_error(result) {
                    session.control.fail(TerminalStatus::DeviceLost, result);
                    session.backend.active = false;
                }
            }
            _ => {}
        }
    }
    if let Some(Session::Real(session)) = guard.as_mut() {
        if session_matches(&session.control, token) {
            session.finish_resize(this, result);
        }
    }
}

fn session_token(control: &Control) -> Option<SessionToken> {
    control.snapshot().ok().map(|snapshot| SessionToken {
        generation: snapshot.session_generation,
        nonce: snapshot.session_nonce,
    })
}

fn session_matches(control: &Control, token: Option<SessionToken>) -> bool {
    let Some(token) = token else {
        return false;
    };
    control.snapshot().is_ok_and(|snapshot| {
        snapshot.session_generation == token.generation && snapshot.session_nonce == token.nonce
    })
}

fn control_error_terminal(error: &ControlError) -> TerminalStatus {
    match error {
        ControlError::Hresult(hresult) if is_device_error(*hresult) => TerminalStatus::DeviceLost,
        _ => TerminalStatus::ProtocolError,
    }
}

fn is_consented(this: *mut c_void, target_hwnd: i64) -> bool {
    swapchain_desc(this).is_ok_and(|desc| desc.OutputWindow.0 as i64 == target_hwnd)
}

fn is_device_error(hresult: HRESULT) -> bool {
    hresult == DXGI_ERROR_DEVICE_REMOVED || hresult == DXGI_ERROR_DEVICE_RESET
}

unsafe fn call_original_present(
    this: *mut c_void,
    sync_interval: u32,
    flags: DXGI_PRESENT,
) -> HRESULT {
    let pointer = ORIGINAL_PRESENT.load(Ordering::Acquire);
    if pointer.is_null() {
        return E_FAIL;
    }
    // SAFETY: installation stores only the exact native function pointer type.
    let original: PresentFn = unsafe { transmute_copy(&pointer) };
    // SAFETY: arguments are the detour's unchanged native arguments.
    unsafe { original(this, sync_interval, flags) }
}

unsafe fn call_original_present1(
    this: *mut c_void,
    sync_interval: u32,
    flags: DXGI_PRESENT,
    parameters: *const DXGI_PRESENT_PARAMETERS,
) -> HRESULT {
    let pointer = ORIGINAL_PRESENT1.load(Ordering::Acquire);
    if pointer.is_null() {
        return E_FAIL;
    }
    // SAFETY: installation stores only the exact native function pointer type.
    let original: Present1Fn = unsafe { transmute_copy(&pointer) };
    // SAFETY: arguments, including the caller's parameter pointer, are unchanged.
    unsafe { original(this, sync_interval, flags, parameters) }
}

unsafe fn call_original_resize_buffers(
    this: *mut c_void,
    buffer_count: u32,
    width: u32,
    height: u32,
    new_format: DXGI_FORMAT,
    flags: u32,
) -> HRESULT {
    let pointer = ORIGINAL_RESIZE_BUFFERS.load(Ordering::Acquire);
    if pointer.is_null() {
        return E_FAIL;
    }
    // SAFETY: installation stores only the exact native function pointer type.
    let original: ResizeBuffersFn = unsafe { transmute_copy(&pointer) };
    // SAFETY: every native argument is forwarded unchanged.
    unsafe { original(this, buffer_count, width, height, new_format, flags) }
}

struct DiscoveryWindow(*mut c_void);

impl DiscoveryWindow {
    fn new() -> Result<Self, ControlError> {
        let class_name: Vec<u16> = "Static\0".encode_utf16().collect();
        let window_name: Vec<u16> = "ReTran.Hook.Discovery\0".encode_utf16().collect();
        // SAFETY: strings are NUL-terminated, the built-in Static class needs no
        // module handle, and WS_POPUP without WS_VISIBLE keeps the helper hidden.
        let hwnd = unsafe {
            create_window_ex_w(
                0,
                class_name.as_ptr(),
                window_name.as_ptr(),
                0x8000_0000,
                0,
                0,
                16,
                16,
                null_mut(),
                null_mut(),
                null_mut(),
                std::ptr::null(),
            )
        };
        if hwnd.is_null() {
            return Err(windows::core::Error::from_thread().into());
        }
        Ok(Self(hwnd))
    }
}

impl Drop for DiscoveryWindow {
    fn drop(&mut self) {
        if !self.0.is_null() {
            // SAFETY: this owner drops on the same worker that created the HWND.
            unsafe { destroy_window(self.0) };
        }
    }
}

fn with_discovery_window<R>(
    operation: impl FnOnce(*mut c_void) -> Result<R, ControlError>,
) -> Result<R, ControlError> {
    let window = DiscoveryWindow::new()?;
    let result = operation(window.0);
    // The helper is destroyed after the operation on success, error, or panic;
    // COM discovery values inside the operation have their own RAII cleanup.
    drop(window);
    result
}

fn install_detours(_target_hwnd: i64) -> Result<(), ControlError> {
    with_discovery_window(|helper_hwnd| {
        let mut desc = DXGI_SWAP_CHAIN_DESC::default();
        desc.BufferDesc.Width = 16;
        desc.BufferDesc.Height = 16;
        desc.BufferDesc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.SampleDesc.Count = 1;
        desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        desc.BufferCount = 2;
        // Discovery must never target the consented/game HWND, which may already
        // own a flip swapchain. Real capture still checks the consented HWND.
        desc.OutputWindow = windows::Win32::Foundation::HWND(helper_hwnd);
        desc.Windowed = true.into();
        desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        let mut swapchain = None;
        let mut device = None;
        let mut context = None;
        // SAFETY: the temporary swapchain is created on the hidden worker-owned
        // helper and all output COM objects remain alive through vtable discovery.
        unsafe {
            D3D11CreateDeviceAndSwapChain(
                None::<&IDXGIAdapter>,
                D3D_DRIVER_TYPE_HARDWARE,
                HMODULE(null_mut()),
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                None,
                D3D11_SDK_VERSION,
                Some(&desc),
                Some(&mut swapchain),
                Some(&mut device),
                None,
                Some(&mut context),
            )?;
        }
        let swapchain = swapchain.ok_or(ProtocolError::InvalidMetadata("discovery swapchain"))?;
        let swapchain1 = swapchain.cast::<IDXGISwapChain1>().ok();
        let base = Interface::as_raw(&swapchain);
        // SAFETY: the live base COM object begins with its native vtable pointer.
        let base_vtable = unsafe { object_vtable(base) };
        if let Some(swapchain1) = &swapchain1 {
            // SAFETY: the live derived COM object also begins with its vtable pointer.
            let derived_vtable = unsafe { object_vtable(Interface::as_raw(swapchain1)) };
            if base_vtable != derived_vtable {
                return Err(ProtocolError::InvalidMetadata("split DXGI vtables").into());
            }
        }
        // SAFETY: every slot index/signature is fixed by the IDXGISwapChain[1] ABI.
        unsafe {
            install_vtable_entry(
                base_vtable,
                PRESENT_SLOT,
                present_detour as *mut c_void,
                &ORIGINAL_PRESENT,
            )?;
            install_vtable_entry(
                base_vtable,
                RESIZE_BUFFERS_SLOT,
                resize_buffers_detour as *mut c_void,
                &ORIGINAL_RESIZE_BUFFERS,
            )?;
            if swapchain1.is_some() {
                install_vtable_entry(
                    base_vtable,
                    PRESENT1_SLOT,
                    present1_detour as *mut c_void,
                    &ORIGINAL_PRESENT1,
                )?;
            }
        }
        // Success cleanup is explicit; early errors use the same COM RAII drops.
        drop(swapchain1);
        drop(swapchain);
        if let Some(context) = &context {
            // SAFETY: the helper context is live and no discovery frame is bound.
            unsafe {
                context.ClearState();
                context.Flush();
            }
        }
        drop(context);
        drop(device);
        Ok(())
    })?;
    DETOURS_INSTALLED.store(true, Ordering::Release);
    Ok(())
}

unsafe fn install_vtable_entry(
    vtable: *mut *mut c_void,
    slot: usize,
    replacement: *mut c_void,
    original: &AtomicPtr<c_void>,
) -> Result<(), ControlError> {
    // SAFETY: the caller upholds the vtable contract and VirtualProtect is the
    // production protection primitive with the same native signature.
    unsafe {
        install_vtable_entry_with(
            vtable,
            slot,
            replacement,
            original,
            |address, size, protection, previous| {
                VirtualProtect(address, size, protection, previous)
            },
        )
    }
}

unsafe fn install_vtable_entry_with(
    vtable: *mut *mut c_void,
    slot: usize,
    replacement: *mut c_void,
    original: &AtomicPtr<c_void>,
    mut protect: impl FnMut(
        *const c_void,
        usize,
        PAGE_PROTECTION_FLAGS,
        *mut PAGE_PROTECTION_FLAGS,
    ) -> windows::core::Result<()>,
) -> Result<(), ControlError> {
    // SAFETY: the caller guarantees a live vtable with this slot.
    let entry = unsafe { vtable.add(slot) };
    // SAFETY: entry is readable for one function pointer.
    let original_pointer = unsafe { entry.read() };
    if original_pointer.is_null() {
        return Err(ProtocolError::InvalidMetadata("null vtable entry").into());
    }
    restore_vtable_protection(entry.cast(), &mut protect)?;
    if original_pointer == replacement {
        // A prior partial install already preserved this original; retrying
        // must never record our own detour as the original and recurse.
        return Ok(());
    }
    original.store(original_pointer, Ordering::Release);
    let mut previous = Default::default();
    // SAFETY: the entry is one pointer in this process's vtable; protection is
    // restored immediately after the aligned pointer write.
    protect(
        entry.cast(),
        size_of::<*mut c_void>(),
        PAGE_EXECUTE_READWRITE,
        &mut previous,
    )?;
    lock_protection_records().push(ProtectionRecord {
        entry: entry as usize,
        previous,
    });
    // SAFETY: VirtualProtect made this exact aligned entry writable.
    unsafe { entry.write_volatile(replacement) };
    // SAFETY: previous was returned by VirtualProtect for the same range.
    let restored = protect(
        entry.cast(),
        size_of::<*mut c_void>(),
        previous,
        &mut previous,
    );
    if restored.is_ok() {
        lock_protection_records().retain(|record| record.entry != entry as usize);
    }
    restored?;
    Ok(())
}

fn lock_protection_records() -> std::sync::MutexGuard<'static, Vec<ProtectionRecord>> {
    PROTECTION_RECORDS
        .lock()
        .unwrap_or_else(|error| error.into_inner())
}

fn restore_vtable_protection(
    entry: *mut c_void,
    protect: &mut impl FnMut(
        *const c_void,
        usize,
        PAGE_PROTECTION_FLAGS,
        *mut PAGE_PROTECTION_FLAGS,
    ) -> windows::core::Result<()>,
) -> Result<(), ControlError> {
    let previous = lock_protection_records()
        .iter()
        .find(|record| record.entry == entry as usize)
        .map(|record| record.previous);
    if let Some(previous) = previous {
        let mut ignored = Default::default();
        protect(
            entry.cast(),
            size_of::<*mut c_void>(),
            previous,
            &mut ignored,
        )?;
        lock_protection_records().retain(|record| record.entry != entry as usize);
    }
    Ok(())
}

unsafe fn object_vtable(object: *mut c_void) -> *mut *mut c_void {
    // SAFETY: the caller supplies a live COM interface pointer.
    unsafe { *object.cast::<*mut *mut c_void>() }
}

fn swapchain_desc(this: *mut c_void) -> Result<DXGI_SWAP_CHAIN_DESC, HRESULT> {
    let mut desc = DXGI_SWAP_CHAIN_DESC::default();
    // SAFETY: IDXGISwapChain::GetDesc is slot twelve and this is a live swapchain.
    let get_desc: unsafe extern "system" fn(*mut c_void, *mut DXGI_SWAP_CHAIN_DESC) -> HRESULT =
        unsafe { vtable_fn(this, GET_DESC_SLOT) };
    // SAFETY: desc is writable and this is the exact native signature.
    let result = unsafe { get_desc(this, &mut desc) };
    if result.is_err() {
        Err(result)
    } else {
        Ok(desc)
    }
}

fn get_device(this: *mut c_void) -> Result<ID3D11Device, HRESULT> {
    let mut device = null_mut();
    // SAFETY: IDXGIDeviceSubObject::GetDevice is slot seven.
    let get_device: unsafe extern "system" fn(
        *mut c_void,
        *const windows::core::GUID,
        *mut *mut c_void,
    ) -> HRESULT = unsafe { vtable_fn(this, 7) };
    // SAFETY: IID and output storage match the native GetDevice signature.
    let result = unsafe { get_device(this, &ID3D11Device::IID, &mut device) };
    if result.is_err() || device.is_null() {
        return Err(if result.is_err() { result } else { E_FAIL });
    }
    // SAFETY: GetDevice returned one owned ID3D11Device reference.
    Ok(unsafe { ID3D11Device::from_raw(device) })
}

fn get_back_buffer(this: *mut c_void) -> Result<ID3D11Texture2D, HRESULT> {
    let mut texture = null_mut();
    // SAFETY: IDXGISwapChain::GetBuffer is slot nine.
    let get_buffer: unsafe extern "system" fn(
        *mut c_void,
        u32,
        *const windows::core::GUID,
        *mut *mut c_void,
    ) -> HRESULT = unsafe { vtable_fn(this, 9) };
    // SAFETY: buffer zero, the texture IID, and output storage are valid.
    let result = unsafe { get_buffer(this, 0, &ID3D11Texture2D::IID, &mut texture) };
    if result.is_err() || texture.is_null() {
        return Err(if result.is_err() { result } else { E_FAIL });
    }
    // SAFETY: GetBuffer returned one owned ID3D11Texture2D reference.
    Ok(unsafe { ID3D11Texture2D::from_raw(texture) })
}

unsafe fn vtable_fn<T>(object: *mut c_void, slot: usize) -> T {
    assert_eq!(size_of::<T>(), size_of::<*mut c_void>());
    // SAFETY: callers provide a live COM object and its exact slot signature.
    let vtable = unsafe { object_vtable(object) };
    // SAFETY: the caller guarantees this slot exists.
    let pointer = unsafe { *vtable.add(slot) };
    // SAFETY: the size check and exact-signature contract validate the copy.
    unsafe { transmute_copy(&pointer) }
}

fn copy_mapped_rows(
    mapped: &D3D11_MAPPED_SUBRESOURCE,
    width: u32,
    height: u32,
) -> Result<Vec<u8>, ControlError> {
    let row_bytes = usize::try_from(
        width
            .checked_mul(4)
            .ok_or(ProtocolError::ArithmeticOverflow)?,
    )
    .map_err(|_| ProtocolError::ArithmeticOverflow)?;
    let payload_bytes = row_bytes
        .checked_mul(height as usize)
        .ok_or(ProtocolError::ArithmeticOverflow)?;
    if mapped.pData.is_null() || (mapped.RowPitch as usize) < row_bytes {
        return Err(ProtocolError::InvalidMetadata("mapped readback").into());
    }
    let mut pixels = Vec::new();
    pixels
        .try_reserve_exact(payload_bytes)
        .map_err(|_| ProtocolError::AllocationFailed)?;
    pixels.resize(payload_bytes, 0);
    for row in 0..height as usize {
        // SAFETY: Map exposes at least RowPitch bytes per row; source and
        // destination row ranges were checked against width/height arithmetic.
        unsafe {
            std::ptr::copy_nonoverlapping(
                mapped
                    .pData
                    .cast::<u8>()
                    .add(row * mapped.RowPitch as usize),
                pixels.as_mut_ptr().add(row * row_bytes),
                row_bytes,
            );
        }
    }
    Ok(pixels)
}

#[cfg(test)]
fn with_test_session<R>(action: impl FnOnce(&mut TestSession) -> R) -> R {
    let mut guard = SESSION.lock().unwrap_or_else(|error| error.into_inner());
    match guard.as_mut().expect("test session installed") {
        Session::Test(session) => action(session),
        _ => unreachable!(),
    }
}

#[cfg(test)]
mod tests {
    #![allow(non_snake_case)]

    use super::*;
    use std::{ffi::c_void, mem::transmute, ptr::null_mut, sync::Mutex as StdMutex};
    use windows::Win32::{
        Foundation::HWND,
        Graphics::{
            Direct3D11::D3D11_MAP,
            Dxgi::{
                Common::{DXGI_FORMAT, DXGI_FORMAT_B8G8R8A8_UNORM},
                DXGI_SWAP_CHAIN_DESC,
            },
        },
        System::Memory::{PAGE_PROTECTION_FLAGS, PAGE_READWRITE},
    };

    static TEST_GATE: StdMutex<()> = StdMutex::new(());
    static REPLACE_SESSION_IN_ORIGINAL: AtomicBool = AtomicBool::new(false);

    fn maybe_replace_session_in_original() {
        if !REPLACE_SESSION_IN_ORIGINAL.swap(false, Ordering::AcqRel) {
            return;
        }
        let mut replacement = Control::new_test(0x1234);
        replacement.set_session_identity_for_test(8, [9; 16]);
        install_session(&Arc::new(replacement), 0x1234);
    }

    #[repr(C)]
    struct FakeSwapChain {
        vtable: *mut *mut c_void,
        desc: DXGI_SWAP_CHAIN_DESC,
        present_result: HRESULT,
        present1_result: HRESULT,
        resize_result: HRESULT,
        get_device_result: HRESULT,
        device: *mut c_void,
        resize_calls: usize,
        last_resize: Option<(u32, u32, u32, DXGI_FORMAT, u32)>,
        present_calls: usize,
        present1_calls: usize,
        last_sync: u32,
        last_flags: u32,
        last_parameters: usize,
    }

    impl FakeSwapChain {
        fn new(vtable: *mut *mut c_void, hwnd: i64, format: DXGI_FORMAT) -> Self {
            let mut desc = DXGI_SWAP_CHAIN_DESC::default();
            desc.OutputWindow = HWND(hwnd as *mut c_void);
            desc.BufferDesc.Width = 2;
            desc.BufferDesc.Height = 2;
            desc.BufferDesc.Format = format;
            Self {
                vtable,
                desc,
                present_result: S_OK,
                present1_result: S_OK,
                resize_result: S_OK,
                get_device_result: E_FAIL,
                device: null_mut(),
                resize_calls: 0,
                last_resize: None,
                present_calls: 0,
                present1_calls: 0,
                last_sync: 0,
                last_flags: 0,
                last_parameters: 0,
            }
        }

        fn present(&mut self, sync: u32, flags: u32) -> HRESULT {
            // SAFETY: the fake vtable has the exact native Present signature at slot eight.
            unsafe {
                let present: unsafe extern "system" fn(*mut c_void, u32, DXGI_PRESENT) -> HRESULT =
                    transmute(*self.vtable.add(8));
                present((self as *mut Self).cast(), sync, DXGI_PRESENT(flags))
            }
        }

        fn present1(
            &mut self,
            sync: u32,
            flags: u32,
            parameters: *const DXGI_PRESENT_PARAMETERS,
        ) -> HRESULT {
            // SAFETY: the fake vtable has the exact native Present1 signature at slot twenty-two.
            unsafe {
                let present: unsafe extern "system" fn(
                    *mut c_void,
                    u32,
                    DXGI_PRESENT,
                    *const DXGI_PRESENT_PARAMETERS,
                ) -> HRESULT = transmute(*self.vtable.add(22));
                present(
                    (self as *mut Self).cast(),
                    sync,
                    DXGI_PRESENT(flags),
                    parameters,
                )
            }
        }

        fn resize_buffers(
            &mut self,
            buffer_count: u32,
            width: u32,
            height: u32,
            format: DXGI_FORMAT,
            flags: u32,
        ) -> HRESULT {
            // SAFETY: the fake vtable has the exact native ResizeBuffers ABI at slot thirteen.
            unsafe {
                let resize: unsafe extern "system" fn(
                    *mut c_void,
                    u32,
                    u32,
                    u32,
                    DXGI_FORMAT,
                    u32,
                ) -> HRESULT = transmute(*self.vtable.add(13));
                resize(
                    (self as *mut Self).cast(),
                    buffer_count,
                    width,
                    height,
                    format,
                    flags,
                )
            }
        }
    }

    unsafe extern "system" fn fake_present(
        this: *mut c_void,
        sync: u32,
        flags: DXGI_PRESENT,
    ) -> HRESULT {
        // SAFETY: every call comes from FakeSwapChain::present on a live fake object.
        let this = unsafe { &mut *this.cast::<FakeSwapChain>() };
        this.present_calls += 1;
        this.desc.BufferDesc.RefreshRate.Numerator = 99;
        this.last_sync = sync;
        this.last_flags = flags.0 as u32;
        maybe_replace_session_in_original();
        this.present_result
    }

    unsafe extern "system" fn fake_present1(
        this: *mut c_void,
        sync: u32,
        flags: DXGI_PRESENT,
        parameters: *const DXGI_PRESENT_PARAMETERS,
    ) -> HRESULT {
        // SAFETY: every call comes from FakeSwapChain::present1 on a live fake object.
        let this = unsafe { &mut *this.cast::<FakeSwapChain>() };
        this.present1_calls += 1;
        this.last_sync = sync;
        this.last_flags = flags.0 as u32;
        this.last_parameters = parameters as usize;
        maybe_replace_session_in_original();
        this.present1_result
    }

    unsafe extern "system" fn fake_resize_buffers(
        this: *mut c_void,
        buffer_count: u32,
        width: u32,
        height: u32,
        format: DXGI_FORMAT,
        flags: u32,
    ) -> HRESULT {
        // SAFETY: every call comes from FakeSwapChain::resize_buffers on a live fake object.
        let this = unsafe { &mut *this.cast::<FakeSwapChain>() };
        this.resize_calls += 1;
        this.last_resize = Some((buffer_count, width, height, format, flags));
        maybe_replace_session_in_original();
        this.resize_result
    }

    unsafe extern "system" fn fake_get_device(
        this: *mut c_void,
        _iid: *const windows::core::GUID,
        device: *mut *mut c_void,
    ) -> HRESULT {
        // SAFETY: the fake object and output pointer are live for this GetDevice call.
        unsafe {
            let swapchain = this.cast::<FakeSwapChain>();
            *device = (*swapchain).device;
            (*swapchain).get_device_result
        }
    }

    unsafe extern "system" fn fake_get_desc(
        this: *mut c_void,
        desc: *mut DXGI_SWAP_CHAIN_DESC,
    ) -> HRESULT {
        // SAFETY: the fake object and writable descriptor outlive this call.
        unsafe {
            *desc = (*this.cast::<FakeSwapChain>()).desc;
        }
        S_OK
    }

    struct FakeVtable {
        entries: Vec<*mut c_void>,
    }

    impl FakeVtable {
        fn new() -> Self {
            let mut entries = vec![null_mut(); 23];
            entries[7] = fake_get_device as *mut c_void;
            entries[8] = fake_present as *mut c_void;
            entries[12] = fake_get_desc as *mut c_void;
            entries[13] = fake_resize_buffers as *mut c_void;
            entries[22] = fake_present1 as *mut c_void;
            Self { entries }
        }

        fn as_ptr(&mut self) -> *mut *mut c_void {
            self.entries.as_mut_ptr()
        }
    }

    unsafe extern "system" fn fake_com_add_ref(_this: *mut c_void) -> u32 {
        1
    }

    unsafe extern "system" fn fake_com_release(_this: *mut c_void) -> u32 {
        0
    }

    unsafe extern "system" fn fake_create_texture2d(
        this: *mut c_void,
        _desc: *const D3D11_TEXTURE2D_DESC,
        _initial_data: *const c_void,
        staging: *mut *mut c_void,
    ) -> HRESULT {
        // SAFETY: this is the fake device's exact CreateTexture2D ABI.
        unsafe {
            *staging = null_mut();
            (*this.cast::<FakeDevice>()).create_texture_result
        }
    }

    unsafe extern "system" fn fake_get_immediate_context(
        this: *mut c_void,
        context: *mut *mut c_void,
    ) {
        // SAFETY: this is the fake device's exact GetImmediateContext ABI.
        unsafe {
            *context = (*this.cast::<FakeDevice>()).context;
        }
    }

    unsafe extern "system" fn fake_map(
        this: *mut c_void,
        _resource: *mut c_void,
        _subresource: u32,
        _map_type: D3D11_MAP,
        _flags: u32,
        _mapped: *mut D3D11_MAPPED_SUBRESOURCE,
    ) -> HRESULT {
        // SAFETY: this is the fake context's exact Map ABI.
        unsafe { (*this.cast::<FakeContext>()).map_result }
    }

    #[repr(C)]
    struct FakeDevice {
        vtable: *mut *mut c_void,
        entries: Vec<*mut c_void>,
        context: *mut c_void,
        create_texture_result: HRESULT,
    }

    impl FakeDevice {
        fn new(context: *mut c_void, create_texture_result: HRESULT) -> Self {
            let mut entries = vec![null_mut(); 41];
            entries[1] = fake_com_add_ref as *mut c_void;
            entries[2] = fake_com_release as *mut c_void;
            entries[5] = fake_create_texture2d as *mut c_void;
            entries[40] = fake_get_immediate_context as *mut c_void;
            let vtable = entries.as_mut_ptr();
            Self {
                vtable,
                entries,
                context,
                create_texture_result,
            }
        }
    }

    #[repr(C)]
    struct FakeContext {
        vtable: *mut *mut c_void,
        entries: Vec<*mut c_void>,
        map_result: HRESULT,
    }

    impl FakeContext {
        fn new(map_result: HRESULT) -> Self {
            let mut entries = vec![null_mut(); 16];
            entries[1] = fake_com_add_ref as *mut c_void;
            entries[2] = fake_com_release as *mut c_void;
            entries[14] = fake_map as *mut c_void;
            let vtable = entries.as_mut_ptr();
            Self {
                vtable,
                entries,
                map_result,
            }
        }
    }

    #[repr(C)]
    struct FakeResource {
        vtable: *mut *mut c_void,
        entries: Vec<*mut c_void>,
    }

    impl FakeResource {
        fn new() -> Self {
            let mut entries = vec![null_mut(); 3];
            entries[1] = fake_com_add_ref as *mut c_void;
            entries[2] = fake_com_release as *mut c_void;
            let vtable = entries.as_mut_ptr();
            Self { vtable, entries }
        }
    }

    struct DetourGuard {
        vtable: *mut *mut c_void,
        present: *mut c_void,
        present1: *mut c_void,
        resize: *mut c_void,
    }

    impl DetourGuard {
        fn install(vtable: *mut *mut c_void) -> Self {
            // SAFETY: the fake vtable owns 23 writable entries for the whole guard lifetime.
            unsafe {
                let guard = Self {
                    vtable,
                    present: *vtable.add(8),
                    present1: *vtable.add(22),
                    resize: *vtable.add(13),
                };
                ORIGINAL_PRESENT.store(guard.present, std::sync::atomic::Ordering::Release);
                ORIGINAL_PRESENT1.store(guard.present1, std::sync::atomic::Ordering::Release);
                ORIGINAL_RESIZE_BUFFERS.store(guard.resize, std::sync::atomic::Ordering::Release);
                *vtable.add(8) = present_detour as *mut c_void;
                *vtable.add(22) = present1_detour as *mut c_void;
                *vtable.add(13) = resize_buffers_detour as *mut c_void;
                guard
            }
        }
    }

    impl Drop for DetourGuard {
        fn drop(&mut self) {
            // SAFETY: tests hold TEST_GATE and the fake vtable remains alive.
            unsafe {
                *self.vtable.add(8) = self.present;
                *self.vtable.add(22) = self.present1;
                *self.vtable.add(13) = self.resize;
            }
            ORIGINAL_PRESENT.store(null_mut(), std::sync::atomic::Ordering::Release);
            ORIGINAL_PRESENT1.store(null_mut(), std::sync::atomic::Ordering::Release);
            ORIGINAL_RESIZE_BUFFERS.store(null_mut(), std::sync::atomic::Ordering::Release);
            *SESSION.lock().unwrap_or_else(|error| error.into_inner()) = None;
        }
    }

    fn install_session(control: &Arc<Control>, target_hwnd: i64) {
        let backend = TestBackend::new(control.clone(), target_hwnd);
        *SESSION.lock().unwrap_or_else(|error| error.into_inner()) =
            Some(Session::Test(TestSession {
                control: control.clone(),
                backend,
            }));
    }

    #[test]
    fn DiscoveryWindow_NeverUsesConsentedHwndAndIsDestroyedOnSuccessAndError() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        for succeeds in [true, false] {
            let target_hwnd = 0x1234;
            let helper = Cell::new(null_mut());
            let result = with_discovery_window(|hwnd| {
                helper.set(hwnd);
                assert_ne!(target_hwnd, hwnd as i64);
                if succeeds {
                    Ok(())
                } else {
                    Err(ProtocolError::InvalidMetadata("injected discovery failure").into())
                }
            });

            assert_eq!(succeeds, result.is_ok());
            assert!(!helper.get().is_null());
            // DestroyWindow must run on the creating worker thread on both paths.
            assert_eq!(0, unsafe { is_window(helper.get()) });
        }
    }

    #[test]
    fn ExistingSwapchain_ConsentedHwnd_IsCaptured() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let temporary = FakeSwapChain::new(vtable.as_ptr(), 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        let mut existing = FakeSwapChain::new(temporary.vtable, 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        let _detours = DetourGuard::install(temporary.vtable);
        let control = Arc::new(Control::new_test(0x1234));
        install_session(&control, 0x1234);
        with_test_session(|session| session.backend.query_results = [S_OK; 3]);

        let _ = existing.present(0, 0);
        let _ = existing.present(0, 0);

        with_test_session(|session| {
            assert_eq!(session.backend.published.len(), 1);
            assert_eq!(session.backend.published[0], vec![37; 16]);
            assert_eq!(session.backend.scheduled_hwnds, [0x1234, 0x1234]);
        });
        assert_eq!(existing.present_calls, 2);
    }

    #[test]
    fn OtherSwapchain_IsNeverPublished() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let mut other = FakeSwapChain::new(vtable, 0x9999, DXGI_FORMAT_B8G8R8A8_UNORM);
        let mut consented = FakeSwapChain::new(vtable, 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        let _detours = DetourGuard::install(vtable);
        let control = Arc::new(Control::new_test(0x1234));
        install_session(&control, 0x1234);
        with_test_session(|session| session.backend.query_results = [S_OK; 3]);

        let _ = other.present(0, 0);
        let _ = other.present(0, 0);
        let _ = consented.present(0, 0);
        let _ = consented.present(0, 0);

        with_test_session(|session| {
            assert_eq!(session.backend.published.len(), 1);
            assert!(
                session
                    .backend
                    .scheduled_hwnds
                    .iter()
                    .all(|hwnd| *hwnd == 0x1234)
            );
            assert_eq!(session.backend.scheduled_hwnds.len(), 2);
        });
    }

    #[test]
    fn BusyReadback_DropsCaptureTick() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let mut swapchain = FakeSwapChain::new(vtable, 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        let _detours = DetourGuard::install(vtable);
        let control = Arc::new(Control::new_test(0x1234));
        install_session(&control, 0x1234);

        for _ in 0..4 {
            let _ = swapchain.present(0, 0);
        }

        with_test_session(|session| {
            assert_eq!(session.backend.schedule_count, 3);
            assert_eq!(session.backend.readback.dropped, 1);
            assert!(session.backend.published.is_empty());
            assert_eq!(
                session
                    .backend
                    .readback
                    .pending
                    .iter()
                    .filter(|slot| slot.is_some())
                    .count(),
                3
            );
        });
    }

    #[test]
    fn present_capture_reads_back_buffer_before_original() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let mut swapchain = FakeSwapChain::new(vtable, 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        swapchain.desc.BufferDesc.RefreshRate.Numerator = 41;
        let _detours = DetourGuard::install(vtable);
        let control = Arc::new(Control::new_test(0x1234));
        install_session(&control, 0x1234);

        let _ = swapchain.present(0, 0);
        swapchain.desc.BufferDesc.RefreshRate.Numerator = 41;
        let _ = swapchain.present(0, 0);

        with_test_session(|session| assert_eq!(session.backend.observed_markers, [41, 41]));
    }

    #[test]
    fn PresentMetrics_PreDuringPostCapture_BindDurationToCompletedCall() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let mut swapchain = FakeSwapChain::new(vtable, 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        let _detours = DetourGuard::install(vtable);
        let control = Arc::new(Control::new_test(0x1234));
        install_session(&control, 0x1234);

        assert_eq!(control.present_completed_sequence_for_test(), 0);
        let _ = swapchain.present(0, 0);
        with_test_session(|session| {
            assert_eq!(session.backend.present_completed_sequences, [(1, 0)]);
        });
        assert_eq!(control.present_completed_sequence_for_test(), 1);

        let _ = swapchain.present(0, 0);
        with_test_session(|session| {
            assert_eq!(
                session.backend.present_completed_sequences,
                [(1, 0), (2, 1)]
            );
        });
        assert_eq!(control.present_completed_sequence_for_test(), 2);
    }

    #[test]
    fn PresentFailure_StillCallsOriginal() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let mut swapchain = FakeSwapChain::new(vtable, 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        swapchain.present_result = HRESULT(0x8000_4005_u32 as i32);
        let _detours = DetourGuard::install(vtable);
        let control = Arc::new(Control::new_test(0x1234));
        install_session(&control, 0x1234);

        let result = swapchain.present(3, 0x42);

        assert_eq!(result, HRESULT(0x8000_4005_u32 as i32));
        assert_eq!(swapchain.present_calls, 1);
        assert_eq!(swapchain.last_sync, 3);
        assert_eq!(swapchain.last_flags, 0x42);
    }

    #[test]
    fn Present1_UsesOriginalReturn() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let mut swapchain = FakeSwapChain::new(vtable, 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        swapchain.present1_result = HRESULT(0x0002_0003);
        let _detours = DetourGuard::install(vtable);
        let control = Arc::new(Control::new_test(0x1234));
        install_session(&control, 0x1234);
        let parameters = DXGI_PRESENT_PARAMETERS::default();

        let result = swapchain.present1(2, 0x18, &parameters);

        assert_eq!(result, HRESULT(0x0002_0003));
        assert_eq!(swapchain.present1_calls, 1);
        assert_eq!(swapchain.last_sync, 2);
        assert_eq!(swapchain.last_flags, 0x18);
        assert_eq!(swapchain.last_parameters, &parameters as *const _ as usize);
    }

    #[test]
    fn UnsupportedFormat_IsTerminal() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let mut swapchain = FakeSwapChain::new(vtable, 0x1234, DXGI_FORMAT(28));
        let _detours = DetourGuard::install(vtable);
        let control = Arc::new(Control::new_test(0x1234));
        install_session(&control, 0x1234);

        let result = swapchain.present(0, 0);

        assert_eq!(result, S_OK);
        let snapshot = control.snapshot().unwrap();
        assert_eq!(snapshot.backend_state, crate::control::BackendState::Error);
        assert_eq!(
            snapshot.terminal_status,
            crate::control::TerminalStatus::UnsupportedFormat
        );
        assert_eq!(
            snapshot.requested_state,
            crate::control::RequestedState::Disabled
        );
        with_test_session(|session| {
            assert!(!session.backend.active);
            assert_eq!(session.backend.schedule_count, 0);
        });
    }

    #[test]
    fn Panic_DisablesBackendWithoutUnwind() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let mut swapchain = FakeSwapChain::new(vtable, 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        swapchain.present_result = HRESULT(0x0000_0001);
        let _detours = DetourGuard::install(vtable);
        let control = Arc::new(Control::new_test(0x1234));
        install_session(&control, 0x1234);
        with_test_session(|session| session.backend.panic_on_present = true);

        let result = swapchain.present(0, 0);
        let second = swapchain.present(0, 0);

        assert_eq!(result, HRESULT(1));
        assert_eq!(second, HRESULT(1));
        assert_eq!(swapchain.present_calls, 2);
        let snapshot = control.snapshot().unwrap();
        assert_eq!(snapshot.backend_state, crate::control::BackendState::Error);
        assert_eq!(
            snapshot.terminal_status,
            crate::control::TerminalStatus::BackendPanic
        );
        with_test_session(|session| assert!(!session.backend.active));
    }

    #[test]
    fn RequestedStop_SuppressesDetourCapture() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let mut swapchain = FakeSwapChain::new(vtable, 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        let _detours = DetourGuard::install(vtable);
        let control = Arc::new(Control::new_test(0x1234));
        install_session(&control, 0x1234);
        control.set_requested_for_test(crate::control::RequestedState::Stop);

        let result = swapchain.present(0, 0);

        assert_eq!(result, S_OK);
        assert_eq!(swapchain.present_calls, 1);
        with_test_session(|session| {
            assert_eq!(session.backend.schedule_count, 0);
            assert!(session.backend.published.is_empty());
        });
    }

    #[test]
    fn ResizeBuffers_ForwardsOriginalAndInvalidates() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let mut swapchain = FakeSwapChain::new(vtable, 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        swapchain.resize_result = HRESULT(0x0002_0003);
        let _detours = DetourGuard::install(vtable);
        let control = Arc::new(Control::new_test(0x1234));
        install_session(&control, 0x1234);
        let _ = swapchain.present(0, 0);

        let result = swapchain.resize_buffers(2, 640, 360, DXGI_FORMAT_B8G8R8A8_UNORM, 0x12);

        assert_eq!(result, HRESULT(0x0002_0003));
        assert_eq!(swapchain.resize_calls, 1);
        assert_eq!(
            swapchain.last_resize,
            Some((2, 640, 360, DXGI_FORMAT_B8G8R8A8_UNORM, 0x12))
        );
        with_test_session(|session| {
            assert_eq!(session.backend.resize_invalidations, 1);
            assert!(!session.backend.active);
            assert!(session.backend.readback.pending.iter().all(Option::is_none));
        });
    }

    #[test]
    fn NonDefaultCaptureFps_DrivesNativeCadence() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut control = Control::new_test(0x1234);
        control.set_capture_fps_for_test(23);
        let session = RealSession::new(Arc::new(control)).unwrap();

        assert_eq!(session.capture_fps, 23);
        assert_eq!(
            session.capture_interval_qpc(),
            (session.qpc_frequency / 23).max(1)
        );
        assert_ne!(
            session.capture_interval_qpc(),
            (session.qpc_frequency / 10).max(1)
        );
    }

    #[test]
    fn GetDevice_DeviceRemoved_IsDeviceLostOnProductionGeometryPath() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let mut swapchain = FakeSwapChain::new(vtable, 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        swapchain.get_device_result = DXGI_ERROR_DEVICE_REMOVED;
        let _detours = DetourGuard::install(vtable);
        let control = Arc::new(Control::new_test(0x1234));
        *SESSION.lock().unwrap_or_else(|error| error.into_inner()) =
            Some(Session::Real(RealSession::new(control.clone()).unwrap()));

        assert_eq!(swapchain.present(0, 0), S_OK);
        let snapshot = control.snapshot().unwrap();
        assert_eq!(snapshot.terminal_status, TerminalStatus::DeviceLost);
        assert_eq!(snapshot.requested_state, RequestedState::Disabled);
    }

    #[test]
    fn CreateTexture2D_DeviceReset_IsDeviceLostOnProductionGeometryPath() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut context = FakeContext::new(E_FAIL);
        let mut device = FakeDevice::new(
            (&mut context as *mut FakeContext).cast(),
            DXGI_ERROR_DEVICE_RESET,
        );
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let mut swapchain = FakeSwapChain::new(vtable, 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        swapchain.desc.SampleDesc.Count = 1;
        swapchain.get_device_result = S_OK;
        swapchain.device = (&mut device as *mut FakeDevice).cast();
        let _detours = DetourGuard::install(vtable);
        let control = Arc::new(Control::new_test(0x1234));
        *SESSION.lock().unwrap_or_else(|error| error.into_inner()) =
            Some(Session::Real(RealSession::new(control.clone()).unwrap()));

        assert_eq!(swapchain.present(0, 0), S_OK);
        let snapshot = control.snapshot().unwrap();
        assert_eq!(snapshot.terminal_status, TerminalStatus::DeviceLost);
        assert_eq!(snapshot.requested_state, RequestedState::Disabled);
    }

    #[test]
    fn Map_DeviceRemoved_IsDeviceLostOnProductionReadbackPath() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let control = Arc::new(Control::new_test(0x1234));
        let mut session = RealSession::new(control.clone()).unwrap();
        let mut context = FakeContext::new(DXGI_ERROR_DEVICE_REMOVED);
        let mut staging = FakeResource::new();
        let mut query = FakeResource::new();
        // SAFETY: each fake COM object has the required vtable and outlives its interface.
        unsafe {
            session.context = Some(ID3D11DeviceContext::from_raw(
                (&mut context as *mut FakeContext).cast(),
            ));
            session.slots[0] = Some(RealSlot {
                staging: ID3D11Texture2D::from_raw((&mut staging as *mut FakeResource).cast()),
                query: ID3D11Query::from_raw((&mut query as *mut FakeResource).cast()),
            });
        }
        session.width = 2;
        session.height = 2;

        let error = session.complete_readback(0, 100).unwrap_err();
        session.fail_control_error(error);

        let snapshot = control.snapshot().unwrap();
        assert_eq!(snapshot.terminal_status, TerminalStatus::DeviceLost);
        assert_eq!(snapshot.requested_state, RequestedState::Disabled);
    }

    #[test]
    fn TestReadbackStallSeam_IsBoundedAndOneShot() {
        assert_eq!(
            parse_test_readback_stall(Some("250"), Some("2")),
            (std::time::Duration::from_millis(250), 2)
        );
        assert_eq!(
            parse_test_readback_stall(None, Some("5")),
            (std::time::Duration::ZERO, 0)
        );
        assert_eq!(
            parse_test_readback_stall(Some("invalid"), Some("5")),
            (std::time::Duration::ZERO, 0)
        );
        assert_eq!(
            parse_test_readback_stall(Some("999999"), Some("999")),
            (
                std::time::Duration::from_millis(MAX_TEST_READBACK_STALL_MS),
                MAX_TEST_READBACK_STALL_COUNT
            )
        );

        let control = Arc::new(Control::new_test(0x1234));
        let mut session = RealSession::new(control).unwrap();
        session.test_readback_stall_delay = std::time::Duration::from_millis(250);
        session.test_readback_stall_remaining = 1;
        assert_eq!(
            session.take_test_readback_stall(),
            Some(std::time::Duration::from_millis(250))
        );
        assert_eq!(session.take_test_readback_stall(), None);
    }

    #[test]
    fn AttachFrameMap_InsufficientCapacity_ReentersResizeWithoutTerminal() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let control = Arc::new(Control::new_test(0x1234));
        control
            .set_required(FrameMapLayout::new(4, 4).unwrap(), BackendState::ResizeRequired)
            .unwrap();
        let mut session = RealSession::new(control.clone()).unwrap();
        session.width = 2;
        session.height = 2;

        let result = session.attach_frame_map_with(|_| {
            Err(ControlError::Protocol(ProtocolError::FrameMapCapacity))
        });

        assert!(result.is_ok());
        let snapshot = control.snapshot().unwrap();
        assert_eq!(snapshot.backend_state, BackendState::ResizeRequired);
        assert!(!snapshot.frame_map_ready);
        assert_eq!(snapshot.terminal_status, TerminalStatus::None);
        assert_eq!(snapshot.requested_state, RequestedState::Enabled);
        assert!(!session.active);
        assert!(session.frame_map.is_none());
    }

    #[test]
    fn AttachFrameMap_NonCapacityError_IsNotConvertedToResize() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let control = Arc::new(Control::new_test(0x1234));
        control
            .set_required(FrameMapLayout::new(4, 4).unwrap(), BackendState::ResizeRequired)
            .unwrap();
        let mut session = RealSession::new(control.clone()).unwrap();

        let error = session
            .attach_frame_map_with(|_| Err(ControlError::Hresult(E_FAIL)))
            .unwrap_err();

        assert!(matches!(error, ControlError::Hresult(value) if value == E_FAIL));
        assert_eq!(
            control.snapshot().unwrap().backend_state,
            BackendState::Initializing
        );
    }

    fn assert_replacement_generation_is_unaffected() {
        with_test_session(|session| {
            let snapshot = session.control.snapshot().unwrap();
            assert_eq!(snapshot.session_generation, 8);
            assert_eq!(snapshot.session_nonce, [9; 16]);
            assert_eq!(snapshot.terminal_status, TerminalStatus::None);
            assert_eq!(snapshot.requested_state, RequestedState::Enabled);
            assert_eq!(session.control.last_error_for_test(), S_OK);
            assert!(session.backend.active);
        });
    }

    #[test]
    fn Present_OriginalReattach_DeviceErrorDoesNotTouchReplacement() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let mut swapchain = FakeSwapChain::new(vtable, 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        swapchain.present_result = DXGI_ERROR_DEVICE_REMOVED;
        let _detours = DetourGuard::install(vtable);
        install_session(&Arc::new(Control::new_test(0x1234)), 0x1234);
        REPLACE_SESSION_IN_ORIGINAL.store(true, Ordering::Release);

        assert_eq!(swapchain.present(0, 0), DXGI_ERROR_DEVICE_REMOVED);
        assert_replacement_generation_is_unaffected();
    }

    #[test]
    fn Present1_OriginalReattach_DeviceErrorDoesNotTouchReplacement() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let mut swapchain = FakeSwapChain::new(vtable, 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        swapchain.present1_result = DXGI_ERROR_DEVICE_RESET;
        let _detours = DetourGuard::install(vtable);
        install_session(&Arc::new(Control::new_test(0x1234)), 0x1234);
        REPLACE_SESSION_IN_ORIGINAL.store(true, Ordering::Release);
        let parameters = DXGI_PRESENT_PARAMETERS::default();

        assert_eq!(
            swapchain.present1(0, 0, &parameters),
            DXGI_ERROR_DEVICE_RESET
        );
        assert_replacement_generation_is_unaffected();
    }

    #[test]
    fn ResizeBuffers_OriginalReattach_DeviceErrorDoesNotTouchReplacement() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let mut swapchain = FakeSwapChain::new(vtable, 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        swapchain.resize_result = DXGI_ERROR_DEVICE_REMOVED;
        let _detours = DetourGuard::install(vtable);
        install_session(&Arc::new(Control::new_test(0x1234)), 0x1234);
        REPLACE_SESSION_IN_ORIGINAL.store(true, Ordering::Release);

        assert_eq!(
            swapchain.resize_buffers(2, 640, 360, DXGI_FORMAT_B8G8R8A8_UNORM, 0),
            DXGI_ERROR_DEVICE_REMOVED
        );
        assert_replacement_generation_is_unaffected();
    }

    #[test]
    fn ResizeBuffers_CurrentGeneration_DeviceErrorIsTerminal() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let mut swapchain = FakeSwapChain::new(vtable, 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        swapchain.resize_result = DXGI_ERROR_DEVICE_REMOVED;
        let _detours = DetourGuard::install(vtable);
        let control = Arc::new(Control::new_test(0x1234));
        install_session(&control, 0x1234);

        assert_eq!(
            swapchain.resize_buffers(2, 640, 360, DXGI_FORMAT_B8G8R8A8_UNORM, 0),
            DXGI_ERROR_DEVICE_REMOVED
        );
        let snapshot = control.snapshot().unwrap();
        assert_eq!(snapshot.terminal_status, TerminalStatus::DeviceLost);
        assert_eq!(snapshot.requested_state, RequestedState::Disabled);
    }

    #[test]
    fn ProtectionRestoreFailure_RetryRestoresBeforeSuccess() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let calls = Cell::new(0);
        let mut protect = |_address,
                           _size,
                           protection: PAGE_PROTECTION_FLAGS,
                           previous: *mut PAGE_PROTECTION_FLAGS| {
            calls.set(calls.get() + 1);
            if protection == PAGE_EXECUTE_READWRITE {
                // SAFETY: the test passes a live old-protection output pointer.
                unsafe { *previous = PAGE_READWRITE };
                Ok(())
            } else {
                assert_eq!(protection, PAGE_READWRITE);
                if calls.get() == 2 {
                    Err(windows::core::Error::from_hresult(E_FAIL))
                } else {
                    Ok(())
                }
            }
        };

        let first = unsafe {
            install_vtable_entry_with(
                vtable,
                PRESENT_SLOT,
                present_detour as *mut c_void,
                &ORIGINAL_PRESENT,
                &mut protect,
            )
        };
        assert!(first.is_err());
        assert_eq!(calls.get(), 2);

        let retry = unsafe {
            install_vtable_entry_with(
                vtable,
                PRESENT_SLOT,
                present_detour as *mut c_void,
                &ORIGINAL_PRESENT,
                &mut protect,
            )
        };
        assert!(retry.is_ok());
        assert_eq!(
            calls.get(),
            3,
            "retry must restore the saved page protection"
        );
        assert_eq!(
            ORIGINAL_PRESENT.load(Ordering::Acquire),
            fake_present as *mut c_void
        );
        // SAFETY: the fake vtable remains alive under TEST_GATE.
        unsafe { *vtable.add(PRESENT_SLOT) = fake_present as *mut c_void };
        ORIGINAL_PRESENT.store(null_mut(), Ordering::Release);
    }

    #[test]
    fn PreOriginalPanic_CallsOriginalExactlyOnce() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let mut swapchain = FakeSwapChain::new(vtable, 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        swapchain.present_result = HRESULT(1);
        let _detours = DetourGuard::install(vtable);
        let control = Arc::new(Control::new_test(0x1234));
        install_session(&control, 0x1234);
        with_test_session(|session| session.backend.panic_on_present = true);

        let result = swapchain.present(0, 0);

        assert_eq!(result, HRESULT(1));
        assert_eq!(swapchain.present_calls, 1);
        assert_eq!(
            control.snapshot().unwrap().terminal_status,
            crate::control::TerminalStatus::BackendPanic
        );
    }

    #[test]
    fn Restart_DoesNotStackHooks() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let control = Arc::new(Control::new_test(0x1234));
        DETOURS_INSTALLED.store(true, Ordering::Release);
        ORIGINAL_PRESENT.store(fake_present as *mut c_void, Ordering::Release);
        ORIGINAL_PRESENT1.store(fake_present1 as *mut c_void, Ordering::Release);
        ORIGINAL_RESIZE_BUFFERS.store(fake_resize_buffers as *mut c_void, Ordering::Release);

        enable_session(control.clone()).unwrap();
        disable_session(&control, true);
        enable_session(control.clone()).unwrap();

        assert_eq!(
            ORIGINAL_PRESENT.load(Ordering::Acquire),
            fake_present as *mut c_void
        );
        assert_eq!(
            ORIGINAL_PRESENT1.load(Ordering::Acquire),
            fake_present1 as *mut c_void
        );
        assert_eq!(
            ORIGINAL_RESIZE_BUFFERS.load(Ordering::Acquire),
            fake_resize_buffers as *mut c_void
        );
        disable_session(&control, true);
        DETOURS_INSTALLED.store(false, Ordering::Release);
        ORIGINAL_PRESENT.store(null_mut(), Ordering::Release);
        ORIGINAL_PRESENT1.store(null_mut(), Ordering::Release);
        ORIGINAL_RESIZE_BUFFERS.store(null_mut(), Ordering::Release);
    }

    #[test]
    fn PostOriginalPanic_DoesNotCallOriginalTwice() {
        let _gate = TEST_GATE.lock().unwrap_or_else(|error| error.into_inner());
        let mut vtable = FakeVtable::new();
        let vtable = vtable.as_ptr();
        let mut swapchain = FakeSwapChain::new(vtable, 0x1234, DXGI_FORMAT_B8G8R8A8_UNORM);
        swapchain.present_result = HRESULT(1);
        let _detours = DetourGuard::install(vtable);
        let control = Arc::new(Control::new_test(0x1234));
        install_session(&control, 0x1234);
        PANIC_AFTER_ORIGINAL.store(true, Ordering::Release);

        let result = swapchain.present(0, 0);

        assert_eq!(result, HRESULT(1));
        assert_eq!(swapchain.present_calls, 1);
        assert_eq!(
            control.snapshot().unwrap().terminal_status,
            crate::control::TerminalStatus::BackendPanic
        );
    }
}
