//! ABI v1 control mapping, bootstrap handshake, and shared-frame publication.

use std::{
    ptr, slice,
    sync::atomic::{AtomicI32, AtomicI64, AtomicU32, AtomicU64, Ordering},
};

use windows::{
    Win32::{
        Foundation::{CloseHandle, HANDLE},
        System::{
            Memory::{FILE_MAP_ALL_ACCESS, MapViewOfFile, OpenFileMappingW, UnmapViewOfFile},
            Performance::{QueryPerformanceCounter, QueryPerformanceFrequency},
            Threading::{EVENT_MODIFY_STATE, OpenEventW, SYNCHRONIZATION_ACCESS_RIGHTS, SetEvent},
        },
    },
    core::{HRESULT, PCWSTR},
};

use crate::protocol::{
    ABI_VERSION, BGRA8_FORMAT, FRAME_MAP_HEADER_BYTES, FRAME_SLOT_COUNT, FrameMapLayout,
    FrameSlotHeader, PAYLOAD_OFFSET, ProtocolError, checked_frame_metadata, read_frame_map_header,
    validate_frame_map,
};

pub(crate) const CONTROL_BYTES: usize = 256;

#[repr(u32)]
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub(crate) enum BackendApi {
    Unknown = 0,
    D3d11 = 1,
}

impl BackendApi {
    fn from_raw(value: u32) -> Option<Self> {
        match value {
            0 => Some(Self::Unknown),
            1 => Some(Self::D3d11),
            _ => None,
        }
    }
}

#[repr(u32)]
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub(crate) enum RequestedState {
    Disabled = 0,
    Enabled = 1,
    Stop = 2,
}

impl RequestedState {
    fn from_raw(value: u32) -> Option<Self> {
        match value {
            0 => Some(Self::Disabled),
            1 => Some(Self::Enabled),
            2 => Some(Self::Stop),
            _ => None,
        }
    }
}

#[repr(u32)]
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub(crate) enum BackendState {
    Initializing = 0,
    AwaitingFrameMap = 1,
    Active = 2,
    ResizeRequired = 3,
    Dormant = 4,
    Error = 5,
}

impl BackendState {
    fn from_raw(value: u32) -> Option<Self> {
        match value {
            0 => Some(Self::Initializing),
            1 => Some(Self::AwaitingFrameMap),
            2 => Some(Self::Active),
            3 => Some(Self::ResizeRequired),
            4 => Some(Self::Dormant),
            5 => Some(Self::Error),
            _ => None,
        }
    }
}

#[repr(u32)]
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub(crate) enum TerminalStatus {
    None = 0,
    UnsupportedFormat = 1,
    DeviceLost = 2,
    ProtocolError = 3,
    BackendPanic = 4,
    HookTimeout = 5,
    AccessDenied = 6,
    DuplicateSession = 7,
}

impl TerminalStatus {
    fn from_raw(value: u32) -> Option<Self> {
        match value {
            0 => Some(Self::None),
            1 => Some(Self::UnsupportedFormat),
            2 => Some(Self::DeviceLost),
            3 => Some(Self::ProtocolError),
            4 => Some(Self::BackendPanic),
            5 => Some(Self::HookTimeout),
            6 => Some(Self::AccessDenied),
            7 => Some(Self::DuplicateSession),
            _ => None,
        }
    }
}

#[derive(Debug)]
pub(crate) enum ControlError {
    Hresult(HRESULT),
    Protocol(ProtocolError),
}

impl From<ProtocolError> for ControlError {
    fn from(error: ProtocolError) -> Self {
        Self::Protocol(error)
    }
}

impl From<HRESULT> for ControlError {
    fn from(error: HRESULT) -> Self {
        Self::Hresult(error)
    }
}

impl From<windows::core::Error> for ControlError {
    fn from(error: windows::core::Error) -> Self {
        Self::Hresult(error.code())
    }
}

impl ControlError {
    pub(crate) fn hresult(&self) -> HRESULT {
        match self {
            Self::Hresult(hresult) => *hresult,
            Self::Protocol(error) => {
                if matches!(error, ProtocolError::AllocationFailed) {
                    windows::Win32::Foundation::E_OUTOFMEMORY
                } else {
                    windows::Win32::Foundation::E_INVALIDARG
                }
            }
        }
    }
}

#[repr(C)]
struct ControlHeader {
    magic: [u8; 8],
    abi_version: u32,
    control_bytes: u32,
    process_id: u32,
    requested_state: AtomicU32,
    target_hwnd: i64,
    session_generation: u64,
    session_nonce: [u8; 16],
    capture_fps: u32,
    backend_api: u32,
    backend_state: AtomicU32,
    terminal_status: AtomicU32,
    required_width: u32,
    required_height: u32,
    frame_map_generation: u64,
    core_heartbeat_qpc: AtomicI64,
    hook_heartbeat_qpc: AtomicI64,
    last_error_hresult: AtomicI32,
    frame_map_ready: AtomicU32,
    latest_published_sequence: AtomicU64,
    dropped_capture_ticks: AtomicU64,
    detour_calls: AtomicU64,
    completed_readbacks: AtomicU64,
    last_present_duration_qpc: AtomicI64,
    last_completed_readback_qpc: AtomicI64,
    required_mapping_bytes: u64,
    last_present_completed_sequence: AtomicU64,
    last_readback_sequence: AtomicU64,
    reserved: [u8; 72],
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub(crate) struct ControlSnapshot {
    pub process_id: u32,
    pub requested_state: RequestedState,
    pub target_hwnd: i64,
    pub session_generation: u64,
    pub session_nonce: [u8; 16],
    pub capture_fps: u32,
    pub backend_api: BackendApi,
    pub backend_state: BackendState,
    pub terminal_status: TerminalStatus,
    pub required_width: u32,
    pub required_height: u32,
    pub frame_map_generation: u64,
    pub core_heartbeat_qpc: i64,
    pub frame_map_ready: bool,
    pub required_mapping_bytes: u64,
}

pub(crate) struct Control {
    mapping: HANDLE,
    event: HANDLE,
    view: *mut ControlHeader,
    #[cfg(test)]
    owned: Option<Vec<u64>>,
}

// SAFETY: the mapped header has a stable address and all fields mutated by
// both processes use the ABI's atomics or acquire/release state handshakes.
unsafe impl Send for Control {}
// SAFETY: see the Send implementation; access goes through Control methods.
unsafe impl Sync for Control {}

impl Control {
    #[cfg(test)]
    pub(crate) fn new_test(target_hwnd: i64) -> Self {
        let mut owned = vec![0_u64; CONTROL_BYTES / size_of::<u64>()];
        let view = owned.as_mut_ptr().cast::<ControlHeader>();
        // SAFETY: the aligned 256-byte allocation is exclusively owned here
        // and matches ControlHeader's exact ABI size.
        unsafe {
            view.write(ControlHeader {
                magic: *b"RTHKCTL1",
                abi_version: 1,
                control_bytes: CONTROL_BYTES as u32,
                process_id: std::process::id(),
                requested_state: AtomicU32::new(RequestedState::Enabled as u32),
                target_hwnd,
                session_generation: 7,
                session_nonce: [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15],
                capture_fps: 10,
                backend_api: BackendApi::Unknown as u32,
                backend_state: AtomicU32::new(BackendState::Initializing as u32),
                terminal_status: AtomicU32::new(TerminalStatus::None as u32),
                required_width: 0,
                required_height: 0,
                frame_map_generation: 0,
                core_heartbeat_qpc: AtomicI64::new(1),
                hook_heartbeat_qpc: AtomicI64::new(0),
                last_error_hresult: AtomicI32::new(0),
                frame_map_ready: AtomicU32::new(0),
                latest_published_sequence: AtomicU64::new(0),
                dropped_capture_ticks: AtomicU64::new(0),
                detour_calls: AtomicU64::new(0),
                completed_readbacks: AtomicU64::new(0),
                last_present_duration_qpc: AtomicI64::new(0),
                last_completed_readback_qpc: AtomicI64::new(0),
                required_mapping_bytes: 0,
                last_present_completed_sequence: AtomicU64::new(0),
                last_readback_sequence: AtomicU64::new(0),
                reserved: [0; 72],
            });
        }
        Self {
            mapping: HANDLE(std::ptr::null_mut()),
            event: HANDLE(std::ptr::null_mut()),
            view,
            owned: Some(owned),
        }
    }

