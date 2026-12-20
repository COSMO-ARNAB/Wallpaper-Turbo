#![windows_subsystem = "windows"]
#[path = "daemon/pipe.rs"]
mod pipe;
use serde_json::json;
use std::{
    env, fs, process,
    sync::mpsc::Receiver,
    time::{Duration, Instant},
};
use turbo_bridge::*;
use turbo_media::{Frame, Movie, Runtime};
use turbo_protocol::{Action, Failure, dispatch};
use turbo_render::{Gpu, Layout, Processor};
use turbo_win::Host;
use windows_sys::Win32::System::{ProcessStatus::EmptyWorkingSet, Threading::GetCurrentProcess};

struct Session {
    index: i32,
    entry: Entry,
    pipe: String,
    layout: i32,
    mute: bool,
    paused: bool,
    mode: i32,
    ui: i32,
    software: bool,
    position: i64,
}
impl Session {
    fn publish(&self, ready: bool) -> Result<()> {
        save(
            &state_path(),
            &json!({
                "ProcessId":process::id(),"ActiveWallpaperIndex":self.index,"ActiveWallpaperTitle":self.entry.title,
                "IsPlaying":!self.paused && ready,"IsReady":ready,"IpcPipeName":self.pipe,"UpdatedAtUtc":now(),
                "WallpaperId":self.entry.id,"Layout":self.layout,"Mute":self.mute,"PauseMode":self.mode,"UiPid":self.ui,
                "SupervisorPid":env::var("WT_BRIDGE_PID").ok().and_then(|s|s.parse::<u32>().ok())
            }),
        )
    }
}
fn layout(n: i32) -> Layout {
    match n {
        1 => Layout::Fit,
        2 => Layout::Stretch,
        _ => Layout::Fill,
    }
}
fn main() {
    if flag("--stop") {
        if Handle::signal(&name(STOP)).is_err() {
            process::exit(1);
        }
        return;
    }
    if let Err(e) = run() {
        let _ = fs::write(root().join("daemon-error.log"), format!("{} {e}", now()));
        process::exit(if e.is::<turbo_media::UnsupportedMedia>() {
            42
        } else {
            1
        });
    }
}
fn run() -> Result<()> {
    let _engine = Handle::unique(ENGINE, true)?;
    fs::create_dir_all(root())?;
    #[cfg(feature = "sandbox")]
    if env::var_os("WT_TEST_TIMEOUT").is_some() {
        std::thread::sleep(Duration::from_secs(30));
    }
    let (index, entry) = item(
        value("--wallpaper")
            .and_then(|s| s.parse().ok())
            .or_else(positional_index)
            .unwrap_or(1),
        value("--wallpaper-id").as_deref(),
    )?;
    let mode = value("--pause-mode").unwrap_or_default();
    let mut s = Session {
        index,
        layout: env::var("WT_BRIDGE_LAYOUT")
            .ok()
            .and_then(|s| s.parse().ok())
            .unwrap_or(entry.layout),
        entry,
        pipe: pipe()?,
        mute: value("--mute-audio").is_none_or(|v| !v.eq_ignore_ascii_case("false")),
        paused: env::var("WT_BRIDGE_PAUSED").as_deref() == Ok("1"),
        ui: value("--ui-pid").and_then(|s| s.parse().ok()).unwrap_or(0),
        mode: if flag("--pause-on-focus") {
            1
        } else {
            match mode.to_ascii_lowercase().as_str() {
                "focused" => 1,
                "none" => 2,
                _ => mode.parse().unwrap_or(0),
            }
        },
        software: flag("--software-decode"),
        position: 0,
    };
    s.publish(false)?;
    let runtime = Runtime::start()?;
    let requests = pipe::serve(&s.pipe)?;
    for delay in [0, 100, 250, 500, 1000] {
        if delay > 0 {
            std::thread::sleep(Duration::from_millis(delay));
        }
        let result = play(&runtime, &mut s, &requests);
        if !turbo_win::rebuild_requested()
            && result
                .as_ref()
                .err()
                .is_none_or(|e| !turbo_render::device_error(e.as_ref()))
        {
            return result;
        }
        s.publish(false)?;
    }
    Err("desktop recovery exhausted".into())
}
fn play(rt: &Runtime, s: &mut Session, requests: &Receiver<pipe::Request>) -> Result<()> {
    let host = Host::new()?;
    let gpu = Gpu::open(&host, "auto")?;
    let mut movie = Movie::open(rt, &gpu.device, &s.entry.path, s.software, s.position)?;
    let mut renderer = Processor::new(&gpu, &host, movie.size, movie.rate, layout(s.layout))?;
    let mut visible = movie.read()?.ok_or("empty source")?;
    renderer.present(&visible.texture, visible.slice)?;
    host.reveal()?;
    s.publish(true)?;
    if let Ok(event) = env::var("WT_BRIDGE_READY") {
        Handle::signal(&event)?;
    }
    let mut heartbeat = Instant::now() + Duration::from_secs(60);
    let mut deadline = Instant::now();
    let mut queued: Option<Frame> = None;
    let mut sleep_at_end = false;
    loop {
        if let Ok(request) = requests.try_recv() {
            let line = request.line.trim();
            let mut rollback = None;
            let response = if line.eq_ignore_ascii_case("capabilities") {
                Some("v1 telemetry\r\n".to_owned())
            } else if line.eq_ignore_ascii_case("telemetry") {
                Some(format!(
                    "{}\r\n",
                    json!({"engine":"rust","presented":renderer.count()?,"position":s.position})
                ))
            } else {
                dispatch(&request.line, Some(s.index), |action| {
                    match action {
                        Action::Trim => {
                            unsafe {
                                EmptyWorkingSet(GetCurrentProcess());
                            }
                            return Ok(());
                        }
                        Action::Pause => {
                            s.paused = true;
                            unsafe {
                                EmptyWorkingSet(GetCurrentProcess());
                            }
                        }
                        Action::Play => {
                            s.paused = false;
                            deadline = Instant::now();
                        }
                        Action::UiPid(pid) => s.ui = pid,
                        Action::Mute(v) => s.mute = v,
                        Action::PauseMode(v) => s.mode = v,
                        Action::Layout(v) => {
                            let replacement = renderer
                                .replacement(&gpu, &host, movie.size, movie.rate, layout(v))
                                .map_err(|e| Failure::Other(e.to_string()))?;
                            replacement
                                .present(&visible.texture, visible.slice)
                                .map_err(|e| Failure::Other(e.to_string()))?;
                            renderer = replacement;
                            s.layout = v;
                        }
                        Action::Swap(n) => {
                            let list = library().map_err(|_| Failure::ManifestReload)?;
                            if n < 1 || n as usize > list.len() {
                                return Err(Failure::IndexRange(list.len()));
                            }
                            let entry = list.into_iter().nth(n as usize - 1).unwrap();
                            if !entry.path.is_file() {
                                return Err(Failure::MissingVideo(
                                    entry.path.display().to_string(),
                                ));
                            }
                            rollback = Some(entry.id.clone());
                            let mut incoming =
                                Movie::open(rt, &gpu.device, &entry.path, s.software, 0)
                                    .map_err(|e| Failure::Swap(e.to_string()))?;
                            let first = incoming
                                .read()
                                .map_err(|e| Failure::Swap(e.to_string()))?
                                .ok_or(Failure::NoSessions)?;
                            let next = renderer
                                .replacement(
                                    &gpu,
                                    &host,
                                    incoming.size,
                                    incoming.rate,
                                    layout(entry.layout),
                                )
                                .map_err(|e| Failure::Swap(e.to_string()))?;
                            next.present(&first.texture, first.slice)
                                .map_err(|e| Failure::Swap(e.to_string()))?;
                            rollback = None;
                            s.index = n;
                            s.layout = entry.layout;
                            s.entry = entry;
                            s.paused = false;
                            s.position = first.pts;
                            visible = first;
                            queued = None;
                            movie = incoming;
                            renderer = next;
                            deadline = Instant::now();
                            sleep_at_end = false;
                        }
                    }
                    s.publish(true).map_err(|e| Failure::Other(e.to_string()))
                })
            };
            if let Some(id) = rollback {
                // Preserve the last displayed frame in v1 state until the replacement takes over.
                let mut state = json(&state_path())?;
                state["RollbackId"] = json!(id);
                save(&state_path(), &state)?;
                let _ = request
                    .reply
                    .send(Some("error: legacy fallback pending\r\n".into()));
                // Wait for the pipe worker to flush the acknowledgement before exiting.
                let _ = request.flushed.recv_timeout(Duration::from_millis(500));
                process::exit(42);
            }
            let _ = request.reply.send(response);
            continue;
        }
        if Instant::now() >= heartbeat {
            s.publish(true)?;
            heartbeat = Instant::now() + Duration::from_secs(60);
        }
        if !s.paused && !sleep_at_end && queued.is_none() {
            let mut next = movie.read()?;
            let looped = next.is_none();
            if looped {
                if movie.is_still() {
                    sleep_at_end = true;
                } else {
                    movie.rewind()?;
                    next = movie.read()?;
                }
            }
            if let Some(frame) = next {
                let delta = if looped {
                    visible.duration
                } else {
                    frame.pts.saturating_sub(visible.pts)
                };
                let ticks = if delta > 0 {
                    delta.min(100_000_000) as u64
                } else {
                    10_000_000 * movie.rate.Denominator as u64 / movie.rate.Numerator as u64
                };
                deadline += Duration::from_nanos(ticks * 100);
                queued = Some(frame);
            } else if !sleep_at_end {
                return Err("empty loop".into());
            }
        }
        if !s.paused && queued.is_some() && Instant::now() >= deadline {
            let f = queued.take().unwrap();
            renderer.present(&f.texture, f.slice)?;
            s.position = f.pts;
            visible = f;
            if deadline.elapsed() > Duration::from_millis(100) {
                deadline = Instant::now();
            }
            continue;
        }
        let until = if s.paused || sleep_at_end {
            heartbeat
        } else {
            heartbeat.min(deadline)
        };
        if !host.wait_for_command(until) {
            if turbo_win::suspend_requested() {
                Handle::signal(&name(STOP))?;
                return Ok(());
            }
            return Err("window interrupted".into());
        }
    }
}
