//! Event-driven Win32 visibility, power, and session probes.
use crate::{LAST_EVENT_US, VISIBILITY_DIRTY, WM_WATCHDOG_WAKE};
use std::sync::atomic::{AtomicU32, AtomicU64, Ordering};
use std::time::{Instant, SystemTime, UNIX_EPOCH};
use windows::Win32::{
    Foundation::*,
    Graphics::{
        Dwm::{DWMWA_CLOAKED, DWMWA_EXTENDED_FRAME_BOUNDS, DwmGetWindowAttribute},
        Gdi::{GetMonitorInfoW, HMONITOR, MONITOR_DEFAULTTONULL, MONITORINFO, MonitorFromWindow},
    },
    System::{
        Power::{GetSystemPowerStatus, SYSTEM_POWER_STATUS},
        StationsAndDesktops::{
            CloseDesktop, DESKTOP_ACCESS_FLAGS, DESKTOP_CONTROL_FLAGS, OpenInputDesktop,
        },
        Threading::GetCurrentThreadId,
    },
    UI::{
        Accessibility::{HWINEVENTHOOK, SetWinEventHook, UnhookWinEvent},
        Shell::{
            QUNS_PRESENTATION_MODE, QUNS_RUNNING_D3D_FULL_SCREEN, SHQueryUserNotificationState,
        },
        WindowsAndMessaging::*,
    },
};

const DESKTOP_READOBJECTS_ACCESS: u32 = 0x0001;
const LOCATION_DEBOUNCE_US: u64 = 50_000;

static HOOK_THREAD_ID: AtomicU32 = AtomicU32::new(0);
static LAST_LOCATION_US: AtomicU64 = AtomicU64::new(0);

#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub struct PowerSnapshot {
    pub on_battery: bool,
    pub os_battery_saver: bool,
}

#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub struct RawRect {
    pub left: i32,
    pub top: i32,
    pub right: i32,
    pub bottom: i32,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RawWindow {
    pub pid: u32,
    pub class_name: String,
    pub is_visible: bool,
    pub is_iconic: bool,
    pub is_cloaked: bool,
    pub is_transparent_overlay: bool,
    pub is_zoomed: bool,
    pub on_target_monitor: bool,
    pub rect: Option<RawRect>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DesktopSnapshot {
    pub quns_fullscreen: bool,
    pub monitor_rect: RawRect,
    pub work_rect: RawRect,
    pub foreground: Option<RawWindow>,
    pub z_order: Vec<RawWindow>,
}

pub fn monotonic_us() -> u64 {
    static START: std::sync::OnceLock<Instant> = std::sync::OnceLock::new();
    let origin = START.get_or_init(Instant::now);
    origin.elapsed().as_micros() as u64
}

pub fn unix_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0)
}

/// Samples Windows AC/DC line status and OS Battery Saver metadata.
/// `ACLineStatus == 0` is offline/battery; `SystemStatusFlag == 1` is OS Battery Saver metadata.
pub fn sample_power_status() -> PowerSnapshot {
    let mut status = SYSTEM_POWER_STATUS::default();
    let ok = unsafe { GetSystemPowerStatus(&mut status) }.is_ok();
    if !ok {
        return PowerSnapshot::default();
    }
    PowerSnapshot {
        on_battery: status.ACLineStatus == 0,
        os_battery_saver: status.SystemStatusFlag == 1,
    }
}

/// Probes whether the current interactive input desktop is locked (lock screen / secure UAC).
pub fn is_session_locked() -> bool {
    unsafe {
        match OpenInputDesktop(
            DESKTOP_CONTROL_FLAGS(0),
            false,
            DESKTOP_ACCESS_FLAGS(DESKTOP_READOBJECTS_ACCESS),
        ) {
            Ok(desk) => {
                let _ = CloseDesktop(desk);
                false
            }
            Err(_) => true,
        }
    }
}