    pub(crate) fn open_current() -> Result<Self, ControlError> {
        let pid = std::process::id();
        let mapping_name = wide(&format!("Local\\ReTran.Hook.Control.V1.{pid}"));
        let event_name = wide(&format!("Local\\ReTran.Hook.ControlEvent.V1.{pid}"));
        // SAFETY: both names are NUL-terminated and handle inheritance is off.
        let mapping = unsafe {
            OpenFileMappingW(FILE_MAP_ALL_ACCESS.0, false, PCWSTR(mapping_name.as_ptr()))?
        };
        // SAFETY: mapping is live and the view requests exactly the ABI size.
        let view = unsafe { MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, CONTROL_BYTES) };
        if view.Value.is_null() {
            // SAFETY: this handle was opened above and is not owned elsewhere.
            unsafe { CloseHandle(mapping)? };
            return Err(windows::core::Error::from_thread().into());
        }
        // SAFETY: the stable control event was created by Core with this exact name.
        let event = unsafe {
            OpenEventW(
                SYNCHRONIZATION_ACCESS_RIGHTS(0x0010_0000 | EVENT_MODIFY_STATE.0),
                false,
                PCWSTR(event_name.as_ptr()),
            )
        };
        let event = match event {
            Ok(event) => event,
            Err(error) => {
                // SAFETY: both resources were acquired above and have no other owner.
                unsafe {
                    let _ = UnmapViewOfFile(view);
                    let _ = CloseHandle(mapping);
                }
                return Err(error.into());
            }
        };
        let control = Self {
            mapping,
            event,
            view: view.Value.cast::<ControlHeader>(),
            #[cfg(test)]
            owned: None,
        };
        control.snapshot()?;
        Ok(control)
    }

    pub(crate) fn snapshot(&self) -> Result<ControlSnapshot, ControlError> {
        self.snapshot_inner(
            #[cfg(test)]
            &mut || {},
        )
    }

    fn snapshot_inner(
        &self,
        #[cfg(test)] after_payload: &mut dyn FnMut(),
    ) -> Result<ControlSnapshot, ControlError> {
        let header = self.header();
        if header.magic != *b"RTHKCTL1" {
            return Err(ProtocolError::InvalidMetadata("control magic").into());
        }
        if header.abi_version != ABI_VERSION || header.control_bytes as usize != CONTROL_BYTES {
            return Err(ProtocolError::InvalidMetadata("control version/size").into());
        }
        let requested_raw = header.requested_state.load(Ordering::Acquire);
        let backend_raw = header.backend_state.load(Ordering::Acquire);
        let terminal_raw = header.terminal_status.load(Ordering::Acquire);
        let ready_raw = header.frame_map_ready.load(Ordering::Acquire);
        let requested_state = RequestedState::from_raw(requested_raw)
            .ok_or(ProtocolError::InvalidMetadata("requested state"))?;
        let backend_state = BackendState::from_raw(backend_raw)
            .ok_or(ProtocolError::InvalidMetadata("backend state"))?;
        let terminal_status = TerminalStatus::from_raw(terminal_raw)
            .ok_or(ProtocolError::InvalidMetadata("terminal status"))?;
        let frame_map_ready = match ready_raw {
            0 => false,
            1 => true,
            _ => return Err(ProtocolError::InvalidMetadata("frame-map ready").into()),
        };

        // SAFETY: acquire loads above synchronize with Core's release-published
        // state before any payload is consumed. Volatile reads observe shared
        // mapping writes; a second complete validation below rejects every tear.
        let process_id = unsafe { ptr::read_volatile(ptr::addr_of!(header.process_id)) };
        let target_hwnd = unsafe { ptr::read_volatile(ptr::addr_of!(header.target_hwnd)) };
        let session_generation =
            unsafe { ptr::read_volatile(ptr::addr_of!(header.session_generation)) };
        let session_nonce = unsafe { ptr::read_volatile(ptr::addr_of!(header.session_nonce)) };
        let capture_fps = unsafe { ptr::read_volatile(ptr::addr_of!(header.capture_fps)) };
        let backend_api = unsafe { ptr::read_volatile(ptr::addr_of!(header.backend_api)) };
        let required_width = unsafe { ptr::read_volatile(ptr::addr_of!(header.required_width)) };
        let required_height = unsafe { ptr::read_volatile(ptr::addr_of!(header.required_height)) };
        let frame_map_generation =
            unsafe { ptr::read_volatile(ptr::addr_of!(header.frame_map_generation)) };
        let required_mapping_bytes =
            unsafe { ptr::read_volatile(ptr::addr_of!(header.required_mapping_bytes)) };
        let backend_api = BackendApi::from_raw(backend_api)
            .ok_or(ProtocolError::InvalidMetadata("backend API"))?;
        if process_id != std::process::id() {
            return Err(ProtocolError::InvalidMetadata("control PID").into());
        }
        if target_hwnd == 0 || session_generation == 0 || !(1..=60).contains(&capture_fps) {
            return Err(ProtocolError::InvalidMetadata("control session").into());
        }
        if session_nonce.iter().all(|byte| *byte == 0) {
            return Err(ProtocolError::InvalidMetadata("control nonce").into());
        }
        if header.reserved.iter().any(|byte| *byte != 0) {
            return Err(ProtocolError::InvalidMetadata("control reserved bytes").into());
        }
        #[cfg(test)]
        after_payload();

        // SAFETY: re-reading every published scalar after acquire-checking all
        // handshakes proves this snapshot did not mix two sessions or layouts.
        let stable = unsafe {
            header.requested_state.load(Ordering::Acquire) == requested_raw
                && header.backend_state.load(Ordering::Acquire) == backend_raw
                && header.terminal_status.load(Ordering::Acquire) == terminal_raw
                && header.frame_map_ready.load(Ordering::Acquire) == ready_raw
                && ptr::read_volatile(ptr::addr_of!(header.process_id)) == process_id
                && ptr::read_volatile(ptr::addr_of!(header.target_hwnd)) == target_hwnd
                && ptr::read_volatile(ptr::addr_of!(header.session_generation))
                    == session_generation
                && ptr::read_volatile(ptr::addr_of!(header.session_nonce)) == session_nonce
                && ptr::read_volatile(ptr::addr_of!(header.capture_fps)) == capture_fps
                && ptr::read_volatile(ptr::addr_of!(header.backend_api)) == backend_api as u32
                && ptr::read_volatile(ptr::addr_of!(header.required_width)) == required_width
                && ptr::read_volatile(ptr::addr_of!(header.required_height)) == required_height
                && ptr::read_volatile(ptr::addr_of!(header.frame_map_generation))
                    == frame_map_generation
                && ptr::read_volatile(ptr::addr_of!(header.required_mapping_bytes))
                    == required_mapping_bytes
        };
        if !stable {
            return Err(ProtocolError::InvalidMetadata("racing control snapshot").into());
        }

        Ok(ControlSnapshot {
            process_id,
            requested_state,
            target_hwnd,
            session_generation,
            session_nonce,
            capture_fps,
            backend_api,
            backend_state,
            terminal_status,
            required_width,
            required_height,
            frame_map_generation,
            core_heartbeat_qpc: header.core_heartbeat_qpc.load(Ordering::Acquire),
            frame_map_ready,
            required_mapping_bytes,
        })
    }

