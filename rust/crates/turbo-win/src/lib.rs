//! Own both HWNDs on the message-pump thread. Never modify Explorer's windows.
pub mod watchdog;

use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
use std::time::Instant;
use windows::{
    Win32::{
        Foundation::*,
        Graphics::Gdi::*,
        System::{
            LibraryLoader::GetModuleHandleW,
            RemoteDesktop::{
                NOTIFY_FOR_THIS_SESSION, WTSRegisterSessionNotification,
                WTSUnRegisterSessionNotification,
            },
        },
        UI::{HiDpi::*, WindowsAndMessaging::*},
    },
    core::{BOOL, Error, PCWSTR, Result, w},
};

const WM_WTSSESSION_CHANGE_MSG: u32 = 0x02B1;
const WTS_SESSION_LOCK_CODE: usize = 0x7;
const WTS_SESSION_UNLOCK_CODE: usize = 0x8;
pub const WM_WATCHDOG_WAKE: u32 = WM_APP + 2;

static REBUILD: AtomicU32 = AtomicU32::new(0);
pub fn rebuild_requested() -> bool {
    REBUILD.load(Ordering::Relaxed) != 0
}
static DAEMON_POWER_MODE: AtomicBool = AtomicBool::new(false);
pub fn enable_daemon_power_events() {
    DAEMON_POWER_MODE.store(true, Ordering::Relaxed);
}
static SUSPEND: AtomicU32 = AtomicU32::new(0);
pub fn suspend_requested() -> bool {
    SUSPEND.load(Ordering::Relaxed) != 0
}
static RESUMED: AtomicBool = AtomicBool::new(false);
static POWER_CHANGED: AtomicBool = AtomicBool::new(false);
static SESSION_CHANGED: AtomicBool = AtomicBool::new(false);
static LOCKED: AtomicBool = AtomicBool::new(false);
pub(crate) static VISIBILITY_DIRTY: AtomicBool = AtomicBool::new(false);
pub(crate) static LAST_EVENT_US: AtomicU64 = AtomicU64::new(0);
static TASKBAR: AtomicU32 = AtomicU32::new(0);
const CLASS: PCWSTR = w!("WallpaperTurbo.Phase1A");

#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub struct SystemEvents {
    pub visibility_dirty: bool,
    pub power_changed: bool,
    pub session_changed: bool,
    pub locked: bool,
    pub suspended: bool,
    pub resumed: bool,
    pub event_timestamp_us: u64,
}

pub fn has_pending_system_events() -> bool {
    VISIBILITY_DIRTY.load(Ordering::Relaxed)
        || POWER_CHANGED.load(Ordering::Relaxed)
        || SESSION_CHANGED.load(Ordering::Relaxed)
        || RESUMED.load(Ordering::Relaxed)
}

pub fn take_system_events() -> SystemEvents {
    SystemEvents {
        visibility_dirty: VISIBILITY_DIRTY.swap(false, Ordering::AcqRel),
        power_changed: POWER_CHANGED.swap(false, Ordering::AcqRel),
        session_changed: SESSION_CHANGED.swap(false, Ordering::AcqRel),
        locked: LOCKED.load(Ordering::Acquire),
        suspended: SUSPEND.load(Ordering::Acquire) != 0,
        resumed: RESUMED.swap(false, Ordering::AcqRel),
        event_timestamp_us: LAST_EVENT_US.load(Ordering::Acquire),
    }
}

pub fn request_rebuild() {
    REBUILD.store(1, Ordering::Relaxed);
}

