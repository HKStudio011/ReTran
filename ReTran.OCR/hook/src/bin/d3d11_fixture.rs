//! Deterministic D3D11 renderer used by ReTran's local hook acceptance tests.
//!
//! BGRA8 frames store their little-endian `u64` sequence in the first eight
//! bytes; every other pixel uses `(sequence * 37, sequence * 67, sequence * 97,
//! 255)` modulo 256 in B, G, R, A order. The startup-only `r10g10b10a2` format
//! uses actual packed 10-bit RGB pixels for unsupported-format acceptance. A CPU
//! readback compares every byte in the selected format before each native Present
//! call. The default is a finite, three-frame windowed run; `--frames 0` keeps the
//! pre-existing swapchain alive until its window closes.

use std::{
    env,
    ffi::c_void,
    fmt::Write as _,
    fs,
    io::Write as _,
    mem::{size_of, transmute_copy, zeroed},
    path::{Path, PathBuf},
    process::ExitCode,
    ptr::{null, null_mut},
};

use windows::core::{GUID, HRESULT};

const DXGI_FORMAT_R10G10B10A2_UNORM: u32 = 24;
const DXGI_FORMAT_B8G8R8A8_UNORM: u32 = 87;
const DXGI_USAGE_RENDER_TARGET_OUTPUT: u32 = 32;
const DXGI_SWAP_EFFECT_DISCARD: u32 = 0;
const DXGI_SWAP_EFFECT_SEQUENTIAL: u32 = 1;
const DXGI_SWAP_EFFECT_FLIP_DISCARD: u32 = 4;
const DXGI_SWAP_CHAIN_FLAG_ALLOW_MODE_SWITCH: u32 = 0x2;
const D3D11_DRIVER_TYPE_HARDWARE: u32 = 1;
const D3D11_CREATE_DEVICE_BGRA_SUPPORT: u32 = 0x20;
const D3D11_SDK_VERSION: u32 = 7;
const D3D11_USAGE_STAGING: u32 = 3;
const D3D11_MAP_READ: u32 = 1;
const D3D11_CPU_ACCESS_READ: u32 = 0x20000;
const DXGI_ERROR_DEVICE_REMOVED: HRESULT = HRESULT(0x887A_0005_u32 as i32);
const IID_ID3D11_TEXTURE2D: GUID = GUID::from_u128(0x6f15aaf2_d208_4e89_9ab4_489535d34f9c);
const IID_IDXGI_SWAP_CHAIN1: GUID = GUID::from_u128(0x790a45f7_0d42_4876_983a_0a55cfe6f4aa);

type Hwnd = *mut c_void;
type Hinstance = *mut c_void;
type Hmodule = *mut c_void;
type Handle = *mut c_void;

#[repr(C)]
struct Point {
    x: i32,
    y: i32,
}

#[repr(C)]
struct Rect {
    left: i32,
    top: i32,
    right: i32,
    bottom: i32,
}

#[repr(C)]
struct Msg {
    hwnd: Hwnd,
    message: u32,
    w_param: usize,
    l_param: isize,
    time: u32,
    point: Point,
    private: u32,
}

#[repr(C)]
struct WndClassExW {
    size: u32,
    style: u32,
    wnd_proc: Option<unsafe extern "system" fn(Hwnd, u32, usize, isize) -> isize>,
    class_extra: i32,
    window_extra: i32,
    instance: Hinstance,
    icon: Handle,
    cursor: Handle,
    background: Handle,
    menu_name: *const u16,
    class_name: *const u16,
    small_icon: Handle,
}

#[repr(C)]
struct DxgiRational {
    numerator: u32,
    denominator: u32,
}

#[repr(C)]
struct DxgiModeDesc {
    width: u32,
    height: u32,
    refresh_rate: DxgiRational,
    format: u32,
    scanline_ordering: u32,
    scaling: u32,
}

#[repr(C)]
struct DxgiSampleDesc {
    count: u32,
    quality: u32,
}

#[repr(C)]
struct DxgiSwapChainDesc {
    buffer_desc: DxgiModeDesc,
    sample_desc: DxgiSampleDesc,
    buffer_usage: u32,
    buffer_count: u32,
    output_window: Hwnd,
    windowed: i32,
    swap_effect: u32,
    flags: u32,
}

#[repr(C)]
struct DxgiPresentParameters {
    dirty_rects_count: u32,
    dirty_rects: *const Rect,
    scroll_rect: *const Rect,
    scroll_offset: *const Point,
}

#[repr(C)]
struct D3d11Texture2DDesc {
    width: u32,
    height: u32,
    mip_levels: u32,
    array_size: u32,
    format: u32,
    sample_desc: DxgiSampleDesc,
    usage: u32,
    bind_flags: u32,
    cpu_access_flags: u32,
    misc_flags: u32,
}

#[repr(C)]
struct D3d11MappedSubresource {
    data: *mut c_void,
    row_pitch: u32,
    depth_pitch: u32,
}

#[link(name = "d3d11")]
unsafe extern "system" {
    fn D3D11CreateDeviceAndSwapChain(
        adapter: *mut c_void,
        driver_type: u32,
        software: Hmodule,
        flags: u32,
        feature_levels: *const u32,
        feature_level_count: u32,
        sdk_version: u32,
        swap_chain_desc: *const DxgiSwapChainDesc,
        swap_chain: *mut *mut c_void,
        device: *mut *mut c_void,
        selected_feature_level: *mut u32,
        immediate_context: *mut *mut c_void,
    ) -> HRESULT;
}

#[link(name = "kernel32")]
unsafe extern "system" {
    fn GetModuleHandleW(module_name: *const u16) -> Hmodule;
    fn Sleep(milliseconds: u32);
}