    pub(crate) fn event(&self) -> HANDLE {
        self.event
    }

    pub(crate) fn signal(&self) {
        if !self.event.0.is_null() {
            // SAFETY: event remains open for self's lifetime and is a valid manual/auto-reset event.
            unsafe { SetEvent(self.event) }.ok();
        }
    }

    pub(crate) fn set_backend_api(&self, api: BackendApi) {
        // SAFETY: the header is live; this non-atomic field is published before
        // the following BackendState release-store, as required by the handshake.
        unsafe { ptr::write_volatile(ptr::addr_of_mut!((*self.view).backend_api), api as u32) };
    }

    pub(crate) fn set_state(&self, state: BackendState) {
        self.header()
            .backend_state
            .store(state as u32, Ordering::Release);
        self.signal();
    }

    pub(crate) fn requested_state(&self) -> Result<RequestedState, ControlError> {
        RequestedState::from_raw(self.header().requested_state.load(Ordering::Acquire))
            .ok_or_else(|| ProtocolError::InvalidMetadata("requested state").into())
    }

    #[cfg(test)]
    pub(crate) fn set_requested_for_test(&self, state: RequestedState) {
        self.header()
            .requested_state
            .store(state as u32, Ordering::Release);
    }

    #[cfg(test)]
    pub(crate) fn set_session_identity_for_test(&mut self, generation: u64, nonce: [u8; 16]) {
        self.header_mut().session_generation = generation;
        self.header_mut().session_nonce = nonce;
    }

    #[cfg(test)]
    pub(crate) fn set_capture_fps_for_test(&mut self, capture_fps: u32) {
        self.header_mut().capture_fps = capture_fps;
    }

    #[cfg(test)]
    pub(crate) fn last_error_for_test(&self) -> HRESULT {
        HRESULT(self.header().last_error_hresult.load(Ordering::Acquire))
    }

    pub(crate) fn set_required(
        &self,
        layout: FrameMapLayout,
        state: BackendState,
    ) -> Result<(), ControlError> {
        self.set_required_inner(
            layout,
            state,
            #[cfg(test)]
            &mut |_| {},
        )
    }

    fn set_required_inner(
        &self,
        layout: FrameMapLayout,
        state: BackendState,
        #[cfg(test)] before_state: &mut dyn FnMut(&Control),
    ) -> Result<(), ControlError> {
        if layout.width == 0 || layout.height == 0 {
            return Err(ProtocolError::InvalidMetadata("required dimensions").into());
        }
        if state == BackendState::ResizeRequired {
            self.header().frame_map_ready.store(0, Ordering::Release);
        }
        // SAFETY: ready=0 (for resize) and every geometry field are completely
        // written before the single state release/signal below.
        unsafe {
            ptr::write_volatile(ptr::addr_of_mut!((*self.view).required_width), layout.width);
            ptr::write_volatile(
                ptr::addr_of_mut!((*self.view).required_height),
                layout.height,
            );
            ptr::write_volatile(
                ptr::addr_of_mut!((*self.view).required_mapping_bytes),
                layout.mapping_bytes,
            );
        }
        #[cfg(test)]
        before_state(self);
        self.set_state(state);
        Ok(())
    }

    pub(crate) fn fail(&self, status: TerminalStatus, hresult: HRESULT) {
        let header = self.header();
        header
            .last_error_hresult
            .store(hresult.0, Ordering::Release);
        header
            .terminal_status
            .store(status as u32, Ordering::Release);
        header
            .backend_state
            .store(BackendState::Error as u32, Ordering::Release);
        header
            .requested_state
            .store(RequestedState::Disabled as u32, Ordering::Release);
        self.signal();
    }

    pub(crate) fn record_native_error(&self, hresult: HRESULT) {
        self.header()
            .last_error_hresult
            .store(hresult.0, Ordering::Release);
    }

    pub(crate) fn record_detour_call(&self) -> u64 {
        self.header().detour_calls.fetch_add(1, Ordering::Relaxed) + 1
    }

    pub(crate) fn record_drop(&self) {
        self.header()
            .dropped_capture_ticks
            .fetch_add(1, Ordering::Relaxed);
    }

    pub(crate) fn record_publication(&self, sequence: u64) {
        self.header()
            .latest_published_sequence
            .store(sequence, Ordering::Release);
    }

    pub(crate) fn record_readback(&self, sequence: u64, timestamp_qpc: i64) {
        self.record_readback_inner(
            sequence,
            timestamp_qpc,
            #[cfg(test)]
            &mut || {},
        );
    }