unsafe extern "system" fn proc(hwnd: HWND, msg: u32, wp: WPARAM, lp: LPARAM) -> LRESULT {
    unsafe {
        match msg {
            WM_WINDOWPOSCHANGING
                if lp.0 != 0 && GetWindowLongW(hwnd, GWL_STYLE) as u32 & WS_CHILD.0 != 0 =>
            {
                let pos = &mut *(lp.0 as *mut WINDOWPOS);
                pos.flags |= SWP_NOACTIVATE;
                if let Ok(parent) = GetParent(hwnd) {
                    if let Ok(icons) =
                        FindWindowExW(Some(parent), None, w!("SHELLDLL_DefView"), None)
                    {
                        pos.hwndInsertAfter = icons;
                        pos.flags &= !SWP_NOZORDER;
                    }
                }
                DefWindowProcW(hwnd, msg, wp, lp)
            }
            WM_MOUSEACTIVATE => LRESULT(MA_NOACTIVATE as isize),
            WM_NCHITTEST => LRESULT(HTTRANSPARENT as isize),
            WM_DISPLAYCHANGE => {
                REBUILD.store(1, Ordering::Relaxed);
                PostQuitMessage(0);
                LRESULT(0)
            }
            WM_CLOSE => {
                PostQuitMessage(0);
                LRESULT(0)
            }
            WM_POWERBROADCAST if wp.0 == PBT_APMPOWERSTATUSCHANGE as usize => {
                POWER_CHANGED.store(true, Ordering::Release);
                LRESULT(1)
            }
            WM_POWERBROADCAST if wp.0 == PBT_APMSUSPEND as usize => {
                SUSPEND.store(1, Ordering::Release);
                POWER_CHANGED.store(true, Ordering::Release);
                if !DAEMON_POWER_MODE.load(Ordering::Relaxed) {
                    PostQuitMessage(0);
                }
                LRESULT(1)
            }
            WM_POWERBROADCAST
                if wp.0 == PBT_APMRESUMEAUTOMATIC as usize
                    || wp.0 == PBT_APMRESUMESUSPEND as usize =>
            {
                SUSPEND.store(0, Ordering::Release);
                RESUMED.store(true, Ordering::Release);
                POWER_CHANGED.store(true, Ordering::Release);
                LRESULT(1)
            }
            WM_WTSSESSION_CHANGE_MSG if wp.0 == WTS_SESSION_LOCK_CODE => {
                LOCKED.store(true, Ordering::Release);
                SESSION_CHANGED.store(true, Ordering::Release);
                LRESULT(0)
            }
            WM_WTSSESSION_CHANGE_MSG if wp.0 == WTS_SESSION_UNLOCK_CODE => {
                LOCKED.store(false, Ordering::Release);
                SESSION_CHANGED.store(true, Ordering::Release);
                VISIBILITY_DIRTY.store(true, Ordering::Release);
                LRESULT(0)
            }
            m if m != 0 && m == TASKBAR.load(Ordering::Relaxed) => {
                REBUILD.store(1, Ordering::Relaxed);
                PostQuitMessage(0);
                LRESULT(0)
            }
            _ => DefWindowProcW(hwnd, msg, wp, lp),
        }
    }
}

unsafe fn find_desktop(prog: HWND, root: Option<HWND>) -> Option<(HWND, HWND, bool)> {
    unsafe {
        if let (Ok(icons), Ok(_)) = (
            FindWindowExW(Some(prog), None, w!("SHELLDLL_DefView"), None),
            FindWindowExW(Some(prog), None, w!("WorkerW"), None),
        ) {
            return Some((prog, icons, true));
        }
        let mut after = None;
        while let Ok(top) = FindWindowExW(root, after, None, None) {
            if FindWindowExW(Some(top), None, w!("SHELLDLL_DefView"), None).is_ok() {
                if let Ok(worker) = FindWindowExW(root, Some(top), w!("WorkerW"), None) {
                    return Some((worker, HWND_TOP, false));
                }
            }
            after = Some(top);
        }
        None
    }
}
unsafe fn desktop() -> Result<(HWND, HWND, bool)> {
    unsafe {
        let prog = FindWindowW(w!("Progman"), None)?;
        let find = || find_desktop(prog, None);
        if let Some(found) = find() {
            return Ok(found);
        }
        for (a, b) in [(13, 1), (0, 0)] {
            let _ = SendMessageTimeoutW(
                prog,
                0x052c,
                WPARAM(a),
                LPARAM(b),
                SMTO_ABORTIFHUNG,
                1000,
                None,
            );
            if let Some(found) = find() {
                return Ok(found);
            }
        }
        Err(Error::new(E_FAIL, "No supported Explorer desktop host"))
    }
}

