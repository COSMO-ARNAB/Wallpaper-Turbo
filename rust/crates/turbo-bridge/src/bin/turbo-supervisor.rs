#![windows_subsystem = "windows"]
use serde_json::json;
use std::{
    env, fs, io,
    os::windows::{io::AsRawHandle, process::CommandExt},
    process::{self, Command},
    time::{Duration, Instant},
};
use turbo_bridge::*;
use windows_sys::Win32::{
    Foundation::*,
    System::{Power::*, Threading::*},
    UI::WindowsAndMessaging::*,
};

fn is_on_battery() -> bool {
    let mut status = SYSTEM_POWER_STATUS {
        ACLineStatus: 1,
        BatteryFlag: 0,
        BatteryLifePercent: 255,
        SystemStatusFlag: 0,
        BatteryLifeTime: 0,
        BatteryFullLifeTime: 0,
    };
    unsafe { GetSystemPowerStatus(&mut status) != 0 && status.ACLineStatus == 0 }
}

// Only legacy fallback needs a second power listener. The Rust engine owns its policy.
struct PowerWindow {
    hwnd: HWND,
    battery: Handle,
    changed: Handle,
}
impl Drop for PowerWindow {
    fn drop(&mut self) {
        unsafe {
            DestroyWindow(self.hwnd);
        }
    }
}
unsafe extern "system" fn power_proc(hwnd: HWND, msg: u32, wp: WPARAM, lp: LPARAM) -> LRESULT {
    unsafe {
        if msg == WM_POWERBROADCAST {
            PostMessageW(hwnd, WM_APP + 2, 0, 0);
            return 1;
        }
        DefWindowProcW(hwnd, msg, wp, lp)
    }
}
impl PowerWindow {
    fn start(key: &str, cmd: &mut Command) -> Result<Self> {
        let battery = Handle::unique(key, false)?;
        let changed = Handle::auto_event(&format!("{key}_changed"))?;
        cmd.env("WT_BRIDGE_POWER_EVENT", name(key));
        let class_name = wide("WallpaperTurbo.Supervisor.Power");
        unsafe {
            let instance =
                windows_sys::Win32::System::LibraryLoader::GetModuleHandleW(std::ptr::null());
            let class = WNDCLASSW {
                lpfnWndProc: Some(power_proc),
                hInstance: instance,
                lpszClassName: class_name.as_ptr(),
                ..Default::default()
            };
            if RegisterClassW(&class) == 0 && GetLastError() != ERROR_CLASS_ALREADY_EXISTS {
                return Err(io::Error::last_os_error().into());
            }
            let hwnd = CreateWindowExW(
                WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                class_name.as_ptr(),
                std::ptr::null(),
                WS_POPUP,
                0,
                0,
                0,
                0,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                instance,
                std::ptr::null(),
            );
            if hwnd.is_null() {
                return Err(io::Error::last_os_error().into());
            }
            let window = Self {
                hwnd,
                battery,
                changed,
            };
            window.refresh();
            Ok(window)
        }
    }
    fn refresh(&self) {
        unsafe {
            if is_on_battery() {
                SetEvent(self.battery.0);
            } else {
                ResetEvent(self.battery.0);
            }
            SetEvent(self.changed.0);
        }
    }
    fn wait(&self, handles: &[HANDLE], ms: u32) -> u32 {
        let start = Instant::now();
        unsafe {
            loop {
                let left = if ms == INFINITE {
                    INFINITE
                } else {
                    ms.saturating_sub(start.elapsed().as_millis() as u32)
                };
                let result = MsgWaitForMultipleObjectsEx(
                    handles.len() as u32,
                    handles.as_ptr(),
                    left,
                    QS_ALLINPUT,
                    MWMO_INPUTAVAILABLE,
                );
                if result != WAIT_OBJECT_0 + handles.len() as u32 {
                    return result;
                }
                let mut msg = MSG::default();
                while PeekMessageW(&mut msg, std::ptr::null_mut(), 0, 0, PM_REMOVE) != 0 {
                    if msg.hwnd == self.hwnd && msg.message == WM_APP + 2 {
                        self.refresh();
                    } else {
                        DispatchMessageW(&msg);
                    }
                }
                if ms != INFINITE && start.elapsed() >= Duration::from_millis(ms.into()) {
                    return WAIT_TIMEOUT;
                }
            }
        }
    }
}