#[link(name = "user32")]
unsafe extern "system" {
    fn RegisterClassExW(window_class: *const WndClassExW) -> u16;
    fn UnregisterClassW(class_name: *const u16, instance: Hinstance) -> i32;
    fn CreateWindowExW(
        extended_style: u32,
        class_name: *const u16,
        window_name: *const u16,
        style: u32,
        x: i32,
        y: i32,
        width: i32,
        height: i32,
        parent: Hwnd,
        menu: Handle,
        instance: Hinstance,
        parameter: *const c_void,
    ) -> Hwnd;
    fn DestroyWindow(hwnd: Hwnd) -> i32;
    fn DefWindowProcW(hwnd: Hwnd, message: u32, w_param: usize, l_param: isize) -> isize;
    fn PostQuitMessage(exit_code: i32);
    fn ShowWindow(hwnd: Hwnd, command: i32) -> i32;
    fn UpdateWindow(hwnd: Hwnd) -> i32;
    fn AdjustWindowRect(rect: *mut Rect, style: u32, has_menu: i32) -> i32;
    fn PeekMessageW(
        message: *mut Msg,
        hwnd: Hwnd,
        filter_min: u32,
        filter_max: u32,
        remove: u32,
    ) -> i32;
    fn TranslateMessage(message: *const Msg) -> i32;
    fn DispatchMessageW(message: *const Msg) -> isize;
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
enum Mode {
    Windowed,
    Exclusive,
}

impl Mode {
    fn as_str(self) -> &'static str {
        match self {
            Self::Windowed => "windowed",
            Self::Exclusive => "exclusive",
        }
    }

    fn refresh_rate(self) -> DxgiRational {
        match self {
            Self::Windowed => DxgiRational {
                numerator: 60,
                denominator: 1,
            },
            Self::Exclusive => DxgiRational {
                numerator: 0,
                denominator: 0,
            },
        }
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
enum FixtureFormat {
    Bgra8,
    R10G10B10A2Unorm,
}

impl FixtureFormat {
    fn as_str(self) -> &'static str {
        match self {
            Self::Bgra8 => "BGRA8",
            Self::R10G10B10A2Unorm => "R10G10B10A2_UNORM",
        }
    }

    fn dxgi_format(self) -> u32 {
        match self {
            Self::Bgra8 => DXGI_FORMAT_B8G8R8A8_UNORM,
            Self::R10G10B10A2Unorm => DXGI_FORMAT_R10G10B10A2_UNORM,
        }
    }

    fn sequence_contract(self) -> &'static str {
        match self {
            Self::Bgra8 => "first 8 bytes as little-endian u64",
            Self::R10G10B10A2Unorm => {
                "packed 10-bit RGB channels with opaque alpha; no sequence prefix"
            }
        }
    }

    fn color_contract(self) -> &'static str {
        match self {
            Self::Bgra8 => "[(sequence*37)%256,(sequence*67)%256,(sequence*97)%256,255]",
            Self::R10G10B10A2Unorm => {
                "[(sequence*37)&1023,(sequence*67)&1023,(sequence*97)&1023,3] packed as R10G10B10A2"
            }
        }
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
enum PresentApi {
    Present,
    Present1,
}

impl PresentApi {
    fn as_str(self) -> &'static str {
        match self {
            Self::Present => "Present",
            Self::Present1 => "Present1",
        }
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
enum FixtureSwapEffect {
    FlipDiscard,
    Discard,
    Sequential,
}

impl FixtureSwapEffect {
    fn as_str(self) -> &'static str {
        match self {
            Self::FlipDiscard => "FLIP_DISCARD",
            Self::Discard => "DISCARD",
            Self::Sequential => "SEQUENTIAL",
        }
    }

    fn dxgi_swap_effect(self) -> u32 {
        match self {
            Self::FlipDiscard => DXGI_SWAP_EFFECT_FLIP_DISCARD,
            Self::Discard => DXGI_SWAP_EFFECT_DISCARD,
            Self::Sequential => DXGI_SWAP_EFFECT_SEQUENTIAL,
        }
    }
}

#[derive(Clone, Debug)]
struct Config {
    mode: Mode,
    present_api: PresentApi,
    format: FixtureFormat,
    swap_effect: FixtureSwapEffect,
    frames: u64,
    width: u32,
    height: u32,
    report: PathBuf,
    resize: Option<(u64, u32, u32)>,
    device_error_at: Option<u64>,
    set_fullscreen: bool,
}

impl Config {
    fn parse(args: Vec<String>) -> Result<Self, String> {
        let mut mode = Mode::Windowed;
        let mut present_api = PresentApi::Present;
        let mut format = FixtureFormat::Bgra8;
        let mut swap_effect = FixtureSwapEffect::FlipDiscard;
        let mut frames = 3;
        let mut width = 320;
        let mut height = 180;
        let mut report = None;
        let mut set_fullscreen = false;
        let mut resize_at = None;
        let mut resize_width = None;
        let mut resize_height = None;
        let mut device_error_at = None;
        let mut index = 0;
        while index < args.len() {
            let option = args[index].as_str();
            let value = |index: usize| -> Result<&str, String> {
                args.get(index + 1)
                    .map(String::as_str)
                    .ok_or_else(|| format!("{option} requires a value"))
            };
            match option {
                "--mode" => {
                    mode = match value(index)? {
                        "windowed" => Mode::Windowed,
                        "exclusive" => Mode::Exclusive,
                        other => return Err(format!("unsupported --mode '{other}'")),
                    };
                }
                "--present" => {
                    present_api = match value(index)? {
                        "present" => PresentApi::Present,
                        "present1" => PresentApi::Present1,
                        other => return Err(format!("unsupported --present '{other}'")),
                    };
                }
                "--format" => {
                    format = match value(index)? {
                        "bgra8" => FixtureFormat::Bgra8,
                        "r10g10b10a2" => FixtureFormat::R10G10B10A2Unorm,
                        other => return Err(format!("unsupported --format '{other}'")),
                    };
                }
                "--swap-effect" => {
                    swap_effect = match value(index)? {
                        "flip-discard" => FixtureSwapEffect::FlipDiscard,
                        "discard" => FixtureSwapEffect::Discard,
                        "sequential" => FixtureSwapEffect::Sequential,
                        other => return Err(format!("unsupported --swap-effect '{other}'")),
                    };
                }
                "--frames" => frames = parse_number(option, value(index)?)?,
                "--width" => width = parse_dimension(option, value(index)?)?,
                "--height" => height = parse_dimension(option, value(index)?)?,
                "--report" => report = Some(PathBuf::from(value(index)?)),
                "--resize-at" => resize_at = Some(parse_sequence(option, value(index)?)?),
                "--resize-width" => {
                    resize_width = Some(parse_dimension(option, value(index)?)?);
                }
                "--resize-height" => {
                    resize_height = Some(parse_dimension(option, value(index)?)?);
                }
                "--device-error-at" => {
                    device_error_at = Some(parse_sequence(option, value(index)?)?);
                }
                "--set-fullscreen" => {
                    set_fullscreen = true;
                    index += 1;
                    continue;
                }
                _ => return Err(format!("unknown option '{option}'")),
            }
            index += 2;
        }

        if mode == Mode::Windowed && swap_effect != FixtureSwapEffect::FlipDiscard {
            return Err("--swap-effect discard/sequential requires --mode exclusive".to_owned());
        }
        if (resize_width.is_some() || resize_height.is_some()) && resize_at.is_none() {
            return Err("--resize-width/--resize-height require --resize-at".to_owned());
        }
        if resize_at.is_some() && frames != 0 && resize_at > Some(frames) {
            return Err("--resize-at must occur within --frames".to_owned());
        }
        if device_error_at.is_some() && frames != 0 && device_error_at > Some(frames) {
            return Err("--device-error-at must occur within --frames".to_owned());
        }
        if u64::from(width) * u64::from(height) < 2 {
            return Err("width * height must be at least two pixels".to_owned());
        }
        let resize = resize_at.map(|at| {
            (
                at,
                resize_width.unwrap_or(width),
                resize_height.unwrap_or(height),
            )
        });
        if let Some((_, width, height)) = resize {
            if u64::from(width) * u64::from(height) < 2 {
                return Err("resize width * height must be at least two pixels".to_owned());
            }
        }
        let report = report.unwrap_or_else(|| default_report_path(mode, present_api));
        Ok(Self {
            mode,
            present_api,
            format,
            swap_effect,
            frames,
            width,
            height,
            report,
            resize,
            device_error_at,
            set_fullscreen,
        })
    }
}

fn parse_number(option: &str, value: &str) -> Result<u64, String> {
    value
        .parse()
        .map_err(|_| format!("{option} expects a nonnegative integer, got '{value}'"))
}

fn parse_sequence(option: &str, value: &str) -> Result<u64, String> {
    let sequence = parse_number(option, value)?;
    if sequence == 0 {
        return Err(format!("{option} is one-based and must be nonzero"));
    }
    Ok(sequence)
}

fn parse_dimension(option: &str, value: &str) -> Result<u32, String> {
    let dimension = parse_number(option, value)?;
    if !(1..=16_384).contains(&dimension) {
        return Err(format!("{option} must be in 1..=16384"));
    }
    Ok(dimension as u32)
}

fn default_report_path(mode: Mode, present_api: PresentApi) -> PathBuf {
    let root = env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(env::temp_dir)
        .join("Temp")
        .join("opencode")
        .join("retran-hook");
    root.join(format!(
        "d3d11-fixture-{}-{}.json",
        mode.as_str(),
        present_api.as_str()
    ))
}

fn expected_frame(sequence: u64, width: u32, height: u32, format: FixtureFormat) -> Vec<u8> {
    let mut bytes = vec![0; width as usize * height as usize * 4];
    match format {
        FixtureFormat::Bgra8 => {
            let color = [
                sequence.wrapping_mul(37) as u8,
                sequence.wrapping_mul(67) as u8,
                sequence.wrapping_mul(97) as u8,
                255,
            ];
            for pixel in bytes.chunks_exact_mut(4) {
                pixel.copy_from_slice(&color);
            }
            bytes[..8].copy_from_slice(&sequence.to_le_bytes());
        }
        FixtureFormat::R10G10B10A2Unorm => {
            let red = (sequence.wrapping_mul(37) & 0x3ff) as u32;
            let green = (sequence.wrapping_mul(67) & 0x3ff) as u32;
            let blue = (sequence.wrapping_mul(97) & 0x3ff) as u32;
            let packed = red | (green << 10) | (blue << 20) | (3_u32 << 30);
            for pixel in bytes.chunks_exact_mut(4) {
                pixel.copy_from_slice(&packed.to_le_bytes());
            }
        }
    }
    bytes
}

struct ComPtr(*mut c_void);

impl ComPtr {
    fn null() -> Self {
        Self(null_mut())
    }

    fn as_ptr(&self) -> *mut c_void {
        self.0
    }

    fn require(self, name: &str) -> Result<Self, String> {
        if self.0.is_null() {
            Err(format!("{name} returned a null interface"))
        } else {
            Ok(self)
        }
    }

    fn query(&self, iid: &GUID) -> Result<Self, String> {
        let mut result = null_mut();
        // SAFETY: this is a live COM object; QueryInterface is slot zero and
        // the output points to storage that remains valid for the call.
        let hr = unsafe {
            let query: unsafe extern "system" fn(
                *mut c_void,
                *const GUID,
                *mut *mut c_void,
            ) -> HRESULT = vtable_fn(self.0, 0);
            query(self.0, iid, &mut result)
        };
        let result = Self(result);
        check_hr(hr, "QueryInterface")?;
        result.require("QueryInterface")
    }
}

impl Drop for ComPtr {
    fn drop(&mut self) {
        if self.0.is_null() {
            return;
        }
        // SAFETY: Release is IUnknown slot two. ComPtr uniquely owns one
        // reference and never calls Release more than once.
        unsafe {
            let release: unsafe extern "system" fn(*mut c_void) -> u32 = vtable_fn(self.0, 2);
            release(self.0);
        }
    }
}

/// Resolves one function pointer from a COM vtable.
///
/// # Safety
///
/// `object` must be a live COM interface whose vtable has a function pointer
/// at `index`, and `T` must be that method's exact ABI signature.
unsafe fn vtable_fn<T>(object: *mut c_void, index: usize) -> T {
    assert_eq!(size_of::<T>(), size_of::<*mut c_void>());
    // SAFETY: upheld by the caller; every COM vtable starts at offset zero.
    let vtable = unsafe { *(object.cast::<*mut *mut c_void>()) };
    // SAFETY: the caller guarantees that this slot exists.
    let address = unsafe { *vtable.add(index) };
    // SAFETY: the size assertion and caller's exact-signature contract make
    // copying the pointer bits into T valid.
    unsafe { transmute_copy(&address) }
}

fn check_hr(hr: HRESULT, operation: &str) -> Result<(), String> {
    if hr.0 < 0 {
        Err(format!(
            "{operation} failed with HRESULT 0x{:08X}",
            hr.0 as u32
        ))
    } else {
        Ok(())
    }
}

struct Window {
    hwnd: Hwnd,
    instance: Hinstance,
    class_name: Vec<u16>,
}

impl Window {
    fn new(width: u32, height: u32) -> Result<Self, String> {
        let class_name: Vec<u16> = "ReTran.D3D11.Fixture.Window\0".encode_utf16().collect();
        let title: Vec<u16> = "ReTran D3D11 Fixture\0".encode_utf16().collect();
        // SAFETY: null requests the current executable module.
        let instance = unsafe { GetModuleHandleW(null()) };
        if instance.is_null() {
            return Err("GetModuleHandleW returned null".to_owned());
        }
        let window_class = WndClassExW {
            size: size_of::<WndClassExW>() as u32,
            style: 0x0003,
            wnd_proc: Some(window_proc),
            class_extra: 0,
            window_extra: 0,
            instance,
            icon: null_mut(),
            cursor: null_mut(),
            background: null_mut(),
            menu_name: null(),
            class_name: class_name.as_ptr(),
            small_icon: null_mut(),
        };
        // SAFETY: all pointers refer to live, correctly terminated structures.
        if unsafe { RegisterClassExW(&window_class) } == 0 {
            return Err("RegisterClassExW failed".to_owned());
        }
        let style = 0x00CF_0000_u32;
        let mut rect = Rect {
            left: 0,
            top: 0,
            right: width as i32,
            bottom: height as i32,
        };
        // SAFETY: rect is writable and style describes a menu-less window.
        if unsafe { AdjustWindowRect(&mut rect, style, 0) } == 0 {
            // SAFETY: this class was successfully registered above.
            unsafe { UnregisterClassW(class_name.as_ptr(), instance) };
            return Err("AdjustWindowRect failed".to_owned());
        }
        // SAFETY: class/title are NUL-terminated and outlive the call; the
        // instance owns the registered window procedure.
        let hwnd = unsafe {
            CreateWindowExW(
                0,
                class_name.as_ptr(),
                title.as_ptr(),
                style,
                i32::MIN,
                i32::MIN,
                rect.right - rect.left,
                rect.bottom - rect.top,
                null_mut(),
                null_mut(),
                instance,
                null(),
            )
        };
        if hwnd.is_null() {
            // SAFETY: no window remains for this registered class.
            unsafe { UnregisterClassW(class_name.as_ptr(), instance) };
            return Err("CreateWindowExW failed".to_owned());
        }
        // SAFETY: hwnd was just created and is owned by this Window.
        unsafe {
            ShowWindow(hwnd, 5);
            UpdateWindow(hwnd);
        }
        Ok(Self {
            hwnd,
            instance,
            class_name,
        })
    }

    fn pump_messages(&self) -> bool {
        loop {
            // SAFETY: MSG is plain output storage; null HWND accepts messages
            // for every window owned by this thread.
            let mut message: Msg = unsafe { zeroed() };
            // SAFETY: message is writable and all other arguments are valid.
            if unsafe { PeekMessageW(&mut message, null_mut(), 0, 0, 1) } == 0 {
                return true;
            }
            if message.message == 0x0012 {
                return false;
            }
            // SAFETY: PeekMessageW initialized this message.
            unsafe {
                TranslateMessage(&message);
                DispatchMessageW(&message);
            }
        }
    }
}

impl Drop for Window {
    fn drop(&mut self) {
        // SAFETY: this thread created the window and class. DestroyWindow is
        // harmless when the message loop already destroyed the HWND.
        unsafe {
            DestroyWindow(self.hwnd);
            UnregisterClassW(self.class_name.as_ptr(), self.instance);
        }
    }
}

unsafe extern "system" fn window_proc(
    hwnd: Hwnd,
    message: u32,
    w_param: usize,
    l_param: isize,
) -> isize {
    if message == 0x0002 {
        // SAFETY: WM_DESTROY is being handled on the window's owning thread.
        unsafe { PostQuitMessage(0) };
        return 0;
    }
    // SAFETY: unhandled messages use the system default procedure.
    unsafe { DefWindowProcW(hwnd, message, w_param, l_param) }
}

struct FrameCheck {
    expected_sequence: u64,
    actual_sequence: u64,
    compared_bytes: usize,
    expected_prefix: Vec<u8>,
    actual_prefix: Vec<u8>,
}

struct Renderer {
    back_buffer: ComPtr,
    staging: ComPtr,
    context: ComPtr,
    swap_chain1: Option<ComPtr>,
    swap_chain: ComPtr,
    device: ComPtr,
    window: Window,
    exclusive: bool,
    fullscreen: bool,
    format: FixtureFormat,
    width: u32,
    height: u32,
}

/// Whether the swapchain descriptor starts windowed.
///
/// Direct exclusive creates a fullscreen swapchain; a `--set-fullscreen`
/// exclusive probe deliberately starts windowed and transitions with
/// SetFullscreenState so creation-state failure stays distinguishable from
/// transition failure. Reporting uses this descriptor truth, not the
/// requested mode alone.
fn initially_windowed(config: &Config) -> bool {
    config.mode == Mode::Windowed || config.set_fullscreen
}

fn swap_chain_desc(config: &Config, output_window: Hwnd) -> DxgiSwapChainDesc {
    DxgiSwapChainDesc {
        buffer_desc: DxgiModeDesc {
            width: config.width,
            height: config.height,
            refresh_rate: config.mode.refresh_rate(),
            format: config.format.dxgi_format(),
            scanline_ordering: 0,
            scaling: 0,
        },
        sample_desc: DxgiSampleDesc {
            count: 1,
            quality: 0,
        },
        buffer_usage: DXGI_USAGE_RENDER_TARGET_OUTPUT,
        buffer_count: 2,
        output_window,
        windowed: i32::from(initially_windowed(config)),
        swap_effect: config.swap_effect.dxgi_swap_effect(),
        flags: if config.mode == Mode::Exclusive {
            DXGI_SWAP_CHAIN_FLAG_ALLOW_MODE_SWITCH
        } else {
            0
        },
    }
}

fn get_fullscreen_state(swap_chain: *mut c_void) -> Result<bool, String> {
    let mut fullscreen = 0;
    // SAFETY: swap_chain is live; slot eleven is GetFullscreenState. The output
    // pointer is valid and a null target requests no IDXGIOutput reference.
    let hr = unsafe {
        let get_fullscreen: unsafe extern "system" fn(
            *mut c_void,
            *mut i32,
            *mut *mut c_void,
        ) -> HRESULT = vtable_fn(swap_chain, 11);
        get_fullscreen(swap_chain, &mut fullscreen, null_mut())
    };
    check_hr(hr, "IDXGISwapChain::GetFullscreenState")?;
    Ok(fullscreen != 0)
}

fn set_fullscreen_state(swap_chain: *mut c_void) -> Result<(), String> {
    // SAFETY: swap_chain is live; slot ten is SetFullscreenState. TRUE selects
    // fullscreen mode and a null target lets DXGI choose the window's output.
    let hr = unsafe {
        let set_fullscreen: unsafe extern "system" fn(
            *mut c_void,
            i32,
            *mut *mut c_void,
        ) -> HRESULT = vtable_fn(swap_chain, 10);
        set_fullscreen(swap_chain, 1, null_mut())
    };
    check_hr(hr, "IDXGISwapChain::SetFullscreenState")
}

impl Renderer {
    fn new(window: Window, config: &Config) -> Result<Self, String> {
        let desc = swap_chain_desc(config, window.hwnd);
        let mut swap_chain = null_mut();
        let mut device = null_mut();
        let mut context = null_mut();
        // SAFETY: the descriptor has exact C layout and all output pointers
        // are valid. Null adapter/feature-level pointers select D3D defaults.
        let hr = unsafe {
            D3D11CreateDeviceAndSwapChain(
                null_mut(),
                D3D11_DRIVER_TYPE_HARDWARE,
                null_mut(),
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                null(),
                0,
                D3D11_SDK_VERSION,
                &desc,
                &mut swap_chain,
                &mut device,
                null_mut(),
                &mut context,
            )
        };
        let swap_chain = ComPtr(swap_chain);
        let device = ComPtr(device);
        let context = ComPtr(context);
        check_hr(hr, "D3D11CreateDeviceAndSwapChain")?;
        let swap_chain = swap_chain.require("D3D11CreateDeviceAndSwapChain swapchain")?;
        let device = device.require("D3D11CreateDeviceAndSwapChain device")?;
        let context = context.require("D3D11CreateDeviceAndSwapChain context")?;
        let swap_chain1 = if config.present_api == PresentApi::Present1 {
            Some(swap_chain.query(&IID_IDXGI_SWAP_CHAIN1)?)
        } else {
            None
        };
        let fullscreen = if config.set_fullscreen {
            set_fullscreen_state(swap_chain.as_ptr())?;
            get_fullscreen_state(swap_chain.as_ptr())?
        } else {
            get_fullscreen_state(swap_chain.as_ptr())?
        };
        let expected_fullscreen = config.mode == Mode::Exclusive;
        if fullscreen != expected_fullscreen {
            return Err(format!(
                "IDXGISwapChain::GetFullscreenState reported {fullscreen} after direct creation; expected {expected_fullscreen}; HRESULT 0x00000000"
            ));
        }
        let mut renderer = Self {
            back_buffer: ComPtr::null(),
            staging: ComPtr::null(),
            context,
            swap_chain1,
            swap_chain,
            device,
            window,
            exclusive: config.mode == Mode::Exclusive,
            fullscreen,
            format: config.format,
            width: config.width,
            height: config.height,
        };
        renderer.create_size_resources()?;
        Ok(renderer)
    }

    fn create_size_resources(&mut self) -> Result<(), String> {
        let mut back_buffer = null_mut();
        // SAFETY: GetBuffer is IDXGISwapChain slot nine; the IID identifies
        // ID3D11Texture2D and output storage is valid.
        let hr = unsafe {
            let get_buffer: unsafe extern "system" fn(
                *mut c_void,
                u32,
                *const GUID,
                *mut *mut c_void,
            ) -> HRESULT = vtable_fn(self.swap_chain.as_ptr(), 9);
            get_buffer(
                self.swap_chain.as_ptr(),
                0,
                &IID_ID3D11_TEXTURE2D,
                &mut back_buffer,
            )
        };
        let back_buffer = ComPtr(back_buffer);
        check_hr(hr, "IDXGISwapChain::GetBuffer")?;
        self.back_buffer = back_buffer.require("IDXGISwapChain::GetBuffer")?;

        let desc = D3d11Texture2DDesc {
            width: self.width,
            height: self.height,
            mip_levels: 1,
            array_size: 1,
            format: self.format.dxgi_format(),
            sample_desc: DxgiSampleDesc {
                count: 1,
                quality: 0,
            },
            usage: D3D11_USAGE_STAGING,
            bind_flags: 0,
            cpu_access_flags: D3D11_CPU_ACCESS_READ,
            misc_flags: 0,
        };
        let mut staging = null_mut();
        // SAFETY: CreateTexture2D is ID3D11Device slot five; the descriptor
        // and output are valid and no initial data is supplied.
        let hr = unsafe {
            let create: unsafe extern "system" fn(
                *mut c_void,
                *const D3d11Texture2DDesc,
                *const c_void,
                *mut *mut c_void,
            ) -> HRESULT = vtable_fn(self.device.as_ptr(), 5);
            create(self.device.as_ptr(), &desc, null(), &mut staging)
        };
        let staging = ComPtr(staging);
        check_hr(hr, "ID3D11Device::CreateTexture2D")?;
        self.staging = staging.require("ID3D11Device::CreateTexture2D")?;
        Ok(())
    }

    fn resize(&mut self, width: u32, height: u32) -> Result<(), String> {
        self.back_buffer = ComPtr::null();
        self.staging = ComPtr::null();
        // SAFETY: ResizeBuffers is IDXGISwapChain slot thirteen. Every
        // back-buffer reference owned by this fixture was released above.
        let hr = unsafe {
            let resize: unsafe extern "system" fn(*mut c_void, u32, u32, u32, u32, u32) -> HRESULT =
                vtable_fn(self.swap_chain.as_ptr(), 13);
            resize(
                self.swap_chain.as_ptr(),
                0,
                width,
                height,
                self.format.dxgi_format(),
                0,
            )
        };
        check_hr(hr, "IDXGISwapChain::ResizeBuffers")?;
        self.width = width;
        self.height = height;
        self.create_size_resources()
    }

    fn render_and_verify(&self, sequence: u64) -> Result<FrameCheck, String> {
        let expected = expected_frame(sequence, self.width, self.height, self.format);
        let row_bytes = self.width as usize * 4;
        // SAFETY: UpdateSubresource is context slot forty-eight. The source
        // contains height rows of row_bytes and remains alive for the call.
        unsafe {
            let update: unsafe extern "system" fn(
                *mut c_void,
                *mut c_void,
                u32,
                *const c_void,
                *const c_void,
                u32,
                u32,
            ) = vtable_fn(self.context.as_ptr(), 48);
            update(
                self.context.as_ptr(),
                self.back_buffer.as_ptr(),
                0,
                null(),
                expected.as_ptr().cast(),
                row_bytes as u32,
                expected.len() as u32,
            );
        }

        // SAFETY: CopyResource is context slot forty-seven. Both textures
        // have identical format and dimensions and belong to this device.
        unsafe {
            let copy: unsafe extern "system" fn(*mut c_void, *mut c_void, *mut c_void) =
                vtable_fn(self.context.as_ptr(), 47);
            copy(
                self.context.as_ptr(),
                self.staging.as_ptr(),
                self.back_buffer.as_ptr(),
            );
        }
        // SAFETY: Map is context slot fourteen and mapped is valid output.
        let mut mapped: D3d11MappedSubresource = unsafe { zeroed() };
        // SAFETY: staging is CPU-readable and D3D11_MAP_READ is its only map.
        let hr = unsafe {
            let map: unsafe extern "system" fn(
                *mut c_void,
                *mut c_void,
                u32,
                u32,
                u32,
                *mut D3d11MappedSubresource,
            ) -> HRESULT = vtable_fn(self.context.as_ptr(), 14);
            map(
                self.context.as_ptr(),
                self.staging.as_ptr(),
                0,
                D3D11_MAP_READ,
                0,
                &mut mapped,
            )
        };
        check_hr(hr, "ID3D11DeviceContext::Map")?;
        let copy_result = (|| {
            if mapped.data.is_null() || (mapped.row_pitch as usize) < row_bytes {
                return Err("staging texture returned an invalid mapping".to_owned());
            }
            let mut actual = vec![0_u8; expected.len()];
            for row in 0..self.height as usize {
                // SAFETY: Map exposes row_pitch bytes per row and each copy
                // stays within both the mapped row and the actual allocation.
                unsafe {
                    std::ptr::copy_nonoverlapping(
                        mapped
                            .data
                            .cast::<u8>()
                            .add(row * mapped.row_pitch as usize),
                        actual.as_mut_ptr().add(row * row_bytes),
                        row_bytes,
                    );
                }
            }
            Ok(actual)
        })();
        // SAFETY: Unmap is context slot fifteen and balances the successful
        // Map above on every copy path, including malformed mappings.
        unsafe {
            let unmap: unsafe extern "system" fn(*mut c_void, *mut c_void, u32) =
                vtable_fn(self.context.as_ptr(), 15);
            unmap(self.context.as_ptr(), self.staging.as_ptr(), 0);
        }
        let actual: Vec<u8> = copy_result?;
        if actual != expected {
            let mismatch = actual
                .iter()
                .zip(&expected)
                .position(|(actual, expected)| actual != expected)
                .unwrap_or(0);
            return Err(format!(
                "BGRA mismatch at byte {mismatch}: actual 0x{:02X}, expected 0x{:02X}",
                actual[mismatch], expected[mismatch]
            ));
        }
        let actual_sequence = u64::from_le_bytes(actual[..8].try_into().unwrap());
        Ok(FrameCheck {
            expected_sequence: sequence,
            actual_sequence,
            compared_bytes: actual.len(),
            expected_prefix: expected[..expected.len().min(16)].to_vec(),
            actual_prefix: actual[..actual.len().min(16)].to_vec(),
        })
    }

    fn present(&self, api: PresentApi) -> Result<HRESULT, String> {
        let hr = match api {
            PresentApi::Present => {
                // SAFETY: Present is IDXGISwapChain slot eight. The fixture
                // forwards the native HRESULT without inventing a detour.
                unsafe {
                    let present: unsafe extern "system" fn(*mut c_void, u32, u32) -> HRESULT =
                        vtable_fn(self.swap_chain.as_ptr(), 8);
                    present(self.swap_chain.as_ptr(), 0, 0)
                }
            }
            PresentApi::Present1 => {
                let swap_chain1 = self
                    .swap_chain1
                    .as_ref()
                    .ok_or_else(|| "Present1 swapchain is unavailable".to_owned())?;
                // SAFETY: all-zero present parameters request no dirty rects
                // or scrolling; Present1 is IDXGISwapChain1 slot twenty-two.
                let parameters: DxgiPresentParameters = unsafe { zeroed() };
                // SAFETY: parameters outlives the native call and its null
                // pointers agree with DirtyRectsCount = 0.
                unsafe {
                    let present1: unsafe extern "system" fn(
                        *mut c_void,
                        u32,
                        u32,
                        *const DxgiPresentParameters,
                    ) -> HRESULT = vtable_fn(swap_chain1.as_ptr(), 22);
                    present1(swap_chain1.as_ptr(), 0, 0, &parameters)
                }
            }
        };
        check_hr(hr, api.as_str())?;
        Ok(hr)
    }
}

impl Drop for Renderer {
    fn drop(&mut self) {
        if self.exclusive && self.fullscreen && !self.swap_chain.as_ptr().is_null() {
            // SAFETY: leave exclusive mode before the owned swapchain releases
            // its final reference; null output restores the desktop mode.
            unsafe {
                let set_fullscreen: unsafe extern "system" fn(
                    *mut c_void,
                    i32,
                    *mut c_void,
                ) -> HRESULT = vtable_fn(self.swap_chain.as_ptr(), 10);
                let _ = set_fullscreen(self.swap_chain.as_ptr(), 0, null_mut());
            }
        }
    }
}

struct Report {
    config: Config,
    hwnd: usize,
    pid: u32,
    frames_checked: u64,
    presents: u64,
    last_hresult: HRESULT,
    last_check: FrameCheck,
    resize_applied: bool,
    final_width: u32,
    final_height: u32,
    fullscreen: bool,
}

impl Report {
    fn to_json(&self) -> String {
        let refresh_rate = self.config.mode.refresh_rate();
        let mut json = String::new();
        write!(
            json,
            concat!(
                "{{\n",
                "  \"report_version\": 1,\n",
                "  \"status\": \"ok\",\n",
                "  \"mode\": \"{}\",\n",
                "  \"present_api\": \"{}\",\n",
                "  \"swap_effect\": \"{}\",\n",
                "  \"pid\": {},\n",
                "  \"hwnd\": \"0x{:X}\",\n",
                "  \"swapchain_created_before_external_attach\": true,\n",
                "  \"requested_display_mode\": {{\"width\": {}, \"height\": {}, \"refresh_numerator\": {}, \"refresh_denominator\": {}, \"windowed_at_creation\": {}, \"allow_mode_switch\": {}}},\n",
                "  \"fullscreen\": {},\n",
                "  \"get_fullscreen_state_hresult\": \"0x00000000\",\n",
                "  \"initial_size\": [{}, {}],\n",
                "  \"final_size\": [{}, {}],\n",
                "  \"frames_checked\": {},\n",
                "  \"present_calls\": {},\n",
                "  \"last_present_hresult\": \"0x{:08X}\",\n",
                "  \"resize_applied\": {},\n",
                "  \"pixel_contract\": {{\"format\": \"{}\", \"sequence\": \"{}\", \"base_bgra\": \"{}\"}},\n",
                "  \"self_check\": {{\"exact_bgra_match\": {}, \"exact_format_match\": true, \"expected_sequence\": {}, \"actual_sequence\": {}, \"compared_bytes_last_frame\": {}, \"expected_prefix_hex\": \"{}\", \"actual_prefix_hex\": \"{}\"}}\n",
                "}}"
            ),
            self.config.mode.as_str(),
            self.config.present_api.as_str(),
            self.config.swap_effect.as_str(),
            self.pid,
            self.hwnd,
            self.config.width,
            self.config.height,
            refresh_rate.numerator,
            refresh_rate.denominator,
            initially_windowed(&self.config),
            self.config.mode == Mode::Exclusive,
            self.fullscreen,
            self.config.width,
            self.config.height,
            self.final_width,
            self.final_height,
            self.frames_checked,
            self.presents,
            self.last_hresult.0 as u32,
            self.resize_applied,
            self.config.format.as_str(),
            self.config.format.sequence_contract(),
            self.config.format.color_contract(),
            self.config.format == FixtureFormat::Bgra8,
            self.last_check.expected_sequence,
            self.last_check.actual_sequence,
            self.last_check.compared_bytes,
            hex(&self.last_check.expected_prefix),
            hex(&self.last_check.actual_prefix),
        )
        .unwrap();
        json
    }
}

fn hex(bytes: &[u8]) -> String {
    let mut output = String::with_capacity(bytes.len() * 2);
    for byte in bytes {
        write!(output, "{byte:02X}").unwrap();
    }
    output
}

fn run(config: Config) -> Result<Report, String> {
    let window = Window::new(config.width, config.height)?;
    let hwnd = window.hwnd as usize;
    let mut renderer = Renderer::new(window, &config)?;
    let refresh_rate = config.mode.refresh_rate();
    println!(
        "FIXTURE_READY {{\"pid\":{},\"hwnd\":\"0x{:X}\",\"mode\":\"{}\",\"present_api\":\"{}\",\"format\":\"{}\",\"swap_effect\":\"{}\",\"width\":{},\"height\":{},\"refresh_numerator\":{},\"refresh_denominator\":{},\"windowed_at_creation\":{},\"allow_mode_switch\":{},\"fullscreen\":{},\"get_fullscreen_state_hresult\":\"0x00000000\",\"swapchain_preexisting\":true}}",
        std::process::id(),
        hwnd,
        config.mode.as_str(),
        config.present_api.as_str(),
        config.format.as_str(),
        config.swap_effect.as_str(),
        config.width,
        config.height,
        refresh_rate.numerator,
        refresh_rate.denominator,
        initially_windowed(&config),
        config.mode == Mode::Exclusive,
        renderer.fullscreen
    );
    std::io::stdout()
        .flush()
        .map_err(|error| format!("stdout flush failed: {error}"))?;

    let mut sequence = 1_u64;
    let mut frames_checked = 0;
    let mut presents = 0;
    let mut last_hresult = HRESULT(0);
    let mut last_check = None;
    let mut resize_applied = false;
    while config.frames == 0 || sequence <= config.frames {
        if !renderer.window.pump_messages() {
            break;
        }
        if let Some((at, width, height)) = config.resize {
            if at == sequence {
                renderer.resize(width, height)?;
                resize_applied = true;
            }
        }
        let check = renderer.render_and_verify(sequence)?;
        frames_checked += 1;
        last_check = Some(check);
        if config.device_error_at == Some(sequence) {
            return Err(format!(
                "simulated fixture device error at sequence {sequence}: HRESULT 0x{:08X}",
                DXGI_ERROR_DEVICE_REMOVED.0 as u32
            ));
        }
        last_hresult = renderer.present(config.present_api)?;
        presents += 1;
        sequence = sequence
            .checked_add(1)
            .ok_or_else(|| "frame sequence exhausted".to_owned())?;
        // SAFETY: Sleep has no pointer preconditions; one millisecond avoids a
        // busy loop during an unbounded pre-injection run.
        unsafe { Sleep(1) };
    }
    let last_check = last_check.ok_or_else(|| "no frame was rendered and verified".to_owned())?;
    let final_width = renderer.width;
    let final_height = renderer.height;
    Ok(Report {
        hwnd,
        pid: std::process::id(),
        frames_checked,
        presents,
        last_hresult,
        last_check,
        resize_applied,
        final_width,
        final_height,
        fullscreen: renderer.fullscreen,
        config,
    })
}

fn failure_json(config: &Config, error: &str) -> String {
    let refresh_rate = config.mode.refresh_rate();
    format!(
        "{{\n  \"report_version\": 1,\n  \"status\": \"error\",\n  \"mode\": \"{}\",\n  \"present_api\": \"{}\",\n  \"swap_effect\": \"{}\",\n  \"format\": \"{}\",\n  \"requested_display_mode\": {{\"width\": {}, \"height\": {}, \"refresh_numerator\": {}, \"refresh_denominator\": {}, \"windowed_at_creation\": {}, \"allow_mode_switch\": {}}},\n  \"device_error_simulation_requested\": {},\n  \"error\": \"{}\"\n}}",
        config.mode.as_str(),
        config.present_api.as_str(),
        config.swap_effect.as_str(),
        config.format.as_str(),
        config.width,
        config.height,
        refresh_rate.numerator,
        refresh_rate.denominator,
        initially_windowed(config),
        config.mode == Mode::Exclusive,
        config.device_error_at.is_some(),
        json_escape(error)
    )
}

fn json_escape(value: &str) -> String {
    let mut output = String::new();
    for character in value.chars() {
        match character {
            '"' => output.push_str("\\\""),
            '\\' => output.push_str("\\\\"),
            '\n' => output.push_str("\\n"),
            '\r' => output.push_str("\\r"),
            '\t' => output.push_str("\\t"),
            character if character < ' ' => write!(output, "\\u{:04x}", character as u32).unwrap(),
            character => output.push(character),
        }
    }
    output
}

fn write_report(path: &Path, json: &str) -> Result<(), String> {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent)
            .map_err(|error| format!("cannot create {}: {error}", parent.display()))?;
    }
    fs::write(path, json).map_err(|error| format!("cannot write {}: {error}", path.display()))
}