struct Window(HWND);
impl Drop for Window {
    fn drop(&mut self) {
        unsafe {
            if IsWindow(Some(self.0)).as_bool() {
                let _ = DestroyWindow(self.0);
            }
            eprintln!(
                "window={:?} destroyed={}",
                self.0,
                !IsWindow(Some(self.0)).as_bool()
            );
        }
    }
}
pub struct Host {
    render: Window,
    control: Window,
    wts_registered: bool,
    parent: HWND,
    after: HWND,
    pub width: u32,
    pub height: u32,
    pub monitor: HMONITOR,
}
impl Drop for Host {
    fn drop(&mut self) {
        if self.wts_registered {
            unsafe {
                let _ = WTSUnRegisterSessionNotification(self.control.0);
            }
        }
    }
}
impl Host {
    pub fn new() -> Result<Self> {
        unsafe {
            if !AreDpiAwarenessContextsEqual(
                GetThreadDpiAwarenessContext(),
                DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2,
            )
            .as_bool()
            {
                return Err(Error::new(E_FAIL, "Expected PerMonitorV2 manifest"));
            }
            let instance = HINSTANCE(GetModuleHandleW(None)?.0);
            let class = WNDCLASSW {
                lpfnWndProc: Some(proc),
                hInstance: instance,
                lpszClassName: CLASS,
                ..Default::default()
            };
            REBUILD.store(0, Ordering::Relaxed);
            SUSPEND.store(0, Ordering::Relaxed);
            RESUMED.store(false, Ordering::Relaxed);
            POWER_CHANGED.store(false, Ordering::Relaxed);
            SESSION_CHANGED.store(false, Ordering::Relaxed);
            VISIBILITY_DIRTY.store(false, Ordering::Relaxed);
            LOCKED.store(watchdog::is_session_locked(), Ordering::Relaxed);
            if RegisterClassW(&class) == 0 && GetLastError() != ERROR_CLASS_ALREADY_EXISTS {
                return Err(Error::from_thread());
            }
            let notification = RegisterWindowMessageW(w!("TaskbarCreated"));
            if notification == 0 {
                return Err(Error::from_thread());
            }
            TASKBAR.store(notification, Ordering::Relaxed);
            let control = Window(CreateWindowExW(
                WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                CLASS,
                w!("Turbo control"),
                WS_POPUP,
                0,
                0,
                0,
                0,
                None,
                None,
                Some(instance),
                None,
            )?);
            let wts_registered =
                WTSRegisterSessionNotification(control.0, NOTIFY_FOR_THIS_SESSION).is_ok();
            let monitor = MonitorFromPoint(POINT::default(), MONITOR_DEFAULTTOPRIMARY);
            let mut info = MONITORINFO {
                cbSize: size_of::<MONITORINFO>() as u32,
                ..Default::default()
            };
            GetMonitorInfoW(monitor, &mut info).ok()?;
            let r = info.rcMonitor;
            let (width, height) = (r.right - r.left, r.bottom - r.top);
            let (parent, after, raised) = desktop()?;
            let mut origin = [POINT {
                x: r.left,
                y: r.top,
            }];
            MapWindowPoints(None, Some(parent), &mut origin);
            // Parent at creation, while hidden, so no transient top-level or foreground window exists.
            eprintln!("parent={parent:?} after={after:?}");
            let render = Window(CreateWindowExW(
                WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_LAYERED,
                CLASS,
                w!("Turbo video"),
                WS_CHILD,
                origin[0].x,
                origin[0].y,
                width,
                height,
                Some(parent),
                None,
                Some(instance),
                None,
            )?);
            eprintln!("child={:?}", render.0);
            SetLayeredWindowAttributes(render.0, COLORREF(0), 255, LWA_ALPHA)?;
            SetWindowPos(
                render.0,
                Some(after),
                0,
                0,
                0,
                0,
                SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE,
            )?;
            eprintln!(
                "host={} hwnd={:?} desktop={width}x{height} wts={wts_registered}",
                if raised { "raised" } else { "legacy" },
                render.0
            );
            Ok(Self {
                render,
                control,
                wts_registered,
                parent,
                after,
                monitor,
                width: width as u32,
                height: height as u32,
            })
        }
    }
    pub fn hwnd(&self) -> HWND {
        self.render.0
    }
    pub fn is_parent_valid(&self) -> bool {
        unsafe {
            IsWindow(Some(self.parent)).as_bool()
                && IsWindow(Some(self.hwnd())).as_bool()
                && GetParent(self.hwnd()).ok() == Some(self.parent)
        }
    }
    pub fn reveal(&self) -> Result<()> {
        unsafe {
            let foreground = GetForegroundWindow();
            SetWindowPos(
                self.hwnd(),
                Some(self.after),
                0,
                0,
                0,
                0,
                SWP_SHOWWINDOW | SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE,
            )?;
            if !IsWindowVisible(self.hwnd()).as_bool()
                || GetParent(self.hwnd())? != self.parent
                || (self.after != HWND_TOP && GetWindow(self.hwnd(), GW_HWNDPREV)? != self.after)
                || GetForegroundWindow() == self.hwnd()
            {
                return Err(Error::new(
                    E_FAIL,
                    "Desktop visibility or focus check failed",
                ));
            }
            eprintln!(
                "visible=true foreground_unchanged={} hit_test={}",
                GetForegroundWindow() == foreground,
                SendMessageW(self.hwnd(), WM_NCHITTEST, None, None).0
            );
            Ok(())
        }
    }
    pub fn wait_until(&self, deadline: Instant) -> bool {
        self.pump(deadline, false)
    }
    pub fn wait_for_command(&self, deadline: Instant) -> bool {
        self.pump(deadline, true)
    }
    fn pump(&self, deadline: Instant, interruptible: bool) -> bool {
        pump_handles(self.parent, &[self.hwnd()], deadline, interruptible)
    }
}