    fn record_readback_inner(
        &self,
        sequence: u64,
        timestamp_qpc: i64,
        #[cfg(test)] after_metadata: &mut dyn FnMut(),
    ) {
        let header = self.header();
        debug_assert_eq!(
            header.latest_published_sequence.load(Ordering::Acquire),
            sequence,
            "Latest must be published before readback completion timing"
        );
        header
            .last_completed_readback_qpc
            .store(timestamp_qpc, Ordering::Relaxed);
        header
            .last_readback_sequence
            .store(sequence, Ordering::Release);
        #[cfg(test)]
        after_metadata();
        header.completed_readbacks.fetch_add(1, Ordering::Release);
    }

    pub(crate) fn record_present_duration(&self, sequence: u64, duration_qpc: i64) {
        self.record_present_duration_inner(
            sequence,
            duration_qpc,
            #[cfg(test)]
            &mut || {},
        );
    }

    fn record_present_duration_inner(
        &self,
        sequence: u64,
        duration_qpc: i64,
        #[cfg(test)] after_payload: &mut dyn FnMut(),
    ) {
        let header = self.header();
        header
            .last_present_duration_qpc
            .store(duration_qpc, Ordering::Relaxed);
        #[cfg(test)]
        after_payload();
        header
            .last_present_completed_sequence
            .store(sequence, Ordering::Release);
    }

    #[cfg(test)]
    pub(crate) fn present_completed_sequence_for_test(&self) -> u64 {
        self.header()
            .last_present_completed_sequence
            .load(Ordering::Acquire)
    }

    pub(crate) fn heartbeat(&self, timestamp_qpc: i64) {
        self.header()
            .hook_heartbeat_qpc
            .store(timestamp_qpc, Ordering::Release);
    }

    pub(crate) fn disable_if_core_stale(
        &self,
        expected_generation: u64,
        expected_nonce: [u8; 16],
        now_qpc: i64,
        timeout_qpc: i64,
    ) -> bool {
        self.disable_if_core_stale_inner(
            expected_generation,
            expected_nonce,
            now_qpc,
            timeout_qpc,
            #[cfg(test)]
            &mut |_| {},
        )
    }

    fn disable_if_core_stale_inner(
        &self,
        expected_generation: u64,
        expected_nonce: [u8; 16],
        now_qpc: i64,
        timeout_qpc: i64,
        #[cfg(test)] before_final_check: &mut dyn FnMut(&Control),
    ) -> bool {
        let header = self.header();
        let heartbeat = header.core_heartbeat_qpc.load(Ordering::Acquire);
        let expired = heartbeat <= 0 || now_qpc.saturating_sub(heartbeat) > timeout_qpc;
        if !expired {
            return false;
        }
        #[cfg(test)]
        before_final_check(self);
        // SAFETY: Core publishes these fields only during bootstrap replacement;
        // volatile reads ensure the expected session is rechecked after the heartbeat.
        let same_session = unsafe {
            ptr::read_volatile(ptr::addr_of!(header.session_generation)) == expected_generation
                && ptr::read_volatile(ptr::addr_of!(header.session_nonce)) == expected_nonce
        };
        if header.core_heartbeat_qpc.load(Ordering::Acquire) != heartbeat || !same_session {
            return false;
        }
        header
            .requested_state
            .store(RequestedState::Disabled as u32, Ordering::Release);
        self.signal();
        true
    }

    fn header(&self) -> &ControlHeader {
        // SAFETY: every constructor keeps a live 256-byte mapping in view.
        unsafe { &*self.view }
    }

    #[cfg(test)]
    fn header_mut(&mut self) -> &mut ControlHeader {
        // SAFETY: every constructor keeps a live 256-byte mapping in view and
        // this test has exclusive access to its owned mapping.
        unsafe { &mut *self.view }
    }
}

impl Drop for Control {
    fn drop(&mut self) {
        // SAFETY: owned is only present in tests; OS constructors return null
        // handles only for test mappings, and every non-null resource is closed once.
        unsafe {
            if !self.view.is_null() && self.owned_is_os_mapping() {
                let _ =
                    UnmapViewOfFile(windows::Win32::System::Memory::MEMORY_MAPPED_VIEW_ADDRESS {
                        Value: self.view.cast(),
                    });
            }
            if !self.mapping.0.is_null() {
                let _ = CloseHandle(self.mapping);
            }
            if !self.event.0.is_null() {
                let _ = CloseHandle(self.event);
            }
        }
    }
}

impl Control {
    fn owned_is_os_mapping(&self) -> bool {
        #[cfg(test)]
        if self.owned.is_some() {
            return false;
        }
        true
    }
}

fn wide(value: &str) -> Vec<u16> {
    value.encode_utf16().chain(Some(0)).collect()
}

pub(crate) fn qpc() -> Result<i64, HRESULT> {
    let mut value = 0;
    // SAFETY: value is writable for the duration of the call.
    unsafe { QueryPerformanceCounter(&mut value) }
        .map(|_| value)
        .map_err(|error| error.code())
}

pub(crate) fn qpc_frequency() -> Result<i64, HRESULT> {
    let mut value = 0;
    // SAFETY: value is writable for the duration of the call.
    unsafe { QueryPerformanceFrequency(&mut value) }
        .map(|_| value)
        .map_err(|error| error.code())
}

pub(crate) struct SharedFrameMap {
    control: std::sync::Arc<Control>,
    mapping: HANDLE,
    event: HANDLE,
    view: *mut u8,
    layout: FrameMapLayout,
    last_sequence: u64,
    last_timestamp_qpc: Option<i64>,
    #[cfg(test)]
    owned: Option<Vec<u64>>,
}

// SAFETY: the mapping remains alive until Drop and all shared slot states are
// atomic. Mutable producer operations are serialized by the session mutex.
unsafe impl Send for SharedFrameMap {}

impl SharedFrameMap {
    #[cfg(test)]
    fn new_test(control: std::sync::Arc<Control>) -> Self {
        let layout = FrameMapLayout::new(2, 2).unwrap();
        let mut owned = vec![0_u64; layout.mapping_bytes as usize / size_of::<u64>()];
        let view = owned.as_mut_ptr().cast::<u8>();
        // SAFETY: the aligned allocation fits the complete ABI header and all
        // three slots; each slot is initialized exactly once.
        unsafe {
            view.cast::<crate::protocol::FrameMapHeader>().write(
                crate::protocol::FrameMapHeader::new(
                    layout,
                    1,
                    [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15],
                ),
            );
            for slot in 0..FRAME_SLOT_COUNT {
                slot_pointer(view, layout, slot).write(FrameSlotHeader::free());
            }
        }
        Self {
            control,
            mapping: HANDLE(std::ptr::null_mut()),
            event: HANDLE(std::ptr::null_mut()),
            view,
            layout,
            last_sequence: 0,
            last_timestamp_qpc: None,
            owned: Some(owned),
        }
    }