fn usage() {
    println!(
        "d3d11_fixture [--mode windowed|exclusive] [--present present|present1]\n\
         [--format bgra8|r10g10b10a2]\n\
         [--swap-effect flip-discard|discard|sequential (exclusive only for non-default)]\n\
         [--frames N] [--width N] [--height N] [--report PATH]\n\
         [--resize-at N [--resize-width N] [--resize-height N]]\n\
         [--device-error-at N]\n\
         Defaults: three windowed Present frames at 320x180; --frames 0 runs until closed."
    );
}

fn main() -> ExitCode {
    let args: Vec<String> = env::args().skip(1).collect();
    if args.iter().any(|arg| arg == "--help" || arg == "-h") {
        usage();
        return ExitCode::SUCCESS;
    }
    let config = match Config::parse(args) {
        Ok(config) => config,
        Err(error) => {
            eprintln!("{error}");
            usage();
            return ExitCode::from(2);
        }
    };
    match run(config.clone()) {
        Ok(report) => {
            let json = report.to_json();
            if let Err(error) = write_report(&report.config.report, &json) {
                eprintln!("{error}");
                return ExitCode::FAILURE;
            }
            println!("{json}");
            ExitCode::SUCCESS
        }
        Err(error) => {
            let json = failure_json(&config, &error);
            if let Err(report_error) = write_report(&config.report, &json) {
                eprintln!("{report_error}");
            }
            eprintln!("{error}");
            ExitCode::FAILURE
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn frame_bytes_encode_little_endian_sequence_and_bgra_color() {
        assert_eq!(
            expected_frame(1, 2, 2, FixtureFormat::Bgra8),
            [1, 0, 0, 0, 0, 0, 0, 0, 37, 67, 97, 255, 37, 67, 97, 255,]
        );
        assert_eq!(
            &expected_frame(0x0102_0304_0506_0708, 2, 1, FixtureFormat::Bgra8)[..8],
            &[8, 7, 6, 5, 4, 3, 2, 1]
        );
    }

    #[test]
    fn exclusive_uses_direct_fullscreen_creation_with_mode_switch() {
        let config = Config::parse(
            ["--mode", "exclusive", "--width", "1920", "--height", "1080"]
                .into_iter()
                .map(str::to_owned)
                .collect(),
        )
        .unwrap();
        let desc = swap_chain_desc(&config, null_mut());
        assert_eq!(0, desc.windowed);
        assert_eq!(0x2, desc.flags);
        assert_eq!(
            (1920, 1080),
            (desc.buffer_desc.width, desc.buffer_desc.height)
        );
        assert_eq!(0, desc.buffer_desc.refresh_rate.numerator);
        assert_eq!(0, desc.buffer_desc.refresh_rate.denominator);
    }

    #[test]
    fn initially_windowed_reflects_set_fullscreen_transition() {
        let windowed = Config::parse(Vec::new()).unwrap();
        assert!(initially_windowed(&windowed));

        let direct_exclusive = Config::parse(
            ["--mode", "exclusive"]
                .into_iter()
                .map(str::to_owned)
                .collect(),
        )
        .unwrap();
        assert!(!initially_windowed(&direct_exclusive));

        let transitioning = Config::parse(
            ["--mode", "exclusive", "--set-fullscreen"]
                .into_iter()
                .map(str::to_owned)
                .collect(),
        )
        .unwrap();
        assert!(initially_windowed(&transitioning));
    }

    #[test]
    fn windowed_descriptor_and_default_format_stay_unchanged() {
        let config = Config::parse(Vec::new()).unwrap();
        let desc = swap_chain_desc(&config, null_mut());
        assert_eq!(FixtureFormat::Bgra8, config.format);
        assert_eq!(1, desc.windowed);
        assert_eq!(0, desc.flags);
        assert_eq!(DXGI_FORMAT_B8G8R8A8_UNORM, desc.buffer_desc.format);
        assert_eq!(FixtureSwapEffect::FlipDiscard, config.swap_effect);
        assert_eq!(60, desc.buffer_desc.refresh_rate.numerator);
        assert_eq!(1, desc.buffer_desc.refresh_rate.denominator);
    }

    #[test]
    fn startup_non_bgra_format_uses_real_packed_10_bit_pixels() {
        let config = Config::parse(
            ["--format", "r10g10b10a2"]
                .into_iter()
                .map(str::to_owned)
                .collect(),
        )
        .unwrap();
        assert_eq!(FixtureFormat::R10G10B10A2Unorm, config.format);
        let desc = swap_chain_desc(&config, null_mut());
        assert_eq!(DXGI_FORMAT_R10G10B10A2_UNORM, desc.buffer_desc.format);
        assert_eq!(
            expected_frame(1, 2, 1, config.format),
            [0x25, 0x0C, 0x11, 0xC6, 0x25, 0x0C, 0x11, 0xC6]
        );
    }

    #[test]
    fn exclusive_discard_and_sequential_descriptors_are_distinct() {
        for (name, expected, raw) in [
            ("discard", FixtureSwapEffect::Discard, 0),
            ("sequential", FixtureSwapEffect::Sequential, 1),
        ] {
            let config = Config::parse(
                ["--mode", "exclusive", "--swap-effect", name]
                    .into_iter()
                    .map(str::to_owned)
                    .collect(),
            )
            .unwrap();
            let desc = swap_chain_desc(&config, null_mut());
            assert_eq!(expected, config.swap_effect);
            assert_eq!(raw, desc.swap_effect);
            assert_eq!(0, desc.windowed);
        }
    }

    #[test]
    fn windowed_rejects_exclusive_swap_effect_probes() {
        let error = Config::parse(
            ["--swap-effect", "discard"]
                .into_iter()
                .map(str::to_owned)
                .collect(),
        )
        .unwrap_err();
        assert!(error.contains("requires --mode exclusive"));
    }

    #[test]
    fn defaults_are_a_finite_windowed_present_run() {
        let config = Config::parse(Vec::new()).unwrap();
        assert_eq!(Mode::Windowed, config.mode);
        assert_eq!(PresentApi::Present, config.present_api);
        assert_eq!(3, config.frames);
        assert_eq!((320, 180), (config.width, config.height));
    }

    #[test]
    fn controls_select_present1_resize_and_device_error() {
        let config = Config::parse(
            [
                "--mode",
                "exclusive",
                "--present",
                "present1",
                "--frames",
                "0",
                "--resize-at",
                "4",
                "--resize-width",
                "640",
                "--resize-height",
                "360",
                "--device-error-at",
                "8",
            ]
            .into_iter()
            .map(str::to_owned)
            .collect(),
        )
        .unwrap();
        assert_eq!(Mode::Exclusive, config.mode);
        assert_eq!(PresentApi::Present1, config.present_api);
        assert_eq!(0, config.frames);
        assert_eq!(Some((4, 640, 360)), config.resize);
        assert_eq!(Some(8), config.device_error_at);
    }

    #[test]
    fn resize_dimensions_require_a_resize_sequence() {
        let error = Config::parse(
            ["--resize-width", "640"]
                .into_iter()
                .map(str::to_owned)
                .collect(),
        )
        .unwrap_err();
        assert!(error.contains("--resize-at"));
    }
}