fn pump_handles(parent: HWND, children: &[HWND], deadline: Instant, interruptible: bool) -> bool {
    unsafe {
        loop {
            let mut msg = MSG::default();
            while PeekMessageW(&mut msg, None, 0, 0, PM_REMOVE).as_bool() {
                if msg.message == WM_QUIT {
                    return false;
                }
                if interruptible && (msg.message == WM_APP + 1 || msg.message == WM_WATCHDOG_WAKE) {
                    return true;
                }
                DispatchMessageW(&msg);
                if interruptible && has_pending_system_events() {
                    return true;
                }
            }
            if !IsWindow(Some(parent)).as_bool()
                || children.iter().any(|&h| !IsWindow(Some(h)).as_bool())
            {
                REBUILD.store(1, Ordering::Relaxed);
                return false;
            }
            let remaining = deadline.saturating_duration_since(Instant::now());
            if remaining.is_zero() {
                return true;
            }
            // Use Rust's high-resolution sleep for the last part of a frame.
            // Never block the message pump for the length of a long PTS gap.
            if remaining.as_millis() < 40 {
                std::thread::sleep(remaining);
                continue;
            }
            let ms =
                (remaining.as_millis() - 20).min(if interruptible { 60000 } else { 100 }) as u32;
            MsgWaitForMultipleObjectsEx(None, ms, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
        }
    }
}

#[derive(Debug, Clone)]
pub struct MonitorTarget {
    pub monitor: HMONITOR,
    pub device_name: String,
    pub rect: watchdog::RawRect,
    pub work_rect: watchdog::RawRect,
    pub width: u32,
    pub height: u32,
    pub is_primary: bool,
    pub refresh_hz: f64,
    pub orientation: u32,
    pub dpi: u32,
}

unsafe extern "system" fn enum_monitor_cb(
    monitor: HMONITOR,
    _hdc: HDC,
    _rect: *mut RECT,
    data: LPARAM,
) -> BOOL {
    unsafe {
        let out = &mut *(data.0 as *mut Vec<MonitorTarget>);
        let mut info = MONITORINFOEXW::default();
        info.monitorInfo.cbSize = size_of::<MONITORINFOEXW>() as u32;
        if !GetMonitorInfoW(monitor, (&mut info.monitorInfo) as *mut MONITORINFO).as_bool() {
            return true.into();
        }
        let nul = info
            .szDevice
            .iter()
            .position(|&c| c == 0)
            .unwrap_or(info.szDevice.len());
        let device_name = String::from_utf16_lossy(&info.szDevice[..nul]);
        let r = info.monitorInfo.rcMonitor;
        let w = info.monitorInfo.rcWork;
        let mut dm = DEVMODEW {
            dmSize: size_of::<DEVMODEW>() as u16,
            ..Default::default()
        };
        let (refresh_hz, orientation) = if EnumDisplaySettingsExW(
            PCWSTR(info.szDevice.as_ptr()),
            ENUM_CURRENT_SETTINGS,
            &mut dm,
            ENUM_DISPLAY_SETTINGS_FLAGS(0),
        )
        .as_bool()
        {
            let hz = if dm.dmDisplayFrequency > 1 {
                dm.dmDisplayFrequency as f64
            } else {
                60.0
            };
            let orient = dm.Anonymous1.Anonymous2.dmDisplayOrientation.0;
            (hz, orient)
        } else {
            (60.0, 0)
        };
        let mut dpi_x = 96u32;
        let mut dpi_y = 96u32;
        let _ = GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, &mut dpi_x, &mut dpi_y);
        out.push(MonitorTarget {
            monitor,
            device_name,
            rect: watchdog::RawRect {
                left: r.left,
                top: r.top,
                right: r.right,
                bottom: r.bottom,
            },
            work_rect: watchdog::RawRect {
                left: w.left,
                top: w.top,
                right: w.right,
                bottom: w.bottom,
            },
            width: (r.right - r.left).max(0) as u32,
            height: (r.bottom - r.top).max(0) as u32,
            is_primary: (info.monitorInfo.dwFlags & MONITORINFOF_PRIMARY) != 0,
            refresh_hz,
            orientation,
            dpi: dpi_x.max(96),
        });
        true.into()
    }
}

