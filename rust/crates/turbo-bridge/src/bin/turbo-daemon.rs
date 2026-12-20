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
use turbo_protocol::{
    Action, Failure, dispatch,
    policy::{
        PlaybackPolicy, Rect, VisibilityInput, WindowCandidate, evaluate_visibility,
        is_desktop_shell_class, parse_power_policy_command,
    },
};
use turbo_render::{Gpu, Layout, Processor};
use turbo_win::{
    Host,
    watchdog::{
        RawRect, RawWindow, WinEventWatcher, capture_desktop_snapshot, is_session_locked,
        monotonic_us, sample_power_status,
    },
};
use windows_sys::Win32::System::{ProcessStatus::EmptyWorkingSet, Threading::GetCurrentProcess};

const GRACE_PERIOD: Duration = Duration::from_secs(3);

struct Session {
    index: i32,
    entry: Entry,
    pipe: String,
    layout: i32,
    mute: bool,
    policy: PlaybackPolicy,
    ui: i32,
    software: bool,
    position: i64,
    last_decision: &'static str,
    last_pause_latency_us: Option<u64>,
}
impl Session {
    fn publish(&self, ready: bool) -> Result<()> {
        save(
            &state_path(),
            &json!({
                "ProcessId": process::id(),
                "ActiveWallpaperIndex": self.index,
                "ActiveWallpaperTitle": self.entry.title,
                "IsPlaying": !self.policy.is_paused() && ready,
                "IsReady": ready,
                "IpcPipeName": self.pipe,
                "UpdatedAtUtc": now(),
                "WallpaperId": self.entry.id,
                "Layout": self.layout,
                "Mute": self.mute,
                "PauseMode": self.policy.mode.as_wire(),
                "UiPid": self.ui,
                "SupervisorPid": env::var("WT_BRIDGE_PID").ok().and_then(|s| s.parse::<u32>().ok()),
                "PowerPolicyOwned": self.policy.power_policy_owned,
                "BatterySaverEnabled": self.policy.power.battery_saver_enabled,
                "HostPaused": self.policy.reasons.host,
                "PauseReasons": self.policy.reasons.active_names(),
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
fn to_rect(r: RawRect) -> Rect {
    Rect {
        left: r.left,
        top: r.top,
        right: r.right,
        bottom: r.bottom,
    }
}
fn to_candidate(w: &RawWindow) -> WindowCandidate {
    WindowCandidate {
        pid: w.pid,
        is_visible: w.is_visible,
        is_iconic: w.is_iconic,
        is_cloaked: w.is_cloaked,
        is_transparent_overlay: w.is_transparent_overlay,
        is_zoomed: w.is_zoomed,
        is_desktop_shell: is_desktop_shell_class(&w.class_name),
        on_target_monitor: w.on_target_monitor,
        rect: w.rect.map(to_rect),
    }
}
fn evaluate_and_update_visibility(
    s: &mut Session,
    host: &Host,
    in_grace_period: bool,
    first_frame_ready: bool,
) {
    let snap = capture_desktop_snapshot(host.monitor);
    let fg = snap.foreground.as_ref().map(to_candidate);
    let z_order: Vec<WindowCandidate> = snap.z_order.iter().map(to_candidate).collect();
    let input = VisibilityInput {
        mode: s.policy.mode,
        in_grace_period,
        first_frame_ready,
        quns_fullscreen: snap.quns_fullscreen,
        own_pid: process::id(),
        excluded_pid: s.ui.max(0) as u32,
        monitor_rect: to_rect(snap.monitor_rect),
        work_rect: to_rect(snap.work_rect),
        foreground: fg,
        z_order: &z_order,
    };
    let decision = evaluate_visibility(&input);
    s.last_decision = match decision {
        turbo_protocol::policy::VisibilityDecision::Visible => "visible",
        turbo_protocol::policy::VisibilityDecision::Obscured(reason) => reason,
    };
    s.policy.set_visibility_obscured(decision.is_obscured());
}
fn trim_working_set() {
    unsafe {
        EmptyWorkingSet(GetCurrentProcess());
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
    turbo_win::enable_daemon_power_events();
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
    let mode_wire = if flag("--pause-on-focus") {
        1
    } else {
        match mode.to_ascii_lowercase().as_str() {
            "focused" => 1,
            "none" => 2,
            _ => mode.parse().unwrap_or(0),
        }
    };
    let mut policy = PlaybackPolicy::default();
    policy.set_pause_mode(mode_wire);
    policy.set_host_paused(env::var("WT_BRIDGE_PAUSED").as_deref() == Ok("1"));
    // Sample power and lock state before decoding so initial playback respects AC/DC and lock policy.
    let initial_power = sample_power_status();
    policy.update_power(initial_power.on_battery, initial_power.os_battery_saver);
    policy.set_locked(is_session_locked());
    if let Some(arg) = value("--battery-saver").or_else(|| env::var("WT_BRIDGE_BATTERY_SAVER").ok())
    {
        let enabled = arg.eq_ignore_ascii_case("true") || arg == "1";
        policy.set_battery_saver_enabled(enabled);
    }

    let mut s = Session {
        index,
        layout: env::var("WT_BRIDGE_LAYOUT")
            .ok()
            .and_then(|s| s.parse().ok())
            .unwrap_or(entry.layout),
        entry,
        pipe: pipe()?,
        mute: value("--mute-audio").is_none_or(|v| !v.eq_ignore_ascii_case("false")),
        policy,
        ui: value("--ui-pid").and_then(|s| s.parse().ok()).unwrap_or(0),
        software: flag("--software-decode"),
        position: 0,
        last_decision: "visible",
        last_pause_latency_us: None,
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
    let _win_events = WinEventWatcher::install();
    let gpu = Gpu::open(&host, "auto")?;
    let mut movie = Movie::open(rt, &gpu.device, &s.entry.path, s.software, s.position)?;
    let mut renderer = Processor::new(&gpu, &host, movie.size, movie.rate, layout(s.layout))?;
    let mut visible = movie.read()?.ok_or("empty source")?;
    renderer.present(&visible.texture, visible.slice)?;
    host.reveal()?;
    if s.policy.is_paused() {
        trim_working_set();
    }
    s.publish(true)?;
    if let Ok(event) = env::var("WT_BRIDGE_READY") {
        Handle::signal(&event)?;
    }
    let mut heartbeat = Instant::now() + Duration::from_secs(60);
    let mut deadline = Instant::now();
    let mut grace_until = Instant::now() + GRACE_PERIOD;
    let mut grace_checked = false;
    let mut queued: Option<Frame> = None;
    let mut sleep_at_end = false;
    loop {
        if let Ok(request) = requests.try_recv() {
            let line = request.line.trim();
            let mut rollback = None;
            let response = if line.eq_ignore_ascii_case("capabilities") {
                Some("v1 telemetry power-policy\r\n".to_owned())
            } else if line.eq_ignore_ascii_case("telemetry") {
                Some(format!(
                    "{}\r\n",
                    json!({
                        "engine": "rust",
                        "presented": renderer.count()?,
                        "position": s.position,
                        "paused": s.policy.is_paused(),
                        "pause_reasons": s.policy.reasons.active_names(),
                        "pause_mode": s.policy.mode.as_wire(),
                        "power_policy_owned": s.policy.power_policy_owned,
                        "battery_saver_enabled": s.policy.power.battery_saver_enabled,
                        "on_battery": s.policy.power.on_battery,
                        "os_battery_saver": s.policy.power.os_battery_saver,
                        "last_decision": s.last_decision,
                        "last_pause_latency_us": s.last_pause_latency_us,
                    })
                ))
            } else if let Some(parsed) = parse_power_policy_command(line) {
                match parsed {
                    Ok(enabled) => {
                        let was_paused = s.policy.is_paused();
                        let pwr = sample_power_status();
                        s.policy.set_battery_saver_enabled(enabled);
                        s.policy.update_power(pwr.on_battery, pwr.os_battery_saver);
                        if !was_paused && s.policy.is_paused() {
                            queued = None;
                            trim_working_set();
                        } else if was_paused && !s.policy.is_paused() {
                            deadline = Instant::now();
                        }
                        let _ = s.publish(true);
                        Some("ack: power-policy\r\n".to_owned())
                    }
                    Err(bad) => Some(format!("error: invalid power policy argument: {bad}\r\n")),
                }
            } else {
                dispatch(&request.line, Some(s.index), |action| {
                    let was_paused = s.policy.is_paused();
                    match action {
                        Action::Trim => {
                            trim_working_set();
                            return Ok(());
                        }
                        Action::Pause => {
                            s.policy.set_host_paused(true);
                            queued = None;
                            trim_working_set();
                        }
                        Action::Play => {
                            s.policy.set_host_paused(false);
                            if !s.policy.is_paused() {
                                deadline = Instant::now();
                            }
                        }
                        Action::UiPid(pid) => {
                            s.ui = pid;
                            evaluate_and_update_visibility(
                                s,
                                &host,
                                Instant::now() < grace_until,
                                true,
                            );
                        }
                        Action::Mute(v) => s.mute = v,
                        Action::PauseMode(v) => {
                            s.policy.set_pause_mode(v);
                            evaluate_and_update_visibility(
                                s,
                                &host,
                                Instant::now() < grace_until,
                                true,
                            );
                            if was_paused && !s.policy.is_paused() {
                                deadline = Instant::now();
                            }
                        }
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
                            s.policy.on_swap_started();
                            grace_until = Instant::now() + GRACE_PERIOD;
                            grace_checked = false;
                            s.position = first.pts;
                            visible = first;
                            queued = None;
                            movie = incoming;
                            renderer = next;
                            deadline = Instant::now();
                            sleep_at_end = false;
                        }
                    }
                    if !was_paused && s.policy.is_paused() {
                        queued = None;
                        trim_working_set();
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

        // Process OS power, WTS lock/unlock, and WinEvent visibility transitions (zero polling).
        let events = turbo_win::take_system_events();
        let grace_expired = !grace_checked && Instant::now() >= grace_until;
        if events.resumed
            || events.suspended
            || events.power_changed
            || events.session_changed
            || events.visibility_dirty
            || grace_expired
        {
            let was_paused = s.policy.is_paused();
            if events.resumed {
                s.policy.set_suspended(false);
                if !host.is_parent_valid() {
                    turbo_win::request_rebuild();
                    return Err("desktop parent invalid after resume".into());
                }
            } else if events.suspended {
                s.policy.set_suspended(true);
            }
            if events.session_changed {
                s.policy.set_locked(events.locked);
                if !events.locked {
                    // Re-sample power on unlock so lock -> unplug -> unlock remains paused on battery.
                    let pwr = sample_power_status();
                    s.policy.update_power(pwr.on_battery, pwr.os_battery_saver);
                }
            }
            if events.power_changed || events.resumed {
                let pwr = sample_power_status();
                s.policy.update_power(pwr.on_battery, pwr.os_battery_saver);
            }
            if events.visibility_dirty
                || grace_expired
                || (events.session_changed && !events.locked)
            {
                if grace_expired {
                    grace_checked = true;
                }
                evaluate_and_update_visibility(s, &host, Instant::now() < grace_until, true);
            }
            let now_paused = s.policy.is_paused();
            if was_paused != now_paused {
                if now_paused {
                    queued = None;
                    trim_working_set();
                    if events.event_timestamp_us > 0 {
                        s.last_pause_latency_us =
                            Some(monotonic_us().saturating_sub(events.event_timestamp_us));
                    }
                    eprintln!(
                        "[Watchdog] paused reasons={:?} decision={} latency_us={:?}",
                        s.policy.reasons.active_names(),
                        s.last_decision,
                        s.last_pause_latency_us
                    );
                } else {
                    deadline = Instant::now();
                    eprintln!("[Watchdog] resumed decision={}", s.last_decision);
                }
                s.publish(true)?;
            }
        }

        if Instant::now() >= heartbeat {
            s.publish(true)?;
            heartbeat = Instant::now() + Duration::from_secs(60);
        }
        if !s.policy.is_paused() && !sleep_at_end && queued.is_none() {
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
        if !s.policy.is_paused() && queued.is_some() && Instant::now() >= deadline {
            let f = queued.take().unwrap();
            renderer.present(&f.texture, f.slice)?;
            s.position = f.pts;
            visible = f;
            if deadline.elapsed() > Duration::from_millis(100) {
                deadline = Instant::now();
            }
            continue;
        }
        let mut until = if s.policy.is_paused() || sleep_at_end {
            heartbeat
        } else {
            heartbeat.min(deadline)
        };
        if !grace_checked && !s.policy.is_paused() {
            until = until.min(grace_until);
        }
        if !host.wait_for_command(until) {
            return Err("window interrupted".into());
        }
    }
}
