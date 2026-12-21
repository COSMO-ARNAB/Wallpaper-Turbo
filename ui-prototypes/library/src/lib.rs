use std::path::PathBuf;

pub fn cards() -> impl Iterator<Item = (String, PathBuf)> {
    let root = env::current_exe()
        .expect("Prototype location")
        .parent()
        .unwrap()
        .join("../../../.codex-build/phase5");
    (1..=52).map(move |i| {
        (
            format!("Wallpaper {i:02}"),
            root.join(format!("{i:02}.jpg")),
        )
    })
}

use std::{
    env,
    io::{BufRead, BufReader, Write},
    os::windows::io::AsRawHandle,
};
use windows_sys::Win32::{
    Foundation::RECT,
    Graphics::Dwm::*,
    System::Pipes::GetNamedPipeServerProcessId,
    UI::{Controls::MARGINS, HiDpi::GetDpiForWindow, WindowsAndMessaging::*},
};

pub fn material() -> String {
    env::var("WT_PHASE5_MATERIAL").unwrap_or_else(|_| "solid".into())
}

fn validate_pipe(name: &str) -> Result<(), String> {
    let token = name.strip_prefix("Phase5_").ok_or("Invalid sandbox")?;
    if token.len() != 32 || !token.bytes().all(|c| c.is_ascii_hexdigit()) {
        return Err("Invalid token".into());
    }
    Ok(())
}
fn command(pid: u32, line: &str) -> Result<(), String> {
    let name = env::var("WT_PHASE5_PIPE").map_err(|_| "Missing sandbox pipe")?;
    validate_pipe(&name)?;
    let mut pipe = std::fs::OpenOptions::new()
        .read(true)
        .write(true)
        .open(format!(r"\\.\pipe\{name}"))
        .map_err(|e| e.to_string())?;
    let mut owner = 0;
    if unsafe { GetNamedPipeServerProcessId(pipe.as_raw_handle(), &mut owner) } == 0 || owner != pid
    {
        return Err("Wrong pipe owner".into());
    }
    writeln!(pipe, "{line}").map_err(|e| e.to_string())?;
    let mut answer = String::new();
    BufReader::new(pipe)
        .read_line(&mut answer)
        .map_err(|e| e.to_string())?;
    if answer.trim() == "success" {
        Ok(())
    } else {
        Err(format!("Rejected {line}: {answer}"))
    }
}

fn fixture(index: usize) -> Result<usize, String> {
    if index >= 52 {
        return Err("Invalid tile".into());
    }
    Ok(index / 4 + 1)
}

#[derive(Default)]
pub struct Preview {
    hwnd: isize,
    thumb: isize,
    pid: u32,
    current: usize,
    paused: bool,
    layout: usize,
    ready: bool,
    glass: Option<&'static libloading::Library>,
}

