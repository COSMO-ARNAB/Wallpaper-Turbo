//! Automated Phase 3 reliability, pause-latency, Explorer recovery, swap-leak, and soak harness.

use serde_json::{Value, json};
use std::{
    env,
    fs::{self, OpenOptions},
    io::{BufRead, BufReader, Write},
    mem::size_of,
    path::PathBuf,
    ptr::{null, null_mut},
    thread,
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Foundation::*,
    System::{
        LibraryLoader::GetModuleHandleW,
        ProcessStatus::{
            K32GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS, PROCESS_MEMORY_COUNTERS_EX,
        },
        Threading::{
            GR_GDIOBJECTS, GR_USEROBJECTS, GetGuiResources, GetProcessHandleCount, OpenProcess,
            PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_VM_READ,
        },
    },
    UI::WindowsAndMessaging::*,
};

type Result<T> = std::result::Result<T, Box<dyn std::error::Error>>;

/// Windows 10 1709+ `PROCESS_MEMORY_COUNTERS_EX2` layout exposing exact `PrivateWorkingSetSize`.
#[repr(C)]
#[derive(Default)]
struct ProcessMemoryCountersEx2 {
    cb: u32,
    page_fault_count: u32,
    peak_working_set_size: usize,
    working_set_size: usize,
    quota_peak_paged_pool_usage: usize,
    quota_paged_pool_usage: usize,
    quota_peak_non_paged_pool_usage: usize,
    quota_non_paged_pool_usage: usize,
    pagefile_usage: usize,
    peak_pagefile_usage: usize,
    private_usage: usize,
    private_working_set_size: usize,
    shared_commit_usage: u64,
}

#[derive(Debug, Clone, Copy, Default)]
struct ProcMetrics {
    private_ws_bytes: u64,
    commit_bytes: u64,
    handles: u32,
    gdi_objects: u32,
    user_objects: u32,
}

fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

fn arg_value(args: &[String], key: &str) -> Option<String> {
    args.windows(2).find(|w| w[0] == key).map(|w| w[1].clone())
}

fn send_ipc(pipe_name: &str, command: &str) -> Result<String> {
    let path = format!(r"\\.\pipe\{pipe_name}");
    let deadline = Instant::now() + Duration::from_millis(1500);
    let mut file = loop {
        match OpenOptions::new().read(true).write(true).open(&path) {
            Ok(f) => break f,
            Err(e) if Instant::now() < deadline => {
                let _ = e;
                thread::sleep(Duration::from_millis(5));
            }
            Err(e) => return Err(format!("open pipe {path} failed: {e}").into()),
        }
    };
    file.write_all(format!("{command}\r\n").as_bytes())?;
    file.flush()?;
    let mut reader = BufReader::new(file);
    let mut reply = String::new();
    reader.read_line(&mut reply)?;
    Ok(reply.trim_end_matches(['\r', '\n']).to_owned())
}

fn query_telemetry(pipe_name: &str) -> Result<Value> {
    let raw = send_ipc(pipe_name, "telemetry")?;
    Ok(serde_json::from_str(&raw)?)
}

fn sample_process(pid: u32) -> Result<ProcMetrics> {
    unsafe {
        let mut h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_VM_READ, 0, pid);
        if h.is_null() {
            h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        }
        if h.is_null() {
            return Err(format!("OpenProcess({pid}) failed").into());
        }
        let mut ex2 = ProcessMemoryCountersEx2 {
            cb: size_of::<ProcessMemoryCountersEx2>() as u32,
            ..Default::default()
        };
        let (private_ws, commit) = if K32GetProcessMemoryInfo(
            h,
            (&mut ex2 as *mut ProcessMemoryCountersEx2).cast::<PROCESS_MEMORY_COUNTERS>(),
            ex2.cb,
        ) != 0
        {
            (
                ex2.private_working_set_size as u64,
                ex2.private_usage as u64,
            )
        } else {
            let mut ex = PROCESS_MEMORY_COUNTERS_EX {
                cb: size_of::<PROCESS_MEMORY_COUNTERS_EX>() as u32,
                ..Default::default()
            };
            if K32GetProcessMemoryInfo(
                h,
                (&mut ex as *mut PROCESS_MEMORY_COUNTERS_EX).cast::<PROCESS_MEMORY_COUNTERS>(),
                ex.cb,
            ) == 0
            {
                CloseHandle(h);
                return Err(format!("GetProcessMemoryInfo({pid}) failed").into());
            }
            (ex.WorkingSetSize as u64, ex.PrivateUsage as u64)
        };
        let mut handles = 0u32;
        let _ = GetProcessHandleCount(h, &mut handles);
        let gdi_objects = GetGuiResources(h, GR_GDIOBJECTS);
        let user_objects = GetGuiResources(h, GR_USEROBJECTS);
        CloseHandle(h);
        Ok(ProcMetrics {
            private_ws_bytes: private_ws,
            commit_bytes: commit,
            handles,
            gdi_objects,
            user_objects,
        })
    }
}