unsafe extern "system" fn win_event_proc(
    _hook: HWINEVENTHOOK,
    event: u32,
    hwnd: HWND,
    id_object: i32,
    _id_child: i32,
    _event_thread: u32,
    _event_time: u32,
) {
    // Destroyed HWNDs may already be invalid. Only filter by event metadata.
    if matches!(
        event,
        EVENT_OBJECT_LOCATIONCHANGE
            | EVENT_OBJECT_DESTROY
            | EVENT_OBJECT_HIDE
            | EVENT_OBJECT_SHOW
            | EVENT_OBJECT_CLOAKED
            | EVENT_OBJECT_UNCLOAKED
    ) && (id_object != OBJID_WINDOW.0 || hwnd.0.is_null())
    {
        return;
    }
    // Skip child controls (buttons, tooltips, list items) to avoid waking the daemon on UI noise.
    if matches!(
        event,
        EVENT_OBJECT_HIDE | EVENT_OBJECT_SHOW | EVENT_OBJECT_CLOAKED | EVENT_OBJECT_UNCLOAKED
    ) && (unsafe { GetWindowLongW(hwnd, GWL_STYLE) } as u32 & WS_CHILD.0) != 0
    {
        return;
    }
    if event == EVENT_OBJECT_LOCATIONCHANGE {
        let fg = unsafe { GetForegroundWindow() };
        if fg != hwnd {
            return;
        }
        let now = monotonic_us();
        let prev = LAST_LOCATION_US.load(Ordering::Relaxed);
        if now.saturating_sub(prev) < LOCATION_DEBOUNCE_US {
            return;
        }
        LAST_LOCATION_US.store(now, Ordering::Relaxed);
    }

    LAST_EVENT_US.store(monotonic_us(), Ordering::Release);
    if !VISIBILITY_DIRTY.swap(true, Ordering::AcqRel) {
        let tid = HOOK_THREAD_ID.load(Ordering::Acquire);
        if tid != 0 {
            unsafe {
                let _ = PostThreadMessageW(tid, WM_WATCHDOG_WAKE, WPARAM(0), LPARAM(0));
            }
        }
    }
}

/// RAII WinEvent hook registration installed on the daemon's message-pump thread.
/// Uses `WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS` for zero continuous polling.
pub struct WinEventWatcher {
    hooks: Vec<HWINEVENTHOOK>,
}

impl WinEventWatcher {
    pub fn install() -> Self {
        let tid = unsafe { GetCurrentThreadId() };
        HOOK_THREAD_ID.store(tid, Ordering::Release);
        let flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
        let ranges = [
            (EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND),
            (EVENT_SYSTEM_MOVESIZEEND, EVENT_SYSTEM_MOVESIZEEND),
            (EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND),
            (EVENT_OBJECT_DESTROY, EVENT_OBJECT_HIDE), // includes SHOW
            (EVENT_OBJECT_CLOAKED, EVENT_OBJECT_UNCLOAKED),
            (EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE),
        ];
        let mut hooks = Vec::with_capacity(ranges.len());
        for (min, max) in ranges {
            let h = unsafe { SetWinEventHook(min, max, None, Some(win_event_proc), 0, 0, flags) };
            if !h.0.is_null() {
                hooks.push(h);
            }
        }
        Self { hooks }
    }

    pub fn installed_count(&self) -> usize {
        self.hooks.len()
    }
}

impl Drop for WinEventWatcher {
    fn drop(&mut self) {
        HOOK_THREAD_ID.store(0, Ordering::Release);
        for hook in self.hooks.drain(..) {
            unsafe {
                let _ = UnhookWinEvent(hook);
            }
        }
    }
}

fn to_raw_rect(r: RECT) -> RawRect {
    RawRect {
        left: r.left,
        top: r.top,
        right: r.right,
        bottom: r.bottom,
    }
}

unsafe fn is_transparent_overlay(hwnd: HWND) -> bool {
    unsafe {
        let ex = GetWindowLongW(hwnd, GWL_EXSTYLE) as u32;
        if ex & WS_EX_TRANSPARENT.0 != 0 {
            return true;
        }
        if ex & WS_EX_LAYERED.0 != 0 {
            let mut alpha = 255u8;
            let mut flags = LAYERED_WINDOW_ATTRIBUTES_FLAGS(0);
            if GetLayeredWindowAttributes(hwnd, None, Some(&mut alpha), Some(&mut flags)).is_ok()
                && (flags.0 & LWA_ALPHA.0) != 0
                && alpha == 0
            {
                return true;
            }
        }
        false
    }
}