type Glass = unsafe extern "C" fn(isize) -> bool;
impl Preview {
    fn attach(&mut self, hwnd: isize) -> Result<(), String> {
        let dest = hwnd as _;
        let mode = material();
        unsafe {
            let _ = DwmSetWindowAttribute(dest, 20, (&1i32 as *const i32).cast(), 4);
            match mode.as_str() {
                "solid" => (),
                "mica" | "acrylic" => {
                    let value: i32 = if mode == "mica" { 2 } else { 3 };
                    let margins = MARGINS {
                        cxLeftWidth: -1,
                        cxRightWidth: -1,
                        cyTopHeight: -1,
                        cyBottomHeight: -1,
                    };
                    if DwmExtendFrameIntoClientArea(dest, &margins) < 0
                        || DwmSetWindowAttribute(dest, 38, (&value as *const i32).cast(), 4) < 0
                    {
                        return Err("Unsupported backdrop".into());
                    }
                }
                "glass" => {
                    let dll = env::current_exe()
                        .map_err(|e| e.to_string())?
                        .with_file_name("direct_glass.dll");
                    // The renderer has a process-lifetime GPU thread. Never unload it mid-frame.
                    let lib = Box::leak(Box::new(
                        libloading::Library::new(dll).map_err(|e| e.to_string())?,
                    ));
                    if !(lib.get::<Glass>(b"attach").map_err(|e| e.to_string())?)(hwnd) {
                        return Err("Glass attach failed".into());
                    }
                    self.glass = Some(lib);
                }
                _ => return Err("Unknown material".into()),
            }
            self.hwnd = hwnd;
            if let Ok(source) = env::var("WT_PHASE5_SOURCE") {
                let src = source.parse::<isize>().map_err(|_| "Bad source")? as _;
                self.pid = env::var("WT_PHASE5_PID")
                    .unwrap_or_default()
                    .parse()
                    .map_err(|_| "Bad pid")?;
                let mut owner = 0;
                GetWindowThreadProcessId(src, &mut owner);
                if owner == 0
                    || owner != self.pid
                    || DwmRegisterThumbnail(dest, src, &mut self.thumb) < 0
                {
                    return Err("Preview unavailable".into());
                }
                self.current = 1;
            }
        }
        Ok(())
    }
    pub fn update(
        &mut self,
        hwnd: isize,
        index: usize,
        settings: bool,
        paused: bool,
        layout: usize,
    ) -> Result<(), String> {
        let id = fixture(index)?;
        let fit = ["Fill", "Fit", "Stretch"]
            .get(layout)
            .ok_or("Invalid layout")?;
        if self.hwnd == 0 {
            self.attach(hwnd)?
        }
        if self.thumb == 0 {
            return Ok(());
        }
        if id != self.current {
            command(self.pid, &format!("swap {id}"))?;
            self.current = id;
            self.layout = usize::MAX
        }
        if self.layout != layout {
            command(self.pid, &format!("layout {fit}"))?;
            self.layout = layout
        }
        if self.paused != paused {
            command(self.pid, if paused { "pause" } else { "play" })?;
            self.paused = paused
        }
        unsafe {
            let mut rect = RECT::default();
            GetClientRect(hwnd as _, &mut rect);
            let px = |n: i32| (n * GetDpiForWindow(hwnd as _) as i32 + 48) / 96;
            let props = DWM_THUMBNAIL_PROPERTIES {
                dwFlags: DWM_TNP_VISIBLE | DWM_TNP_RECTDESTINATION,
                fVisible: (!settings) as i32,
                rcDestination: RECT {
                    left: rect.right - px(296),
                    top: px(84),
                    right: rect.right - px(24),
                    bottom: px(237),
                },
                ..Default::default()
            };
            if DwmUpdateThumbnailProperties(self.thumb, &props) < 0 {
                return Err("Thumbnail lost".into());
            }
            if !self.ready {
                if self.glass.is_some() {
                    let start = std::time::Instant::now();
                    while !self.glass_running() {
                        if start.elapsed().as_secs() >= 3 {
                            return Err("Glass renderer unavailable".into());
                        }
                        std::thread::sleep(std::time::Duration::from_millis(10));
                    }
                }
                if DwmFlush() < 0 {
                    return Err("DWM synchronization failed".into());
                }
                std::fs::write(
                    env::temp_dir().join(format!("wt-p5-{}.ready", std::process::id())),
                    hwnd.to_string(),
                )
                .map_err(|e| e.to_string())?;
                self.ready = true;
            }
        }
        Ok(())
    }
    pub fn glass_running(&self) -> bool {
        self.glass
            .is_some_and(|lib| unsafe { lib.get::<Glass>(b"running").is_ok_and(|f| f(self.hwnd)) })
    }
}
impl Drop for Preview {
    fn drop(&mut self) {
        unsafe {
            if self.thumb != 0 {
                DwmUnregisterThumbnail(self.thumb);
            }
            if let Some(lib) = self.glass {
                if let Ok(f) = lib.get::<unsafe extern "C" fn(isize)>(b"detach") {
                    f(self.hwnd)
                }
            }
        }
    }
}

#[test]
fn sandbox_only() {
    assert!(validate_pipe("Phase5_0123456789abcdef0123456789abcdef").is_ok());
    for bad in [
        "WallpaperTurbo_IPC_12",
        "Phase5_",
        "Phase5_0123456789abcdef0123456789abcde/",
    ] {
        assert!(validate_pipe(bad).is_err());
    }
}

#[test]
fn fixture_mapping() {
    for i in 0..52 {
        assert_eq!(fixture(i), Ok(i / 4 + 1))
    }
    assert!(fixture(52).is_err());
    assert!(fixture(usize::MAX).is_err());
}