    pub(crate) fn open(control: std::sync::Arc<Control>) -> Result<Self, ControlError> {
        let snapshot = control.snapshot()?;
        if !snapshot.frame_map_ready
            || snapshot.session_generation == 0
            || snapshot.frame_map_generation == 0
        {
            return Err(ProtocolError::InvalidMetadata("frame-map handshake").into());
        }
        let layout = FrameMapLayout::new(snapshot.required_width, snapshot.required_height)?;
        if layout.mapping_bytes != snapshot.required_mapping_bytes {
            return Err(ProtocolError::InvalidMetadata("required mapping bytes").into());
        }
        let mapping_len =
            usize::try_from(layout.mapping_bytes).map_err(|_| ProtocolError::ArithmeticOverflow)?;
        if mapping_len > isize::MAX as usize {
            return Err(ProtocolError::ArithmeticOverflow.into());
        }
        let pid = snapshot.process_id;
        let session = snapshot.session_generation;
        let generation = snapshot.frame_map_generation;
        let mapping_name = wide(&format!(
            "Local\\ReTran.Hook.Frames.V1.{pid}.{session}.{generation}"
        ));
        let event_name = wide(&format!(
            "Local\\ReTran.Hook.FrameEvent.V1.{pid}.{session}.{generation}"
        ));
        // SAFETY: names are NUL-terminated and handles are not inherited.
        let mapping = unsafe {
            OpenFileMappingW(FILE_MAP_ALL_ACCESS.0, false, PCWSTR(mapping_name.as_ptr()))?
        };
        // SAFETY: the exact required byte count was checked above; a smaller
        // section causes MapViewOfFile to fail rather than exposing short pixels.
        let view = unsafe { MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, mapping_len) };
        if view.Value.is_null() {
            let error = windows::core::Error::from_thread();
            // SAFETY: mapping was opened above; a header-only view is used only to
            // distinguish a smaller published section from other mapping failures.
            let header = unsafe {
                MapViewOfFile(
                    mapping,
                    FILE_MAP_ALL_ACCESS,
                    0,
                    0,
                    FRAME_MAP_HEADER_BYTES,
                )
            };
            let mut capacity_error = false;
            if !header.Value.is_null() {
                let bytes = unsafe {
                    slice::from_raw_parts(header.Value.cast::<u8>(), FRAME_MAP_HEADER_BYTES)
                };
                if let Ok(actual) =
                    read_frame_map_header(bytes, generation, &snapshot.session_nonce)
                {
                    capacity_error = published_frame_map_is_smaller(&actual, &layout);
                }
                // SAFETY: header is a non-null view returned above.
                unsafe {
                    let _ = UnmapViewOfFile(header);
                }
            }
            // SAFETY: mapping was opened above.
            unsafe { CloseHandle(mapping)? };
            return Err(if capacity_error {
                ProtocolError::FrameMapCapacity.into()
            } else {
                error.into()
            });
        }
        let event = unsafe {
            OpenEventW(
                SYNCHRONIZATION_ACCESS_RIGHTS(0x0010_0000 | EVENT_MODIFY_STATE.0),
                false,
                PCWSTR(event_name.as_ptr()),
            )
        };
        let event = match event {
            Ok(event) => event,
            Err(error) => {
                // SAFETY: these resources were acquired above.
                unsafe {
                    let _ = UnmapViewOfFile(view);
                    let _ = CloseHandle(mapping);
                }
                return Err(error.into());
            }
        };
        let last_sequence = control
            .header()
            .latest_published_sequence
            .load(Ordering::Acquire);
        let frame_map = Self {
            control,
            mapping,
            event,
            view: view.Value.cast::<u8>(),
            layout,
            last_sequence,
            last_timestamp_qpc: None,
            #[cfg(test)]
            owned: None,
        };
        // SAFETY: the complete mapped range is live for validation and is not
        // accessed beyond mapping_len. Early errors drop frame_map and close it.
        let bytes = unsafe { slice::from_raw_parts(frame_map.view, mapping_len) };
        let header = read_frame_map_header(
            &bytes[..FRAME_MAP_HEADER_BYTES],
            generation,
            &snapshot.session_nonce,
        )?;
        if published_frame_map_is_smaller(&header, &layout) {
            return Err(ProtocolError::FrameMapCapacity.into());
        }
        validate_frame_map(bytes, generation, &snapshot.session_nonce)?;
        for slot in 0..FRAME_SLOT_COUNT {
            // SAFETY: validate_frame_map checked the complete slot geometry.
            let header = unsafe { &*slot_pointer(frame_map.view, layout, slot) };
            if header.state.load(Ordering::Acquire) != 0
                || header.sequence != 0
                || header.reserved.iter().any(|byte| *byte != 0)
            {
                return Err(ProtocolError::InvalidMetadata("initial slot state").into());
            }
        }
        Ok(frame_map)
    }

    pub(crate) fn capacity(&self) -> FrameMapLayout {
        self.layout
    }

    fn capture_enabled(&self) -> bool {
        matches!(self.control.requested_state(), Ok(RequestedState::Enabled))
    }

    fn abort_claim(&self, slot: usize) {
        // SAFETY: this producer owns the Writing claim; releasing it to Free
        // without Ready cannot expose metadata or pixels to the consumer.
        unsafe {
            (*slot_pointer(self.view, self.layout, slot))
                .state
                .store(0, Ordering::Release);
        }
    }

    pub(crate) fn publish(
        &mut self,
        width: u32,
        height: u32,
        timestamp_qpc: i64,
        pixels: &[u8],
    ) -> Result<Option<u64>, ProtocolError> {
        self.publish_inner(
            width,
            height,
            timestamp_qpc,
            pixels,
            #[cfg(test)]
            &mut || {},
            #[cfg(test)]
            &mut || {},
        )
    }

    fn publish_inner(
        &mut self,
        width: u32,
        height: u32,
        timestamp_qpc: i64,
        pixels: &[u8],
        #[cfg(test)] after_claim: &mut dyn FnMut(),
        #[cfg(test)] before_ready: &mut dyn FnMut(),
    ) -> Result<Option<u64>, ProtocolError> {
        checked_frame_metadata(&self.layout, width, height, pixels.len())?;
        if timestamp_qpc < 0
            || self
                .last_timestamp_qpc
                .is_some_and(|previous| timestamp_qpc < previous)
        {
            return Err(ProtocolError::InvalidMetadata("timestamp").into());
        }
        let sequence = self
            .last_sequence
            .checked_add(1)
            .filter(|sequence| *sequence != 0)
            .ok_or(ProtocolError::SequenceExhausted)?;
        if !self.capture_enabled() {
            return Ok(None);
        }
        let Some(slot) = (0..FRAME_SLOT_COUNT).find(|slot| {
            // SAFETY: the checked slot header is a live ABI atomic.
            let state = unsafe { &(*slot_pointer(self.view, self.layout, *slot)).state };
            state
                .compare_exchange(0, 1, Ordering::Acquire, Ordering::Relaxed)
                .is_ok()
        }) else {
            self.control.record_drop();
            return Ok(None);
        };
        #[cfg(test)]
        after_claim();
        if !self.capture_enabled() {
            self.abort_claim(slot);
            return Ok(None);
        }

        let metadata = checked_frame_metadata(&self.layout, width, height, pixels.len())?;
        // SAFETY: this producer exclusively owns the Writing slot. All writes
        // stay within validated payload bounds and precede Ready release.
        unsafe {
            let header = slot_pointer(self.view, self.layout, slot);
            ptr::addr_of_mut!((*header).sequence).write(sequence);
            ptr::addr_of_mut!((*header).format).write(BGRA8_FORMAT);
            ptr::addr_of_mut!((*header).width).write(width);
            ptr::addr_of_mut!((*header).height).write(height);
            ptr::addr_of_mut!((*header).stride).write(metadata.stride);
            ptr::addr_of_mut!((*header).payload_bytes).write(metadata.payload_bytes);
            ptr::addr_of_mut!((*header).timestamp_qpc).write(timestamp_qpc);
            ptr::addr_of_mut!((*header).payload_offset).write(PAYLOAD_OFFSET);
            ptr::addr_of_mut!((*header).reserved).write([0; 16]);
            ptr::copy_nonoverlapping(
                pixels.as_ptr(),
                header.cast::<u8>().add(PAYLOAD_OFFSET as usize),
                pixels.len(),
            );
            #[cfg(test)]
            before_ready();
            if !self.capture_enabled() {
                (*header).state.store(0, Ordering::Release);
                return Ok(None);
            }
            (*header).state.store(2, Ordering::Release);
        }
        self.last_sequence = sequence;
        self.last_timestamp_qpc = Some(timestamp_qpc);
        self.control.record_publication(sequence);
        if !self.event.0.is_null() {
            // SAFETY: the frame event remains open for self's lifetime.
            unsafe { SetEvent(self.event) }.ok();
        }
        Ok(Some(sequence))
    }
}