unsafe fn window_visual_rect(hwnd: HWND) -> Option<RawRect> {
    unsafe {
        let mut rect = RECT::default();
        if DwmGetWindowAttribute(
            hwnd,
            DWMWA_EXTENDED_FRAME_BOUNDS,
            std::ptr::from_mut(&mut rect).cast(),
            size_of::<RECT>() as u32,
        )
        .is_ok()
        {
            return Some(to_raw_rect(rect));
        }
        if GetWindowRect(hwnd, &mut rect).is_ok() {
            return Some(to_raw_rect(rect));
        }
        None
    }
}

unsafe fn inspect_window(hwnd: HWND, target_monitor: HMONITOR) -> Option<RawWindow> {
    unsafe {
        if hwnd.0.is_null() || hwnd == GetDesktopWindow() || hwnd == GetShellWindow() {
            return None;
        }
        let mut pid = 0u32;
        GetWindowThreadProcessId(hwnd, Some(&mut pid));
        let mut buf = [0u16; 256];
        let len = GetClassNameW(hwnd, &mut buf) as usize;
        let class_name = String::from_utf16_lossy(&buf[..len.min(buf.len())]);
        let is_visible = IsWindowVisible(hwnd).as_bool();
        let is_iconic = IsIconic(hwnd).as_bool();
        let is_zoomed = IsZoomed(hwnd).as_bool();
        let mut cloaked: u32 = 0;
        let is_cloaked = DwmGetWindowAttribute(
            hwnd,
            DWMWA_CLOAKED,
            std::ptr::from_mut(&mut cloaked).cast(),
            size_of::<u32>() as u32,
        )
        .is_ok()
            && cloaked != 0;
        let is_transparent_overlay = is_transparent_overlay(hwnd);
        let on_target_monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONULL) == target_monitor;
        let rect = window_visual_rect(hwnd);
        Some(RawWindow {
            pid,
            class_name,
            is_visible,
            is_iconic,
            is_cloaked,
            is_transparent_overlay,
            is_zoomed,
            on_target_monitor,
            rect,
        })
    }
}

/// Captures desktop fullscreen state, monitor bounds, foreground window, and visible
/// Z-order candidates on `target_monitor`.
pub fn capture_desktop_snapshot(target_monitor: HMONITOR) -> DesktopSnapshot {
    unsafe {
        let quns_fullscreen = SHQueryUserNotificationState()
            .map(|s| matches!(s, QUNS_RUNNING_D3D_FULL_SCREEN | QUNS_PRESENTATION_MODE))
            .unwrap_or(false);

        let mut info = MONITORINFO {
            cbSize: size_of::<MONITORINFO>() as u32,
            ..Default::default()
        };
        let (monitor_rect, work_rect) = if GetMonitorInfoW(target_monitor, &mut info).as_bool() {
            (to_raw_rect(info.rcMonitor), to_raw_rect(info.rcWork))
        } else {
            (RawRect::default(), RawRect::default())
        };

        let fg = GetForegroundWindow();
        let foreground = inspect_window(fg, target_monitor);

        let mut z_order = Vec::new();
        let mut cursor = GetTopWindow(None).ok();
        let mut inspected = 0usize;
        while let Some(wnd) = cursor {
            if inspected >= 512 {
                break;
            }
            inspected += 1;
            if IsWindowVisible(wnd).as_bool()
                && !IsIconic(wnd).as_bool()
                && MonitorFromWindow(wnd, MONITOR_DEFAULTTONULL) == target_monitor
            {
                if let Some(w) = inspect_window(wnd, target_monitor) {
                    z_order.push(w);
                }
            }
            cursor = GetWindow(wnd, GW_HWNDNEXT).ok();
        }

        DesktopSnapshot {
            quns_fullscreen,
            monitor_rect,
            work_rect,
            foreground,
            z_order,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn power_status_and_win_event_watcher_install_cleanly() {
        let _power = sample_power_status();
        let watcher = WinEventWatcher::install();
        assert_eq!(watcher.installed_count(), 6);
        drop(watcher);
    }
}