/// Enumerates all attached display monitors with physical bounds (including negative origins),
/// refresh rate, orientation, and PerMonitorV2 effective DPI. Primary monitor is sorted first.
pub fn enumerate_monitors() -> Result<Vec<MonitorTarget>> {
    let mut monitors: Vec<MonitorTarget> = Vec::new();
    unsafe {
        let ok = EnumDisplayMonitors(
            None,
            None,
            Some(enum_monitor_cb),
            LPARAM(std::ptr::from_mut(&mut monitors) as isize),
        );
        if !ok.as_bool() || monitors.is_empty() {
            return Err(Error::new(E_FAIL, "No display monitors enumerated"));
        }
    }
    monitors.sort_by_key(|m| !m.is_primary);
    Ok(monitors)
}

pub struct MonitorHost {
    render: Window,
    pub target: MonitorTarget,
}

impl MonitorHost {
    pub fn hwnd(&self) -> HWND {
        self.render.0
    }
}

/// Hosts one borderless desktop-parented render HWND per connected monitor alongside a single
/// hidden top-level control HWND for broadcast, power, display, and WTS session events.
pub struct MultiHost {
    pub outputs: Vec<MonitorHost>,
    control: Window,
    wts_registered: bool,
    parent: HWND,
    after: HWND,
}

impl Drop for MultiHost {
    fn drop(&mut self) {
        if self.wts_registered {
            unsafe {
                let _ = WTSUnRegisterSessionNotification(self.control.0);
            }
        }
    }
}

