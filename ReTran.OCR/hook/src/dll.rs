//! Minimal DLL entry point and the long-lived dormant session worker.

use std::sync::{
    Arc,
    atomic::{AtomicBool, Ordering},
};

use windows::{
    Win32::{
        Foundation::{CloseHandle, HMODULE},
        System::{
            LibraryLoader::DisableThreadLibraryCalls,
            SystemServices::{DLL_PROCESS_ATTACH, DLL_PROCESS_DETACH},
            Threading::{CreateThread, Sleep, THREAD_CREATION_FLAGS, WaitForSingleObject},
        },
    },
    core::BOOL,
};

use crate::{
    control::{
        BackendState, Control, ControlSnapshot, RequestedState, TerminalStatus, qpc, qpc_frequency,
    },
    d3d11::{attach_frame_map, disable_after_panic, disable_session, enable_session},
};

static PROCESS_EXITING: AtomicBool = AtomicBool::new(false);
const WORKER_WAIT_MS: u32 = 100;

pub(crate) fn ffi_guard<T>(
    call: impl FnOnce() -> T,
    fallback: impl FnOnce() -> T,
    terminal: T,
) -> T {
    match std::panic::catch_unwind(std::panic::AssertUnwindSafe(call)) {
        Ok(value) => value,
        Err(_) => match std::panic::catch_unwind(std::panic::AssertUnwindSafe(fallback)) {
            Ok(value) => value,
            Err(_) => terminal,
        },
    }
}

/// Receives Windows loader notifications and defers session work to a worker.
///
/// # Safety
///
/// Windows must call this only as the DLL entry point with the documented
/// module handle, reason code, and reserved value.
#[unsafe(no_mangle)]
pub unsafe extern "system" fn DllMain(
    module: HMODULE,
    reason: u32,
    _reserved: *mut core::ffi::c_void,
) -> BOOL {
    ffi_guard(
        || {
            match reason {
                DLL_PROCESS_ATTACH => {
                    // SAFETY: this is the current DLL module; disabling thread
                    // callbacks avoids later loader-lock notifications.
                    unsafe { DisableThreadLibraryCalls(module) }.ok();
                    // SAFETY: the entry point has no pointer parameter and the
                    // returned handle is closed immediately, leaving the worker
                    // independent of DllMain's loader lock.
                    let thread = unsafe {
                        CreateThread(
                            None,
                            0,
                            Some(session_thread),
                            None,
                            THREAD_CREATION_FLAGS(0),
                            None,
                        )
                    };
                    match thread {
                        Ok(thread) => {
                            // SAFETY: this is the worker handle returned above.
                            unsafe { CloseHandle(thread) }.ok();
                            BOOL(1)
                        }
                        Err(_) => BOOL(0),
                    }
                }
                DLL_PROCESS_DETACH => {
                    PROCESS_EXITING.store(true, Ordering::Release);
                    BOOL(1)
                }
                _ => BOOL(1),
            }
        },
        || BOOL(0),
        BOOL(0),
    )
}

unsafe extern "system" fn session_thread(_parameter: *mut core::ffi::c_void) -> u32 {
    ffi_guard(
        || {
            session_worker();
            0
        },
        || {
            disable_after_panic();
            0
        },
        0,
    )
}

fn session_worker() {
    let control = loop {
        if PROCESS_EXITING.load(Ordering::Acquire) {
            return;
        }
        match Control::open_current() {
            Ok(control) => break Arc::new(control),
            Err(_) => {
                // SAFETY: Sleep has no pointer preconditions; this bounded pause
                // avoids a busy loop if Core is still publishing bootstrap.
                unsafe { Sleep(WORKER_WAIT_MS) };
            }
        }
    };

    let core_timeout_qpc = match qpc_frequency() {
        Ok(frequency) if frequency > 0 => frequency.saturating_mul(2),
        _ => return,
    };
    let mut active_generation = None;
    while !PROCESS_EXITING.load(Ordering::Acquire) {
        match control.snapshot() {
            Ok(snapshot) if snapshot.requested_state == RequestedState::Enabled => {
                if active_generation != Some(snapshot.session_generation) {
                    if active_generation.is_some() {
                        disable_session(&control, false);
                    }
                    active_generation = None;
                    match enable_session(control.clone()) {
                        Ok(()) => active_generation = Some(snapshot.session_generation),
                        Err(error) => {
                            control.fail(TerminalStatus::ProtocolError, error.hresult());
                        }
                    }
                } else if control.disable_if_core_stale(
                    snapshot.session_generation,
                    snapshot.session_nonce,
                    qpc().unwrap_or(0),
                    core_timeout_qpc,
                ) {
                    disable_session(&control, true);
                    active_generation = None;
                } else if snapshot.frame_map_ready
                    && matches!(
                        snapshot.backend_state,
                        BackendState::AwaitingFrameMap | BackendState::ResizeRequired
                    )
                {
                    if let Err(error) = attach_frame_map(&control) {
                        control.fail(TerminalStatus::ProtocolError, error.hresult());
                    }
                }
                control.heartbeat(qpc().unwrap_or(0));
            }
            Ok(snapshot) => {
                handle_inactive_snapshot(&control, &mut active_generation, &snapshot);
            }
            Err(_) => {
                if active_generation.take().is_some() {
                    // An invalid reset header is never rewritten; only local
                    // capture resources are disabled until Core publishes valid state.
                    disable_capture_locally(&control);
                }
            }
        }
        // SAFETY: the stable control event remains open for the worker lifetime;
        // every wait is bounded so disable/reset state is also polled.
        unsafe { WaitForSingleObject(control.event(), WORKER_WAIT_MS) };
    }
    disable_capture_locally(&control);
}

fn handle_inactive_snapshot(
    control: &Arc<Control>,
    active_generation: &mut Option<u64>,
    snapshot: &ControlSnapshot,
) {
    if active_generation.take().is_some() {
        disable_session(control, snapshot.terminal_status == TerminalStatus::None);
    } else if snapshot.terminal_status == TerminalStatus::None {
        // A late LoadLibrary worker can first observe an already-disabled bootstrap.
        control.set_state(BackendState::Dormant);
    }
}

fn disable_capture_locally(control: &Arc<Control>) {
    disable_session(control, false);
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicBool, Ordering};

    #[test]
    fn ffi_panic_uses_fallback_without_unwinding() {
        let disabled = AtomicBool::new(false);
        let result = ffi_guard(
            || -> i32 { panic!("injected unit-test panic") },
            || {
                disabled.store(true, Ordering::Release);
                0x1234
            },
            0,
        );

        assert_eq!(result, 0x1234);
        assert!(disabled.load(Ordering::Acquire));
    }

    #[test]
    fn late_worker_disabled_before_first_enable_becomes_dormant() {
        let control = Arc::new(Control::new_test(0x1234));
        control.set_requested_for_test(RequestedState::Disabled);
        let snapshot = control.snapshot().unwrap();
        let mut active_generation = None;

        handle_inactive_snapshot(&control, &mut active_generation, &snapshot);

        assert_eq!(
            control.snapshot().unwrap().backend_state,
            BackendState::Dormant
        );
        assert_eq!(active_generation, None);
    }

    #[test]
    fn ffi_fallback_panic_uses_terminal_value_without_unwinding() {
        let result = ffi_guard(
            || -> i32 { panic!("injected unit-test call panic") },
            || -> i32 { panic!("injected unit-test fallback panic") },
            0x5678,
        );

        assert_eq!(result, 0x5678);
    }
}
