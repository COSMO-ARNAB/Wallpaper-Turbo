//! Own both HWNDs on the message-pump thread. Never modify Explorer's windows.
use std::sync::atomic::{AtomicU32, Ordering};
use std::time::Instant;
use windows::{
    Win32::{
        Foundation::*,
        Graphics::Gdi::*,
        System::LibraryLoader::GetModuleHandleW,
        UI::{HiDpi::*, WindowsAndMessaging::*},
    },
    core::{Error, PCWSTR, Result, w},
};

static REBUILD: AtomicU32 = AtomicU32::new(0);
pub fn rebuild_requested() -> bool {
    REBUILD.load(Ordering::Relaxed) != 0
}
static SUSPEND: AtomicU32 = AtomicU32::new(0);
pub fn suspend_requested() -> bool {
    SUSPEND.load(Ordering::Relaxed) != 0
}
static TASKBAR: AtomicU32 = AtomicU32::new(0);
const CLASS: PCWSTR = w!("WallpaperTurbo.Phase1A");

unsafe extern "system" fn proc(hwnd: HWND, msg: u32, wp: WPARAM, lp: LPARAM) -> LRESULT {
    unsafe {
        match msg {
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
            WM_POWERBROADCAST if wp.0 == PBT_APMSUSPEND as usize => {
                SUSPEND.store(1, Ordering::Relaxed);
                PostQuitMessage(0);
                LRESULT(1)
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
    _control: Window,
    parent: HWND,
    after: HWND,
    pub width: u32,
    pub height: u32,
    pub monitor: HMONITOR,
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
                "host={} hwnd={:?} desktop={width}x{height}",
                if raised { "raised" } else { "legacy" },
                render.0
            );
            Ok(Self {
                render,
                _control: control,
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
        unsafe {
            loop {
                let mut msg = MSG::default();
                while PeekMessageW(&mut msg, None, 0, 0, PM_REMOVE).as_bool() {
                    if msg.message == WM_QUIT {
                        return false;
                    }
                    if interruptible && msg.message == WM_APP + 1 {
                        return true;
                    }
                    DispatchMessageW(&msg);
                }
                if !IsWindow(Some(self.parent)).as_bool() || !IsWindow(Some(self.hwnd())).as_bool()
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
                let ms = (remaining.as_millis() - 20).min(if interruptible { 60000 } else { 100 })
                    as u32;
                MsgWaitForMultipleObjectsEx(None, ms, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
            }
        }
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
}