impl MultiHost {
    pub fn new() -> Result<Self> {
        unsafe {
            if !AreDpiAwarenessContextsEqual(
                GetThreadDpiAwarenessContext(),
                DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2,
            )
            .as_bool()
            {
                return Err(Error::new(E_FAIL, "Expected PerMonitorV2 manifest"));
            }
            let instance = HINSTANCE(GetModuleHandleW(None)?.0);
            let class = WNDCLASSW {
                lpfnWndProc: Some(proc),
                hInstance: instance,
                lpszClassName: CLASS,
                ..Default::default()
            };
            REBUILD.store(0, Ordering::Relaxed);
            SUSPEND.store(0, Ordering::Relaxed);
            RESUMED.store(false, Ordering::Relaxed);
            POWER_CHANGED.store(false, Ordering::Relaxed);
            SESSION_CHANGED.store(false, Ordering::Relaxed);
            VISIBILITY_DIRTY.store(false, Ordering::Relaxed);
            LOCKED.store(watchdog::is_session_locked(), Ordering::Relaxed);
            if RegisterClassW(&class) == 0 && GetLastError() != ERROR_CLASS_ALREADY_EXISTS {
                return Err(Error::from_thread());
            }
            let notification = RegisterWindowMessageW(w!("TaskbarCreated"));
            if notification == 0 {
                return Err(Error::from_thread());
            }
            TASKBAR.store(notification, Ordering::Relaxed);
            let control = Window(CreateWindowExW(
                WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                CLASS,
                w!("Turbo control"),
                WS_POPUP,
                0,
                0,
                0,
                0,
                None,
                None,
                Some(instance),
                None,
            )?);
            let wts_registered =
                WTSRegisterSessionNotification(control.0, NOTIFY_FOR_THIS_SESSION).is_ok();
            let monitors = enumerate_monitors()?;
            let preview = cfg!(feature = "preview-host")
                && std::env::var("WT_PHASE5_PREVIEW").as_deref() == Ok("1");
            let (parent, after, raised) = if preview {
                // Keep the live source outside the desktop and never activate it.
                SetWindowPos(
                    control.0,
                    Some(HWND_BOTTOM),
                    -30000,
                    -30000,
                    640,
                    360,
                    SWP_NOACTIVATE | SWP_SHOWWINDOW,
                )?;
                (control.0, HWND_TOP, false)
            } else {
                desktop()?
            };
            let mut outputs = Vec::with_capacity(monitors.len());
            for mut target in monitors {
                if preview {
                    if !outputs.is_empty() {
                        break;
                    }
                    target.width = 640;
                    target.height = 360;
                    target.rect = watchdog::RawRect {
                        left: 0,
                        top: 0,
                        right: 640,
                        bottom: 360,
                    };
                }
                if target.width == 0 || target.height == 0 {
                    continue;
                }
                let mut origin = [POINT {
                    x: target.rect.left,
                    y: target.rect.top,
                }];
                if !preview {
                    MapWindowPoints(None, Some(parent), &mut origin);
                }
                let render = Window(CreateWindowExW(
                    WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_LAYERED,
                    CLASS,
                    w!("Turbo video"),
                    WS_CHILD,
                    origin[0].x,
                    origin[0].y,
                    target.width as i32,
                    target.height as i32,
                    Some(parent),
                    None,
                    Some(instance),
                    None,
                )?);
                SetLayeredWindowAttributes(render.0, COLORREF(0), 255, LWA_ALPHA)?;
                SetWindowPos(
                    render.0,
                    Some(after),
                    0,
                    0,
                    0,
                    0,
                    SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE,
                )?;
                eprintln!(
                    "host={} monitor={} hwnd={:?} rect={}x{}@{},{} hz={} dpi={} wts={wts_registered}",
                    if raised { "raised" } else { "legacy" },
                    target.device_name,
                    render.0,
                    target.width,
                    target.height,
                    target.rect.left,
                    target.rect.top,
                    target.refresh_hz,
                    target.dpi
                );
                outputs.push(MonitorHost { render, target });
            }
            if outputs.is_empty() {
                return Err(Error::new(E_FAIL, "No active monitor outputs created"));
            }
            Ok(Self {
                outputs,
                control,
                wts_registered,
                parent,
                after,
            })
        }
    }