/// Ordinary least-squares slope of `y` with respect to `x`.
pub fn linear_slope(points: &[(f64, f64)]) -> f64 {
    if points.len() < 2 {
        return 0.0;
    }
    let n = points.len() as f64;
    let sum_x: f64 = points.iter().map(|(x, _)| *x).sum();
    let sum_y: f64 = points.iter().map(|(_, y)| *y).sum();
    let mean_x = sum_x / n;
    let mean_y = sum_y / n;
    let mut num = 0.0;
    let mut den = 0.0;
    for &(x, y) in points {
        let dx = x - mean_x;
        num += dx * (y - mean_y);
        den += dx * dx;
    }
    if den.abs() < 1e-12 { 0.0 } else { num / den }
}

pub fn percentile(values: &[f64], p: f64) -> f64 {
    if values.is_empty() {
        return 0.0;
    }
    let mut sorted = values.to_vec();
    sorted.sort_by(|a, b| a.total_cmp(b));
    let rank = ((p / 100.0) * (sorted.len() as f64)).ceil() as usize;
    let idx = rank.saturating_sub(1).min(sorted.len() - 1);
    sorted[idx]
}

unsafe extern "system" fn cover_wnd_proc(hwnd: HWND, msg: u32, wp: WPARAM, lp: LPARAM) -> LRESULT {
    unsafe { DefWindowProcW(hwnd, msg, wp, lp) }
}

struct CoverWindow(HWND);
impl CoverWindow {
    fn open_maximized() -> Result<Self> {
        unsafe {
            let instance = GetModuleHandleW(null());
            let class_name = wide("TurboBenchCoverWindow");
            let wc = WNDCLASSW {
                lpfnWndProc: Some(cover_wnd_proc),
                hInstance: instance,
                lpszClassName: class_name.as_ptr(),
                ..Default::default()
            };
            let _ = RegisterClassW(&wc);
            let title = wide("TurboBench Cover");
            let hwnd = CreateWindowExW(
                WS_EX_TOPMOST,
                class_name.as_ptr(),
                title.as_ptr(),
                WS_OVERLAPPEDWINDOW | WS_VISIBLE | WS_MAXIMIZE,
                0,
                0,
                800,
                600,
                null_mut(),
                null_mut(),
                instance,
                null(),
            );
            if hwnd.is_null() {
                return Err("CreateWindowExW failed for CoverWindow".into());
            }
            ShowWindow(hwnd, SW_SHOWMAXIMIZED);
            SetForegroundWindow(hwnd);
            pump_messages_briefly();
            Ok(Self(hwnd))
        }
    }
}
impl Drop for CoverWindow {
    fn drop(&mut self) {
        unsafe {
            if IsWindow(self.0) != 0 {
                DestroyWindow(self.0);
                pump_messages_briefly();
            }
        }
    }
}