fn published_frame_map_is_smaller(actual: &FrameMapLayout, required: &FrameMapLayout) -> bool {
    actual.width < required.width
        || actual.height < required.height
        || actual.mapping_bytes < required.mapping_bytes
}

impl Drop for SharedFrameMap {
    fn drop(&mut self) {
        #[cfg(test)]
        if self.owned.is_some() {
            return;
        }
        // SAFETY: each OS resource is uniquely owned and closed exactly once.
        unsafe {
            let _ = UnmapViewOfFile(windows::Win32::System::Memory::MEMORY_MAPPED_VIEW_ADDRESS {
                Value: self.view.cast(),
            });
            let _ = CloseHandle(self.mapping);
            let _ = CloseHandle(self.event);
        }
    }
}

fn slot_pointer(view: *mut u8, layout: FrameMapLayout, slot: usize) -> *mut FrameSlotHeader {
    let offset = FRAME_MAP_HEADER_BYTES + slot * layout.slot_stride_bytes as usize;
    // SAFETY: callers validate layout and slot index before invoking this helper.
    unsafe { view.add(offset).cast::<FrameSlotHeader>() }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::mem::{offset_of, size_of};

    #[test]
    fn control_layout_and_enum_values_match_abi_v1() {
        assert_eq!(size_of::<ControlHeader>(), 256);
        assert_eq!(offset_of!(ControlHeader, magic), 0);
        assert_eq!(offset_of!(ControlHeader, abi_version), 8);
        assert_eq!(offset_of!(ControlHeader, control_bytes), 12);
        assert_eq!(offset_of!(ControlHeader, process_id), 16);
        assert_eq!(offset_of!(ControlHeader, requested_state), 20);
        assert_eq!(offset_of!(ControlHeader, target_hwnd), 24);
        assert_eq!(offset_of!(ControlHeader, session_generation), 32);
        assert_eq!(offset_of!(ControlHeader, session_nonce), 40);
        assert_eq!(offset_of!(ControlHeader, capture_fps), 56);
        assert_eq!(offset_of!(ControlHeader, backend_api), 60);
        assert_eq!(offset_of!(ControlHeader, backend_state), 64);
        assert_eq!(offset_of!(ControlHeader, terminal_status), 68);
        assert_eq!(offset_of!(ControlHeader, required_width), 72);
        assert_eq!(offset_of!(ControlHeader, required_height), 76);
        assert_eq!(offset_of!(ControlHeader, frame_map_generation), 80);
        assert_eq!(offset_of!(ControlHeader, core_heartbeat_qpc), 88);
        assert_eq!(offset_of!(ControlHeader, hook_heartbeat_qpc), 96);
        assert_eq!(offset_of!(ControlHeader, last_error_hresult), 104);
        assert_eq!(offset_of!(ControlHeader, frame_map_ready), 108);
        assert_eq!(offset_of!(ControlHeader, latest_published_sequence), 112);
        assert_eq!(offset_of!(ControlHeader, dropped_capture_ticks), 120);
        assert_eq!(offset_of!(ControlHeader, detour_calls), 128);
        assert_eq!(offset_of!(ControlHeader, completed_readbacks), 136);
        assert_eq!(offset_of!(ControlHeader, last_present_duration_qpc), 144);
        assert_eq!(offset_of!(ControlHeader, last_completed_readback_qpc), 152);
        assert_eq!(offset_of!(ControlHeader, required_mapping_bytes), 160);
        assert_eq!(
            offset_of!(ControlHeader, last_present_completed_sequence),
            168
        );
        assert_eq!(offset_of!(ControlHeader, last_readback_sequence), 176);
        assert_eq!(offset_of!(ControlHeader, reserved), 184);
        assert_eq!(
            size_of::<ControlHeader>() - offset_of!(ControlHeader, reserved),
            72
        );
        assert_eq!(
            [BackendApi::Unknown as u32, BackendApi::D3d11 as u32],
            [0, 1]
        );
        assert_eq!(
            [
                RequestedState::Disabled as u32,
                RequestedState::Enabled as u32,
                RequestedState::Stop as u32,
            ],
            [0, 1, 2]
        );
        assert_eq!(
            [
                BackendState::Initializing as u32,
                BackendState::AwaitingFrameMap as u32,
                BackendState::Active as u32,
                BackendState::ResizeRequired as u32,
                BackendState::Dormant as u32,
                BackendState::Error as u32,
            ],
            [0, 1, 2, 3, 4, 5]
        );
        assert_eq!(
            [
                TerminalStatus::None as u32,
                TerminalStatus::UnsupportedFormat as u32,
                TerminalStatus::DeviceLost as u32,
                TerminalStatus::ProtocolError as u32,
                TerminalStatus::BackendPanic as u32,
                TerminalStatus::HookTimeout as u32,
                TerminalStatus::AccessDenied as u32,
                TerminalStatus::DuplicateSession as u32,
            ],
            [0, 1, 2, 3, 4, 5, 6, 7]
        );
    }

    #[test]
    fn present_duration_releases_completed_sequence_after_payload() {
        let control = Control::new_test(0x1234);
        let sequence = control.record_detour_call();
        assert_eq!(sequence, 1);
        assert_eq!(
            control
                .header()
                .last_present_completed_sequence
                .load(Ordering::Acquire),
            0
        );

        control.record_present_duration_inner(sequence, 123, &mut || {
            assert_eq!(
                control
                    .header()
                    .last_present_duration_qpc
                    .load(Ordering::Acquire),
                123
            );
            assert_eq!(
                control
                    .header()
                    .last_present_completed_sequence
                    .load(Ordering::Acquire),
                0
            );
        });

        assert_eq!(
            control
                .header()
                .last_present_completed_sequence
                .load(Ordering::Acquire),
            1
        );
        assert!(control.header().reserved.iter().all(|byte| *byte == 0));
    }

    #[test]
    fn readback_releases_sequence_and_counter_after_timestamp() {
        let control = Control::new_test(0x1234);
        control.record_publication(7);
        control.record_readback_inner(7, 456, &mut || {
            assert_eq!(
                control
                    .header()
                    .last_completed_readback_qpc
                    .load(Ordering::Acquire),
                456
            );
            assert_eq!(
                control
                    .header()
                    .last_readback_sequence
                    .load(Ordering::Acquire),
                7
            );
            assert_eq!(
                control.header().completed_readbacks.load(Ordering::Acquire),
                0
            );
        });

        assert_eq!(
            control
                .header()
                .last_readback_sequence
                .load(Ordering::Acquire),
            7
        );
        assert_eq!(
            control.header().completed_readbacks.load(Ordering::Acquire),
            1
        );
        assert!(control.header().reserved.iter().all(|byte| *byte == 0));
    }

    #[test]
    fn metrics_extension_keeps_only_tail_reserved() {
        let mut control = Control::new_test(0x1234);
        control
            .header()
            .last_present_completed_sequence
            .store(3, Ordering::Release);
        control
            .header()
            .last_readback_sequence
            .store(5, Ordering::Release);
        assert!(control.snapshot().is_ok());

        control.header_mut().reserved[0] = 1;
        assert!(control.snapshot().is_err());
    }

    #[test]
    fn bootstrap_snapshot_validates_session_and_publishes_dormant() {
        let mut control = Control::new_test(0x1234);
        let snapshot = control.snapshot().unwrap();
        assert_eq!(snapshot.session_generation, 7);
        assert_eq!(snapshot.target_hwnd, 0x1234);
        assert_eq!(snapshot.capture_fps, 10);
        assert_eq!(snapshot.requested_state, RequestedState::Enabled);

        control.set_state(BackendState::Dormant);
        assert_eq!(
            control.snapshot().unwrap().backend_state,
            BackendState::Dormant
        );

        control.header_mut().session_generation = 0;
        assert!(control.snapshot().is_err());
    }

    #[test]
    fn snapshot_rejects_session_generation_torn_during_read() {
        let control = Control::new_test(0x1234);
        let view = control.view;
        let mut tear = || {
            // SAFETY: simulates Core replacing the shared session payload after
            // the reader consumed it; the field has its ABI-required alignment.
            unsafe {
                std::ptr::write_volatile(std::ptr::addr_of_mut!((*view).session_generation), 8)
            };
        };

        assert!(control.snapshot_inner(&mut tear).is_err());
    }

    #[test]
    fn snapshot_rejects_frame_ready_torn_during_read() {
        let mut control = Control::new_test(0x1234);
        control.header_mut().frame_map_generation = 1;
        let view = control.view;
        let mut tear = || {
            // SAFETY: simulates Core release-publishing readiness after the payload read.
            unsafe { (*view).frame_map_ready.store(1, Ordering::Release) };
        };

        assert!(control.snapshot_inner(&mut tear).is_err());
    }

    #[test]
    fn resize_required_publishes_complete_layout_before_state() {
        let mut control = Control::new_test(0x1234);
        control
            .header_mut()
            .frame_map_ready
            .store(1, Ordering::Release);
        let layout = FrameMapLayout::new(4, 8).unwrap();
        let mut observed = false;

        control
            .set_required_inner(layout, BackendState::ResizeRequired, &mut |control| {
                observed = true;
                let header = control.header();
                assert_eq!(header.frame_map_ready.load(Ordering::Acquire), 0);
                assert_eq!(header.required_width, 4);
                assert_eq!(header.required_height, 8);
                assert_eq!(header.required_mapping_bytes, 704);
            })
            .unwrap();

        assert!(observed);
    }

    struct NamedFrameResources {
        mapping: windows::Win32::Foundation::HANDLE,
        event: windows::Win32::Foundation::HANDLE,
    }

    impl Drop for NamedFrameResources {
        fn drop(&mut self) {
            // SAFETY: the test owns the only handles returned by the create calls.
            unsafe {
                let _ = CloseHandle(self.mapping);
                let _ = CloseHandle(self.event);
            }
        }
    }

    fn create_stale_frame_map(
        generation: u64,
        actual: FrameMapLayout,
        nonce: [u8; 16],
    ) -> NamedFrameResources {
        use windows::Win32::{
            Foundation::INVALID_HANDLE_VALUE,
            System::Memory::{CreateFileMappingW, PAGE_READWRITE},
            System::Threading::CreateEventW,
        };

        let pid = std::process::id();
        let name = wide(&format!(
            "Local\\ReTran.Hook.Frames.V1.{pid}.7.{generation}"
        ));
        let event_name = wide(&format!(
            "Local\\ReTran.Hook.FrameEvent.V1.{pid}.7.{generation}"
        ));
        let mapping = unsafe {
            CreateFileMappingW(
                INVALID_HANDLE_VALUE,
                None,
                PAGE_READWRITE,
                0,
                actual.mapping_bytes as u32,
                PCWSTR(name.as_ptr()),
            )
        }
        .expect("create stale frame mapping");
        let event = unsafe {
            CreateEventW(None, false, false, PCWSTR(event_name.as_ptr()))
        }
        .expect("create stale frame event");
        let view = unsafe {
            MapViewOfFile(
                mapping,
                FILE_MAP_ALL_ACCESS,
                0,
                0,
                actual.mapping_bytes as usize,
            )
        };
        assert!(!view.Value.is_null(), "map stale frame test section");
        unsafe {
            ptr::write(
                view.Value.cast::<crate::protocol::FrameMapHeader>(),
                crate::protocol::FrameMapHeader::new(actual, generation, nonce),
            );
            let _ = UnmapViewOfFile(view);
        }
        NamedFrameResources { mapping, event }
    }

    #[test]
    fn shared_frame_map_open_rejects_published_map_smaller_than_required() {
        let nonce = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
        let actual = FrameMapLayout::new(2, 2).unwrap();
        let required = [
            FrameMapLayout::new(4, 4).unwrap(),
            FrameMapLayout::new(8, 8).unwrap(),
        ];

        for (index, required) in required.into_iter().enumerate() {
            let generation = (index + 1) as u64;
            let _section = create_stale_frame_map(generation, actual, nonce);
            let mut control = Control::new_test(0x1234);
            control
                .header_mut()
                .frame_map_ready
                .store(1, Ordering::Release);
            control.header_mut().frame_map_generation = generation;
            control.header_mut().required_width = required.width;
            control.header_mut().required_height = required.height;
            control.header_mut().required_mapping_bytes = required.mapping_bytes;

            let result = SharedFrameMap::open(std::sync::Arc::new(control));
            if !matches!(
                result,
                Err(ControlError::Protocol(ProtocolError::FrameMapCapacity))
            ) {
                panic!("unexpected frame-map open result: {:?}", result.map(|_| ()));
            }
        }
    }

    fn test_publisher() -> (std::sync::Arc<Control>, SharedFrameMap) {
        let control = std::sync::Arc::new(Control::new_test(0x1234));
        let frame_map = SharedFrameMap::new_test(control.clone());
        (control, frame_map)
    }

    #[test]
    fn disabled_before_claim_does_not_write_slot() {
        let (control, mut frame_map) = test_publisher();
        control.set_requested_for_test(RequestedState::Disabled);

        let result = frame_map.publish(2, 2, 10, &[37; 16]).unwrap();

        assert_eq!(result, None);
        // SAFETY: the owned test mapping is idle and fully initialized.
        unsafe {
            assert_eq!(
                (*slot_pointer(frame_map.view, frame_map.layout, 0))
                    .state
                    .load(Ordering::Acquire),
                0
            );
            assert_eq!(
                (*slot_pointer(frame_map.view, frame_map.layout, 0)).sequence,
                0
            );
        }
    }

    #[test]
    fn stop_after_claim_aborts_before_writing() {
        let (control, mut frame_map) = test_publisher();
        let mut after_claim = || control.set_requested_for_test(RequestedState::Stop);

        let result = frame_map
            .publish_inner(2, 2, 10, &[37; 16], &mut after_claim, &mut || {})
            .unwrap();

        assert_eq!(result, None);
        // SAFETY: the owned test mapping is idle after the aborted claim.
        unsafe {
            let header = slot_pointer(frame_map.view, frame_map.layout, 0);
            assert_eq!((*header).state.load(Ordering::Acquire), 0);
            assert_eq!((*header).sequence, 0);
        }
        assert_eq!(
            control
                .header()
                .latest_published_sequence
                .load(Ordering::Acquire),
            0
        );
    }

    #[test]
    #[allow(non_snake_case)]
    fn CoreHeartbeatTimeout_DisablesWriter() {
        let (control, mut frame_map) = test_publisher();
        let snapshot = control.snapshot().unwrap();
        control
            .header()
            .core_heartbeat_qpc
            .store(100, Ordering::Release);

        assert!(!control.disable_if_core_stale(
            snapshot.session_generation,
            snapshot.session_nonce,
            600,
            500
        ));
        assert!(control.disable_if_core_stale(
            snapshot.session_generation,
            snapshot.session_nonce,
            601,
            500
        ));
        assert_eq!(control.requested_state().unwrap(), RequestedState::Disabled);
        assert_eq!(frame_map.publish(2, 2, 10, &[37; 16]).unwrap(), None);
    }

    #[test]
    fn core_heartbeat_fresh_recheck_suppresses_disable() {
        let control = Control::new_test(0x1234);
        let snapshot = control.snapshot().unwrap();
        control
            .header()
            .core_heartbeat_qpc
            .store(100, Ordering::Release);
        let mut refresh = |control: &Control| {
            control
                .header()
                .core_heartbeat_qpc
                .store(601, Ordering::Release);
        };

        assert!(!control.disable_if_core_stale_inner(
            snapshot.session_generation,
            snapshot.session_nonce,
            601,
            500,
            &mut refresh,
        ));
        assert_eq!(control.requested_state().unwrap(), RequestedState::Enabled);
    }

    #[test]
    fn old_timeout_does_not_disable_replacement_generation_or_nonce() {
        for replace_generation in [true, false] {
            let control = Control::new_test(0x1234);
            let snapshot = control.snapshot().unwrap();
            control
                .header()
                .core_heartbeat_qpc
                .store(100, Ordering::Release);
            let mut replace = |control: &Control| {
                // SAFETY: this owned test header is live; the write simulates Core's
                // complete bootstrap replacement immediately before the final check.
                unsafe {
                    if replace_generation {
                        ptr::write_volatile(
                            ptr::addr_of_mut!((*control.view).session_generation),
                            8,
                        );
                    } else {
                        ptr::write_volatile(
                            ptr::addr_of_mut!((*control.view).session_nonce),
                            [9; 16],
                        );
                    }
                }
            };

            assert!(!control.disable_if_core_stale_inner(
                snapshot.session_generation,
                snapshot.session_nonce,
                601,
                500,
                &mut replace,
            ));
            assert_eq!(control.requested_state().unwrap(), RequestedState::Enabled);
            let replacement = control.snapshot().unwrap();
            if replace_generation {
                assert_eq!(replacement.session_generation, 8);
            } else {
                assert_eq!(replacement.session_nonce, [9; 16]);
            }
        }
    }

    #[test]
    #[allow(non_snake_case)]
    fn StopDuringReadback_DoesNotPublish() {
        let (control, mut frame_map) = test_publisher();
        let mut before_ready = || control.set_requested_for_test(RequestedState::Stop);

        let result = frame_map
            .publish_inner(2, 2, 10, &[37; 16], &mut || {}, &mut before_ready)
            .unwrap();

        assert_eq!(result, None);
        // SAFETY: the owned test mapping is idle after the aborted claim.
        unsafe {
            assert_eq!(
                (*slot_pointer(frame_map.view, frame_map.layout, 0))
                    .state
                    .load(Ordering::Acquire),
                0
            );
        }
        assert_eq!(
            control
                .header()
                .latest_published_sequence
                .load(Ordering::Acquire),
            0
        );
    }
}