fn main() {
    if flag("--stop") {
        if Handle::signal(&name(STOP)).is_err() {
            process::exit(1);
        }
        return;
    }
    // A duplicate launch must not overwrite a healthy owner's fault record.
    let Ok(_owner) = Handle::unique(SUPERVISOR, true) else {
        process::exit(2)
    };
    if let Err(e) = run() {
        let _ = save(
            &root().join("bridge-fault.json"),
            &json!({"reason":e.to_string(),"utc":now(),"version":env!("CARGO_PKG_VERSION")}),
        );
        process::exit(1);
    }
}
fn run() -> Result<()> {
    let stop = Handle::unique(STOP, false)?;
    fs::create_dir_all(root())?;
    let pipe = pipe()?;
    let mut index = value("--wallpaper")
        .and_then(|s| s.parse().ok())
        .or_else(positional_index)
        .unwrap_or(1);
    let mut id = value("--wallpaper-id");
    let mut mute = value("--mute-audio").unwrap_or("true".into());
    let mut volume = value("--volume");
    let mut audio_auto_mute = value("--audio-auto-mute");
    let mut layout = value("--layout");
    let mut arrangement = value("--arrangement");
    let mut mode = if flag("--pause-on-focus") {
        "Focused".into()
    } else {
        value("--pause-mode").unwrap_or("Maximized".into())
    };
    let mut ui = value("--ui-pid").unwrap_or_default();
    let mut battery_saver =
        value("--battery-saver").is_some_and(|v| v.eq_ignore_ascii_case("true") || v == "1");
    let mut paused = false;
    let mut legacy = false;
    let mut last_failure = None;
    let mut attempt = 0u64;
    let mut reason = "initial".to_owned();
    loop {
        if stop.stopped() {
            return Ok(());
        }
        drop(Handle::unique(ENGINE, true)?);
        let (n, entry) = item(index, id.as_deref())?;
        index = n;
        id = Some(entry.id);
        attempt += 1;
        let event = format!("{pipe}_ready_{attempt}");
        let ready = Handle::unique(&event, false)?;
        let exe = if legacy {
            "WallpaperTurbo.AppRunner.exe"
        } else {
            "turbo-daemon.exe"
        };
        let mut cmd = Command::new(dir().join(exe));
        cmd.current_dir(dir())
            .creation_flags(0x08000000)
            .args([
                "--silent",
                "--wallpaper",
                &index.to_string(),
                "--pipe-name",
                &pipe,
                "--pause-mode",
                &mode,
                "--mute-audio",
                &mute,
            ])
            .env("WT_BRIDGE_READY", name(&event))
            .env("WT_BRIDGE_PID", process::id().to_string())
            .env("WT_BRIDGE_PAUSED", if paused { "1" } else { "0" });
        if !ui.is_empty() {
            cmd.args(["--ui-pid", &ui]);
        }
        if legacy {
            cmd.arg("--no-detach-on-stdin-close");
        } else {
            cmd.args([
                "--battery-saver",
                if battery_saver { "true" } else { "false" },
            ]);
            cmd.env(
                "WT_BRIDGE_BATTERY_SAVER",
                if battery_saver { "1" } else { "0" },
            );
            if let Some(key) = &id {
                cmd.arg("--wallpaper-id").arg(key);
            }
        }
        if let Some(v) = &layout {
            cmd.env("WT_BRIDGE_LAYOUT", v);
        }
        if !legacy {
            if let Some(gpu) = value("--gpu") {
                cmd.arg("--gpu").arg(gpu);
            }
            if let Some(arr) = &arrangement {
                cmd.env("WT_BRIDGE_ARRANGEMENT", arr);
            }
            if let Some(vol) = &volume {
                cmd.env("WT_BRIDGE_VOLUME", vol);
            }
            if let Some(am) = &audio_auto_mute {
                cmd.env("WT_BRIDGE_AUDIO_AUTO_MUTE", am);
            }
        }
        if flag("--software-decode") {
            cmd.arg("--software-decode");
        }
        if stop.stopped() {
            return Ok(());
        }
        let power = if legacy && battery_saver {
            Some(PowerWindow::start(&format!("{event}_dc"), &mut cmd)?)
        } else {
            None
        };
        let start = Instant::now();
        let mut child = match cmd.spawn() {
            Ok(c) => c,
            Err(e) if !legacy => {
                legacy = true;
                reason = e.to_string();
                continue;
            }
            Err(e) => return Err(e.into()),
        };
        let pid = child.id();
        let handles = [stop.0, child.as_raw_handle(), ready.0];
        let wait = |n: usize, ms| match &power {
            Some(window) => window.wait(&handles[..n], ms),
            None => unsafe { WaitForMultipleObjects(n as u32, handles.as_ptr(), 0, ms) },
        };
        let mut result = wait(
            3,
            10_000u32.saturating_sub(start.elapsed().as_millis() as u32),
        );
        let matches = |v: &serde_json::Value| v["ProcessId"] == pid && v["IpcPipeName"] == pipe;
        let mut confirmed = false;
        if result == WAIT_OBJECT_0 + 2 {
            confirmed = json(&state_path()).is_ok_and(|v| {
                matches(&v) && v["ActiveWallpaperIndex"] == index && v["IsReady"] == true
            });
            if confirmed {
                let _ = save(
                    &root().join("bridge-status.json"),
                    &json!({"supervisor":process::id(),"engine":exe,"pid":pid,"pipe":pipe,"reason":reason,"utc":now(),"version":env!("CARGO_PKG_VERSION")}),
                );
                let _ = fs::remove_file(root().join("bridge-fault.json"));
                result = wait(2, INFINITE);
            }
        }
        let intentional = result == WAIT_OBJECT_0 || stop.stopped();
        let timeout = result == WAIT_TIMEOUT || result == WAIT_OBJECT_0 + 2;
        if result != WAIT_OBJECT_0 + 1 {
            if child.try_wait()?.is_none() {
                let _ = child.kill();
            }
            if unsafe { WaitForSingleObject(handles[1], 2000) } != WAIT_OBJECT_0 {
                return Err("engine exit unconfirmed".into());
            }
        }
        let status = child.wait()?;
        drop(Handle::unique(ENGINE, true)?);
        if intentional || stop.stopped() {
            if json(&state_path()).is_ok_and(|v| matches(&v)) {
                let _ = fs::remove_file(state_path());
            }
            return Ok(());
        }
        if result == WAIT_FAILED {
            return Err(io::Error::last_os_error().into());
        }
        if legacy {
            return Err(
                format!("legacy failed ({status}, readiness={confirmed}), after {reason}").into(),
            );
        }
        if let Ok(v) = json(&state_path()) {
            if matches(&v) && v["IsReady"] == true {
                id = v["RollbackId"]
                    .as_str()
                    .or_else(|| v["WallpaperId"].as_str())
                    .map(str::to_owned)
                    .or(id);
                layout = v["Layout"].as_i64().map(|x| x.to_string()).or(layout);
                if let Some(a) = v["Arrangement"].as_str() {
                    arrangement = Some(a.to_owned());
                }
                if let Some(b) = v["Mute"].as_bool() {
                    mute = b.to_string();
                }
                if let Some(vol) = v["Volume"].as_u64() {
                    volume = Some(vol.to_string());
                }
                if let Some(am) = v["AutoMuteConcurrent"].as_bool() {
                    audio_auto_mute = Some(am.to_string());
                }
                if let Some(p) = v["UiPid"].as_i64() {
                    ui = p.to_string();
                }
                if let Some(p) = v["PauseMode"].as_i64() {
                    mode = p.to_string();
                }
                if let Some(b) = v["BatterySaverEnabled"].as_bool() {
                    battery_saver = b;
                }
                paused = v["HostPaused"].as_bool().unwrap_or(v["IsPlaying"] == false);
            }
        }
        let failed = Instant::now();
        legacy = timeout
            || status.code() == Some(42)
            || last_failure.is_some_and(|t| failed.duration_since(t) <= Duration::from_secs(60));
        last_failure = Some(failed);
        reason = if timeout {
            "readiness deadline".to_owned()
        } else {
            format!("Rust exit {status}")
        };
    }
}