    pub fn control_handle(&self) -> isize {
        self.control.0.0 as isize
    }
    pub fn primary_monitor(&self) -> HMONITOR {
        self.outputs[0].target.monitor
    }

    pub fn reveal_all(&self) -> Result<()> {
        unsafe {
            let foreground = GetForegroundWindow();
            for output in &self.outputs {
                let hwnd = output.hwnd();
                SetWindowPos(
                    hwnd,
                    Some(self.after),
                    0,
                    0,
                    0,
                    0,
                    SWP_SHOWWINDOW | SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE,
                )?;
                if !IsWindowVisible(hwnd).as_bool()
                    || GetParent(hwnd)? != self.parent
                    || GetForegroundWindow() == hwnd
                {
                    return Err(Error::new(
                        E_FAIL,
                        "Desktop visibility or focus check failed",
                    ));
                }
            }
            eprintln!(
                "visible=true outputs={} foreground_unchanged={}",
                self.outputs.len(),
                GetForegroundWindow() == foreground
            );
            Ok(())
        }
    }

    pub fn is_parent_valid(&self) -> bool {
        unsafe {
            IsWindow(Some(self.parent)).as_bool()
                && self.outputs.iter().all(|o| {
                    IsWindow(Some(o.hwnd())).as_bool()
                        && GetParent(o.hwnd()).ok() == Some(self.parent)
                })
        }
    }

    pub fn wait_for_command(&self, deadline: Instant) -> bool {
        let hwnds: Vec<HWND> = self.outputs.iter().map(|o| o.hwnd()).collect();
        pump_handles(self.parent, &hwnds, deadline, true)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn legacy_worker_is_below_icons_and_released() -> Result<()> {
        unsafe {
            let instance = HINSTANCE(GetModuleHandleW(None)?.0);
            for name in [w!("WorkerW"), w!("SHELLDLL_DefView")] {
                let class = WNDCLASSW {
                    lpfnWndProc: Some(proc),
                    hInstance: instance,
                    lpszClassName: name,
                    ..Default::default()
                };
                assert_ne!(RegisterClassW(&class), 0);
            }
            let make = |class, parent: Option<HWND>| {
                CreateWindowExW(
                    WS_EX_NOACTIVATE,
                    class,
                    None,
                    if parent.is_some() { WS_CHILD } else { WS_POPUP },
                    0,
                    0,
                    32,
                    32,
                    parent,
                    None,
                    Some(instance),
                    None,
                )
                .map(Window)
            };
            // Isolate the shell fixture under a hidden container.
            let root = make(w!("STATIC"), None)?;
            let prog = make(w!("STATIC"), Some(root.0))?;
            let front = make(w!("WorkerW"), Some(root.0))?;
            let _icons = make(w!("SHELLDLL_DefView"), Some(front.0))?;
            assert!(find_desktop(prog.0, Some(root.0)).is_none());
            let back = make(w!("WorkerW"), Some(root.0))?;
            SetWindowPos(
                back.0,
                Some(front.0),
                0,
                0,
                0,
                0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE,
            )?;
            let (parent, order, raised) = find_desktop(prog.0, Some(root.0)).unwrap();
            assert_eq!((parent, order, raised), (back.0, HWND_TOP, false));
            let child = make(w!("STATIC"), Some(parent))?;
            let hwnd = child.0;
            assert_eq!(GetParent(hwnd)?, back.0);
            drop(child);
            assert!(!IsWindow(Some(hwnd)).as_bool());
            assert!(IsWindow(Some(front.0)).as_bool());
            Ok(())
        }
    }

    #[test]
    fn enumerates_primary_monitor_with_valid_metrics() -> Result<()> {
        let monitors = enumerate_monitors()?;
        assert!(!monitors.is_empty());
        assert!(monitors[0].is_primary);
        assert!(monitors[0].width > 0 && monitors[0].height > 0);
        assert!(monitors[0].refresh_hz >= 1.0);
        assert!(monitors[0].dpi >= 96);
        assert!(!monitors[0].device_name.is_empty());
        Ok(())
    }
}
