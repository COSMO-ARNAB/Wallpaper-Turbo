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

use std::{env, os::windows::io::AsRawHandle, time::Duration};
use tokio::{
    io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader},
    net::windows::named_pipe::ClientOptions,
    sync::watch,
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
async fn pipe_exchange(pid: u32, line: &str) -> Result<String, String> {
    let name = env::var("WT_PHASE5_PIPE").map_err(|_| "Missing sandbox pipe")?;
    validate_pipe(&name)?;
    let path = format!(r"\\.\pipe\{name}");
    // Single-instance named pipe briefly disconnects between sequential commands.
    let mut pipe = loop {
        match ClientOptions::new().open(&path) {
            Ok(pipe) => break pipe,
            Err(e) if matches!(e.raw_os_error(), Some(231 | 233)) => {
                tokio::time::sleep(Duration::from_millis(5)).await;
            }
            Err(e) => return Err(e.to_string()),
        }
    };
    let mut owner = 0;
    if unsafe { GetNamedPipeServerProcessId(pipe.as_raw_handle(), &mut owner) } == 0 || owner != pid
    {
        return Err("Wrong pipe owner".into());
    }
    pipe.write_all(format!("{line}\n").as_bytes())
        .await
        .map_err(|e| e.to_string())?;
    let mut answer = String::new();
    BufReader::new(pipe.take(1024))
        .read_line(&mut answer)
        .await
        .map_err(|e| e.to_string())?;
    Ok(answer)
}
async fn command(pid: u32, line: &str) -> Result<(), String> {
    let answer = pipe_exchange(pid, line).await?;
    if answer.trim() == "success" {
        Ok(())
    } else {
        Err(format!("Rejected {line}: {answer}"))
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
struct Playback {
    id: usize,
    layout: &'static str,
    paused: bool,
}

impl Playback {
    fn initial_changes(next: Self, already_on_id: bool) -> Vec<String> {
        let mut lines = Vec::new();
        if !already_on_id {
            lines.push(format!("swap {}", next.id));
        }
        lines.push(format!("layout {}", next.layout));
        lines.push(if next.paused { "pause" } else { "play" }.into());
        lines
    }

    fn changes(self, next: Self) -> Vec<String> {
        let mut lines = Vec::new();
        if self.id != next.id {
            lines.push(format!("swap {}", next.id));
        }
        if self.id != next.id || self.layout != next.layout {
            lines.push(format!("layout {}", next.layout));
        }
        // The daemon clears HostPaused on swap, so re-apply pause when switching while paused.
        if self.paused != next.paused || (self.id != next.id && next.paused) {
            lines.push(if next.paused { "pause" } else { "play" }.into());
        }
        lines
    }
}

fn close_own_window(hwnd: isize) {
    // Never close a recycled handle owned by another process.
    unsafe {
        let mut owner = 0;
        GetWindowThreadProcessId(hwnd as _, &mut owner);
        if owner == std::process::id() {
            PostMessageW(hwnd as _, WM_CLOSE, 0, 0);
        }
    }
}

fn controller(pid: u32, hwnd: isize) -> Result<watch::Sender<Option<Playback>>, String> {
    let (tx, mut rx) = watch::channel(None::<Playback>);
    let runtime = tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()
        .map_err(|e| e.to_string())?;
    std::thread::Builder::new()
        .name("sandbox-preview".into())
        .spawn(move || {
            runtime.block_on(async move {
                let mut applied: Option<Playback> = None;
                while rx.changed().await.is_ok() {
                    let Some(next) = *rx.borrow_and_update() else {
                        continue;
                    };
                    let lines = match applied {
                        Some(prev) => prev.changes(next),
                        None => {
                            let probe = format!("is-ready {}", next.id);
                            let result = tokio::time::timeout(
                                Duration::from_secs(3),
                                pipe_exchange(pid, &probe),
                            )
                            .await;
                            let Ok(Ok(answer)) = result else {
                                eprintln!("Sandbox preview failed on {probe}: {result:?}");
                                close_own_window(hwnd);
                                return;
                            };
                            Playback::initial_changes(
                                next,
                                answer.trim() == format!("ready {}", next.id),
                            )
                        }
                    };
                    for line in lines {
                        let result =
                            tokio::time::timeout(Duration::from_secs(3), command(pid, &line)).await;
                        if !matches!(result, Ok(Ok(()))) {
                            eprintln!("Sandbox preview failed on {line}: {result:?}");
                            close_own_window(hwnd);
                            return;
                        }
                    }
                    applied = Some(next);
                }
            });
        })
        .map_err(|e| e.to_string())?;
    Ok(tx)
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
    controller: Option<watch::Sender<Option<Playback>>>,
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
                let pid: u32 = env::var("WT_PHASE5_PID")
                    .unwrap_or_default()
                    .parse()
                    .map_err(|_| "Bad pid")?;
                let mut owner = 0;
                GetWindowThreadProcessId(src, &mut owner);
                if owner == 0
                    || owner != pid
                    || DwmRegisterThumbnail(dest, src, &mut self.thumb) < 0
                {
                    return Err("Preview unavailable".into());
                }
                self.controller = Some(controller(pid, hwnd)?);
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
        let tx = self.controller.as_ref().ok_or("Missing sandbox worker")?;
        let next = Some(Playback {
            id,
            layout: fit,
            paused,
        });
        tx.send_if_modified(|current| {
            if *current == next {
                return false;
            }
            *current = next;
            true
        });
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
            if let Some(lib) = self.glass
                && let Ok(f) = lib.get::<unsafe extern "C" fn(isize)>(b"detach")
            {
                f(self.hwnd)
            }
        }
    }
}

#[test]
fn preview_routing() {
    let initial = Playback {
        id: 1,
        layout: "Fill",
        paused: false,
    };
    let other = Playback {
        id: 2,
        layout: "Fit",
        paused: true,
    };
    assert!(initial.changes(initial).is_empty());
    assert_eq!(initial.changes(other), ["swap 2", "layout Fit", "pause"]);
    assert_eq!(other.changes(initial), ["swap 1", "layout Fill", "play"]);
    assert_eq!(
        initial.changes(Playback { id: 3, ..initial }),
        ["swap 3", "layout Fill"]
    );
    assert_eq!(
        other.changes(Playback { id: 3, ..other }),
        ["swap 3", "layout Fit", "pause"]
    );
    assert_eq!(
        Playback::initial_changes(initial, true),
        ["layout Fill", "play"]
    );
    assert_eq!(
        Playback::initial_changes(initial, false),
        ["swap 1", "layout Fill", "play"]
    );
    assert_eq!(
        Playback::initial_changes(other, false),
        ["swap 2", "layout Fit", "pause"]
    );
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