fn pump_messages_briefly() {
    unsafe {
        let mut msg: MSG = std::mem::zeroed();
        while PeekMessageW(&mut msg, null_mut(), 0, 0, PM_REMOVE) != 0 {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }
}

struct WindowSearch {
    pid: u32,
    title: String,
    found: Vec<HWND>,
}

unsafe extern "system" fn enum_top_windows(hwnd: HWND, lp: LPARAM) -> i32 {
    unsafe {
        let state = &mut *(lp as *mut WindowSearch);
        let mut pid = 0u32;
        GetWindowThreadProcessId(hwnd, &mut pid);
        if pid == state.pid {
            let mut buf = [0u16; 128];
            let len = GetWindowTextW(hwnd, buf.as_mut_ptr(), buf.len() as i32) as usize;
            let text = String::from_utf16_lossy(&buf[..len]);
            if text == state.title {
                state.found.push(hwnd);
            }
        }
        1
    }
}

unsafe extern "system" fn enum_child_windows(hwnd: HWND, lp: LPARAM) -> i32 {
    unsafe {
        let state = &mut *(lp as *mut WindowSearch);
        let mut pid = 0u32;
        GetWindowThreadProcessId(hwnd, &mut pid);
        if pid == state.pid {
            let mut buf = [0u16; 128];
            let len = GetWindowTextW(hwnd, buf.as_mut_ptr(), buf.len() as i32) as usize;
            let text = String::from_utf16_lossy(&buf[..len]);
            if text == state.title {
                state.found.push(hwnd);
            }
        }
        1
    }
}

fn find_daemon_control_hwnd(pid: u32) -> Option<HWND> {
    let mut search = WindowSearch {
        pid,
        title: "Turbo control".to_owned(),
        found: Vec::new(),
    };
    unsafe {
        EnumWindows(
            Some(enum_top_windows),
            std::ptr::from_mut(&mut search) as LPARAM,
        );
    }
    search.found.into_iter().next()
}

fn count_daemon_render_hwnds(pid: u32) -> usize {
    let mut search = WindowSearch {
        pid,
        title: "Turbo video".to_owned(),
        found: Vec::new(),
    };
    unsafe {
        let prog = FindWindowW(wide("Progman").as_ptr(), null());
        if !prog.is_null() {
            EnumChildWindows(
                prog,
                Some(enum_child_windows),
                std::ptr::from_mut(&mut search) as LPARAM,
            );
        }
        EnumWindows(
            Some(enum_top_windows),
            std::ptr::from_mut(&mut search) as LPARAM,
        );
    }
    search.found.len()
}

fn write_output(out_path: Option<PathBuf>, value: &Value) -> Result<()> {
    let text = serde_json::to_string_pretty(value)?;
    if let Some(p) = out_path {
        if let Some(parent) = p.parent() {
            if !parent.as_os_str().is_empty() {
                fs::create_dir_all(parent)?;
            }
        }
        fs::write(&p, &text)?;
    }
    println!("{text}");
    Ok(())
}

fn cmd_pause_latency(args: &[String]) -> Result<bool> {
    let pipe = arg_value(args, "--pipe").ok_or("missing --pipe")?;
    let trials: usize = arg_value(args, "--trials")
        .and_then(|s| s.parse().ok())
        .unwrap_or(5);
    let cover_secs: u64 = arg_value(args, "--cover-secs")
        .and_then(|s| s.parse().ok())
        .unwrap_or(3);
    let out = arg_value(args, "--out").map(PathBuf::from);

    if send_ipc(&pipe, "pause-mode Maximized")? != "success" {
        return Err("failed to set pause-mode Maximized".into());
    }
    // Wait out any 3-second post-start/swap grace period so watchdog responds immediately.
    thread::sleep(Duration::from_millis(3200));

    let mut trial_rows = Vec::with_capacity(trials);
    let mut wall_latencies = Vec::with_capacity(trials);
    let mut daemon_latencies = Vec::with_capacity(trials);
    let mut all_zero_fps = true;
    let mut all_zero_decode = true;
    let mut all_resumed = true;

    for trial in 1..=trials {
        // Confirm steady playing before covering.
        let before = query_telemetry(&pipe)?;
        let initially_paused = before["paused"].as_bool().unwrap_or(true);
        if initially_paused {
            return Err(format!(
                "daemon already paused before trial {trial} (reasons={}); uncover desktop before running pause-latency",
                before["pause_reasons"]
            )
            .into());
        }
        let start_presented = before["presented"].as_u64().unwrap_or(0);
        let play_deadline = Instant::now() + Duration::from_secs(2);
        let mut playing_confirmed = false;
        while Instant::now() < play_deadline {
            let t = query_telemetry(&pipe)?;
            if t["presented"].as_u64().unwrap_or(0) > start_presented {
                playing_confirmed = true;
                break;
            }
            thread::sleep(Duration::from_millis(25));
        }
        if !playing_confirmed {
            return Err(format!("daemon did not present frames before trial {trial}").into());
        }

        let t0 = Instant::now();
        let cover = CoverWindow::open_maximized()?;
        let mut paused_at = None;
        let mut pause_snap = Value::Null;
        while t0.elapsed() < Duration::from_secs(2) {
            pump_messages_briefly();
            let snap = query_telemetry(&pipe)?;
            if snap["paused"].as_bool() == Some(true) {
                paused_at = Some(t0.elapsed().as_secs_f64() * 1000.0);
                pause_snap = snap;
                break;
            }
            thread::sleep(Duration::from_millis(2));
        }
        let wall_ms = paused_at.ok_or_else(|| format!("trial {trial} did not pause within 2s"))?;
        let daemon_us = pause_snap["last_pause_latency_us"].as_u64().unwrap_or(0);
        let presented_at_pause = pause_snap["presented"].as_u64().unwrap_or(0);
        let position_at_pause = pause_snap["position"].as_i64().unwrap_or(0);

        // Hold covered window for `cover_secs` and confirm 0 FPS & 0 decode advancement.
        let hold_end = Instant::now() + Duration::from_secs(cover_secs);
        while Instant::now() < hold_end {
            pump_messages_briefly();
            thread::sleep(Duration::from_millis(25));
        }
        let held_snap = query_telemetry(&pipe)?;
        let presented_delta = held_snap["presented"]
            .as_u64()
            .unwrap_or(0)
            .saturating_sub(presented_at_pause);
        let position_delta = held_snap["position"]
            .as_i64()
            .unwrap_or(0)
            .saturating_sub(position_at_pause);
        let stayed_paused = held_snap["paused"].as_bool() == Some(true);

        drop(cover);

        // Wait for automatic resume after cover closes.
        let resume_start = Instant::now();
        let mut resumed = false;
        let mut resume_ms = 0.0;
        let base_pres = held_snap["presented"].as_u64().unwrap_or(0);
        while resume_start.elapsed() < Duration::from_secs(3) {
            let snap = query_telemetry(&pipe)?;
            if snap["paused"].as_bool() == Some(false)
                && snap["presented"].as_u64().unwrap_or(0) >= base_pres + 2
            {
                resumed = true;
                resume_ms = resume_start.elapsed().as_secs_f64() * 1000.0;
                break;
            }
            thread::sleep(Duration::from_millis(15));
        }

        all_zero_fps &= stayed_paused && presented_delta == 0;
        all_zero_decode &= stayed_paused && position_delta == 0;
        all_resumed &= resumed;
        wall_latencies.push(wall_ms);
        daemon_latencies.push(daemon_us as f64 / 1000.0);

        trial_rows.push(json!({
            "trial": trial,
            "wall_latency_ms": (wall_ms * 100.0).round() / 100.0,
            "daemon_event_latency_ms": ((daemon_us as f64 / 1000.0) * 100.0).round() / 100.0,
            "decision": pause_snap["last_decision"],
            "stayed_paused": stayed_paused,
            "covered_presented_delta": presented_delta,
            "covered_position_delta": position_delta,
            "resumed": resumed,
            "resume_ms": (resume_ms * 100.0).round() / 100.0,
        }));
        thread::sleep(Duration::from_millis(300));
    }

    let max_wall_ms = wall_latencies.iter().copied().fold(0.0_f64, f64::max);
    let pass = max_wall_ms < 250.0 && all_zero_fps && all_zero_decode && all_resumed;
    let summary = json!({
        "suite": "pause-latency",
        "pass": pass,
        "trials": trial_rows,
        "wall_latency_ms_median": (percentile(&wall_latencies, 50.0) * 100.0).round() / 100.0,
        "wall_latency_ms_max": (max_wall_ms * 100.0).round() / 100.0,
        "daemon_latency_ms_median": (percentile(&daemon_latencies, 50.0) * 100.0).round() / 100.0,
        "all_zero_fps": all_zero_fps,
        "all_zero_decode": all_zero_decode,
        "all_resumed": all_resumed,
    });
    write_output(out, &summary)?;
    Ok(pass)
}

fn cmd_explorer_recovery(args: &[String]) -> Result<bool> {
    let pipe = arg_value(args, "--pipe").ok_or("missing --pipe")?;
    let daemon_pid: u32 = arg_value(args, "--daemon-pid")
        .ok_or("missing --daemon-pid")?
        .parse()?;
    let trials: usize = arg_value(args, "--trials")
        .and_then(|s| s.parse().ok())
        .unwrap_or(3);
    let out = arg_value(args, "--out").map(PathBuf::from);

    let _ = send_ipc(&pipe, "pause-mode None")?;
    let task_msg = unsafe { RegisterWindowMessageW(wide("TaskbarCreated").as_ptr()) };
    if task_msg == 0 {
        return Err("RegisterWindowMessageW(TaskbarCreated) failed".into());
    }

    let mut rows = Vec::with_capacity(trials);
    let mut all_ok = true;

    for trial in 1..=trials {
        let before = query_telemetry(&pipe)?;
        let rec_before = before["recoveries"].as_u64().unwrap_or(0);
        let expected_monitors = before["monitors"].as_u64().unwrap_or(1) as usize;
        let control =
            find_daemon_control_hwnd(daemon_pid).ok_or("could not locate daemon control HWND")?;

        let t0 = Instant::now();
        unsafe {
            PostMessageW(control, task_msg, 0, 0);
        }

        let mut recovered_ms = None;
        let mut post_snap = Value::Null;
        while t0.elapsed() < Duration::from_secs(6) {
            if let Ok(snap) = query_telemetry(&pipe) {
                if snap["recoveries"].as_u64().unwrap_or(0) > rec_before {
                    recovered_ms = Some(t0.elapsed().as_secs_f64() * 1000.0);
                    post_snap = snap;
                    break;
                }
            }
            thread::sleep(Duration::from_millis(25));
        }
        let rec_ms = recovered_ms.ok_or_else(|| format!("trial {trial} did not recover"))?;
        let base_pres = post_snap["presented"].as_u64().unwrap_or(0);
        let adv_deadline = Instant::now() + Duration::from_secs(3);
        let mut advancing = false;
        while Instant::now() < adv_deadline {
            if let Ok(snap) = query_telemetry(&pipe) {
                if snap["presented"].as_u64().unwrap_or(0) >= base_pres + 3 {
                    advancing = true;
                    break;
                }
            }
            thread::sleep(Duration::from_millis(25));
        }
        let render_hwnds = count_daemon_render_hwnds(daemon_pid);
        let no_orphans = render_hwnds == expected_monitors;
        all_ok &= advancing && no_orphans;
        rows.push(json!({
            "trial": trial,
            "recovery_ms": (rec_ms * 100.0).round() / 100.0,
            "recoveries_total": post_snap["recoveries"],
            "advancing_after_recovery": advancing,
            "render_hwnd_count": render_hwnds,
            "expected_monitors": expected_monitors,
            "no_orphan_hwnds": no_orphans,
        }));
        thread::sleep(Duration::from_millis(250));
    }

    let summary = json!({
        "suite": "explorer-recovery",
        "pass": all_ok,
        "trials": rows,
    });
    write_output(out, &summary)?;
    Ok(all_ok)
}

fn wait_swap_ready(pipe: &str, index: usize) -> Result<f64> {
    let t0 = Instant::now();
    let reply = send_ipc(pipe, &format!("swap {index}"))?;
    if reply != "success" {
        return Err(format!("swap {index} returned: {reply}").into());
    }
    let expected = format!("ready {index}");
    while t0.elapsed() < Duration::from_secs(10) {
        if send_ipc(pipe, &format!("is-ready {index}"))? == expected {
            return Ok(t0.elapsed().as_secs_f64() * 1000.0);
        }
        thread::sleep(Duration::from_millis(10));
    }
    Err(format!("swap {index} readiness timed out").into())
}

fn cmd_swap_stress(args: &[String]) -> Result<bool> {
    let pipe = arg_value(args, "--pipe").ok_or("missing --pipe")?;
    let daemon_pid: u32 = arg_value(args, "--daemon-pid")
        .ok_or("missing --daemon-pid")?
        .parse()?;
    let supervisor_pid: u32 = arg_value(args, "--supervisor-pid")
        .ok_or("missing --supervisor-pid")?
        .parse()?;
    let count: usize = arg_value(args, "--count")
        .ok_or("missing --count")?
        .parse()?;
    let swaps: usize = arg_value(args, "--swaps")
        .and_then(|s| s.parse().ok())
        .unwrap_or(1000);
    let sample_every: usize = arg_value(args, "--sample-every")
        .and_then(|s| s.parse().ok())
        .unwrap_or(50);
    let warmup: usize = arg_value(args, "--warmup")
        .and_then(|s| s.parse().ok())
        .unwrap_or(100);
    let out = arg_value(args, "--out").map(PathBuf::from);

    if send_ipc(&pipe, "pause-mode None")? != "success" {
        return Err("failed to set pause-mode None".into());
    }

    let mut samples = Vec::new();
    let mut swap_latencies = Vec::with_capacity(swaps);
    let mut ws_pts = Vec::new();
    let mut commit_pts = Vec::new();
    let mut handle_pts = Vec::new();
    let mut gui_pts = Vec::new();
    let mut vram_pts = Vec::new();
    let mut max_supervisor_ws = 0u64;

    let started = Instant::now();
    for swap_num in 1..=swaps {
        let idx = ((swap_num - 1) % count) + 1;
        let ms = wait_swap_ready(&pipe, idx)?;
        swap_latencies.push(ms);

        if swap_num == 1 || swap_num % sample_every == 0 || swap_num == swaps {
            let daemon = sample_process(daemon_pid)?;
            let supervisor = sample_process(supervisor_pid)?;
            let tel = query_telemetry(&pipe)?;
            let vram_local = tel["vram_local_bytes"].as_u64().unwrap_or(0);
            let vram_shared = tel["vram_shared_bytes"].as_u64().unwrap_or(0);
            let vram_total_mib = (vram_local + vram_shared) as f64 / (1024.0 * 1024.0);
            let ws_mib = daemon.private_ws_bytes as f64 / (1024.0 * 1024.0);
            let commit_mib = daemon.commit_bytes as f64 / (1024.0 * 1024.0);
            let sup_ws_mib = supervisor.private_ws_bytes as f64 / (1024.0 * 1024.0);
            max_supervisor_ws = max_supervisor_ws.max(supervisor.private_ws_bytes);

            if swap_num >= warmup {
                let x = swap_num as f64 / 100.0; // slopes expressed per 100 swaps
                ws_pts.push((x, ws_mib));
                commit_pts.push((x, commit_mib));
                handle_pts.push((x, daemon.handles as f64));
                gui_pts.push((x, (daemon.gdi_objects + daemon.user_objects) as f64));
                vram_pts.push((x, vram_total_mib));
            }
            samples.push(json!({
                "swap": swap_num,
                "index": idx,
                "swap_ms": (ms * 100.0).round() / 100.0,
                "daemon_private_ws_mib": (ws_mib * 100.0).round() / 100.0,
                "daemon_commit_mib": (commit_mib * 100.0).round() / 100.0,
                "daemon_handles": daemon.handles,
                "daemon_gdi": daemon.gdi_objects,
                "daemon_user": daemon.user_objects,
                "vram_local_mib": ((vram_local as f64 / (1024.0 * 1024.0)) * 100.0).round() / 100.0,
                "vram_shared_mib": ((vram_shared as f64 / (1024.0 * 1024.0)) * 100.0).round() / 100.0,
                "supervisor_private_ws_mib": (sup_ws_mib * 1000.0).round() / 1000.0,
            }));
            eprintln!(
                "swap {swap_num}/{swaps}: ws={ws_mib:.1}MiB commit={commit_mib:.1}MiB handles={} gui={} vram={vram_total_mib:.1}MiB sup={sup_ws_mib:.2}MiB",
                daemon.handles,
                daemon.gdi_objects + daemon.user_objects
            );
        }
    }

    let slope_ws_per_100 = linear_slope(&ws_pts);
    let slope_commit_per_100 = linear_slope(&commit_pts);
    let slope_handles_per_100 = linear_slope(&handle_pts);
    let slope_gui_per_100 = linear_slope(&gui_pts);
    let slope_vram_per_100 = linear_slope(&vram_pts);
    let max_sup_mib = max_supervisor_ws as f64 / (1024.0 * 1024.0);

    // Flat post-warmup growth thresholds (per 100 swaps).
    let pass = slope_commit_per_100 < 5.0
        && slope_handles_per_100 < 5.0
        && slope_gui_per_100 < 2.0
        && slope_vram_per_100 < 5.0
        && max_sup_mib <= 2.0;

    let summary = json!({
        "suite": "swap-stress",
        "pass": pass,
        "swaps_completed": swaps,
        "elapsed_secs": (started.elapsed().as_secs_f64() * 10.0).round() / 10.0,
        "swap_ms_median": (percentile(&swap_latencies, 50.0) * 100.0).round() / 100.0,
        "swap_ms_p95": (percentile(&swap_latencies, 95.0) * 100.0).round() / 100.0,
        "warmup_swaps": warmup,
        "slopes_per_100_swaps": {
            "private_ws_mib": (slope_ws_per_100 * 1000.0).round() / 1000.0,
            "commit_mib": (slope_commit_per_100 * 1000.0).round() / 1000.0,
            "handles": (slope_handles_per_100 * 1000.0).round() / 1000.0,
            "gui_objects": (slope_gui_per_100 * 1000.0).round() / 1000.0,
            "vram_total_mib": (slope_vram_per_100 * 1000.0).round() / 1000.0,
        },
        "supervisor_max_private_ws_mib": (max_sup_mib * 1000.0).round() / 1000.0,
        "samples": samples,
    });
    write_output(out, &summary)?;
    Ok(pass)
}

fn cmd_soak(args: &[String]) -> Result<bool> {
    let pipe = arg_value(args, "--pipe").ok_or("missing --pipe")?;
    let daemon_pid: u32 = arg_value(args, "--daemon-pid")
        .ok_or("missing --daemon-pid")?
        .parse()?;
    let supervisor_pid: u32 = arg_value(args, "--supervisor-pid")
        .ok_or("missing --supervisor-pid")?
        .parse()?;
    let count: usize = arg_value(args, "--count")
        .ok_or("missing --count")?
        .parse()?;
    let duration_secs: u64 = arg_value(args, "--duration-secs")
        .and_then(|s| s.parse().ok())
        .unwrap_or(86400);
    let interval_secs: u64 = arg_value(args, "--sample-every-secs")
        .and_then(|s| s.parse().ok())
        .unwrap_or(60);
    let out = arg_value(args, "--out").map(PathBuf::from);

    let task_msg = unsafe { RegisterWindowMessageW(wide("TaskbarCreated").as_ptr()) };
    let started = Instant::now();
    let deadline = started + Duration::from_secs(duration_secs);
    let mut cycle = 0usize;
    let mut samples = Vec::new();
    let mut ok = true;

    while Instant::now() < deadline {
        cycle += 1;
        let idx = ((cycle - 1) % count) + 1;
        let _ = send_ipc(&pipe, "pause-mode None")?;
        let _ = wait_swap_ready(&pipe, idx)?;
        let arr = if cycle % 2 == 0 { "span" } else { "duplicate" };
        let _ = send_ipc(&pipe, &format!("arrangement {arr}"))?;
        let _ = send_ipc(&pipe, "volume 40")?;
        if cycle % 3 == 0 {
            if let Some(ctrl) = find_daemon_control_hwnd(daemon_pid) {
                unsafe {
                    PostMessageW(ctrl, task_msg, 0, 0);
                }
                thread::sleep(Duration::from_millis(600));
            }
        }
        let daemon = sample_process(daemon_pid)?;
        let supervisor = sample_process(supervisor_pid)?;
        let tel = query_telemetry(&pipe)?;
        let hwnds = count_daemon_render_hwnds(daemon_pid);
        let expected_monitors = tel["monitors"].as_u64().unwrap_or(1) as usize;
        if hwnds != expected_monitors || supervisor.private_ws_bytes > 2 * 1024 * 1024 {
            ok = false;
        }
        samples.push(json!({
            "cycle": cycle,
            "elapsed_secs": started.elapsed().as_secs(),
            "daemon_private_ws_mib": ((daemon.private_ws_bytes as f64 / (1024.0 * 1024.0)) * 100.0).round() / 100.0,
            "daemon_commit_mib": ((daemon.commit_bytes as f64 / (1024.0 * 1024.0)) * 100.0).round() / 100.0,
            "daemon_handles": daemon.handles,
            "vram_local_mib": ((tel["vram_local_bytes"].as_u64().unwrap_or(0) as f64 / (1024.0 * 1024.0)) * 100.0).round() / 100.0,
            "vram_shared_mib": ((tel["vram_shared_bytes"].as_u64().unwrap_or(0) as f64 / (1024.0 * 1024.0)) * 100.0).round() / 100.0,
            "supervisor_private_ws_mib": ((supervisor.private_ws_bytes as f64 / (1024.0 * 1024.0)) * 1000.0).round() / 1000.0,
            "recoveries": tel["recoveries"],
            "render_hwnds": hwnds,
        }));
        let remaining = deadline.saturating_duration_since(Instant::now());
        if remaining.is_zero() {
            break;
        }
        thread::sleep(remaining.min(Duration::from_secs(interval_secs)));
    }

    let summary = json!({
        "suite": "soak",
        "pass": ok,
        "duration_secs_target": duration_secs,
        "elapsed_secs": started.elapsed().as_secs(),
        "cycles": cycle,
        "samples": samples,
    });
    write_output(out, &summary)?;
    Ok(ok)
}

fn main() {
    let args: Vec<String> = env::args().collect();
    let sub = args.get(1).map(String::as_str).unwrap_or("");
    let res = match sub {
        "pause-latency" => cmd_pause_latency(&args[2..]),
        "explorer-recovery" => cmd_explorer_recovery(&args[2..]),
        "swap-stress" => cmd_swap_stress(&args[2..]),
        "soak" => cmd_soak(&args[2..]),
        _ => {
            eprintln!(
                "Usage: turbo-bench <pause-latency|explorer-recovery|swap-stress|soak> [options]"
            );
            std::process::exit(2);
        }
    };
    match res {
        Ok(true) => std::process::exit(0),
        Ok(false) => std::process::exit(1),
        Err(e) => {
            eprintln!("turbo-bench error: {e}");
            std::process::exit(1);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn linear_slope_detects_flat_and_growing_series() {
        let flat = [(1.0, 100.0), (2.0, 100.5), (3.0, 99.8), (4.0, 100.1)];
        assert!(linear_slope(&flat).abs() < 0.2);

        let leak = [(1.0, 100.0), (2.0, 110.0), (3.0, 120.0), (4.0, 130.0)];
        assert!((linear_slope(&leak) - 10.0).abs() < 1e-6);
    }

    #[test]
    fn percentile_uses_nearest_rank() {
        let vals = [10.0, 40.0, 20.0, 50.0, 30.0];
        assert_eq!(percentile(&vals, 50.0), 30.0);
        assert_eq!(percentile(&vals, 95.0), 50.0);
        assert_eq!(percentile(&[], 50.0), 0.0);
    }
}
