mod preload;
use preload::{Command, Ready, Slot};
use std::{
    env,
    path::PathBuf,
    time::{Duration, Instant},
};
use std::{
    io::BufRead,
    sync::{Arc, Mutex, mpsc::TryRecvError},
    thread,
};
use turbo_render::{Gpu, Layout, Processor};
use turbo_telemetry::Clock;
use turbo_win::Host;
use windows::Win32::Graphics::Dxgi::*;

const USAGE: &str = "turbo-player <local-file> [--loops 1..100] [--layout fill|fit|stretch] [--gpu auto|integrated|LUID] [--trace] [--next file] [--fade-ms 300..1000] [--software] [--listen] [--simulate-loss frame] [--simulate-pressure]";
type Result<T> = std::result::Result<T, Box<dyn std::error::Error>>;

fn main() -> Result<()> {
    let mut args = env::args_os().skip(1);
    let path = PathBuf::from(args.next().ok_or(USAGE)?);
    if path.as_os_str() == "--internal-remux" {
        let input = PathBuf::from(args.next().ok_or(USAGE)?);
        let output = PathBuf::from(args.next().ok_or(USAGE)?);
        turbo_media::remux(&input, &output)?;
        return Ok(());
    }
    if path.as_os_str() == "--help" {
        println!("{USAGE}");
        return Ok(());
    }

    let mut options = Options {
        layout: Layout::Fill,
        gpu: "auto".into(),
        trace: false,
        software: false,
        fade: 0,
        pressure: false,
        live: None,
    };
    let mut state = State {
        path,
        position: 0,
        passes: 1,
        next: None,
        loss: None,
    };
    while let Some(arg) = args.next() {
        let mut value = || args.next().and_then(|a| a.into_string().ok()).ok_or(USAGE);
        match arg.to_str() {
            Some("--loops") => state.passes = value()?.parse()?,
            Some("--layout") => {
                options.layout = match value()?.as_str() {
                    "fill" => Layout::Fill,
                    "fit" => Layout::Fit,
                    "stretch" => Layout::Stretch,
                    _ => return Err(USAGE.into()),
                }
            }
            Some("--gpu") => options.gpu = value()?,
            Some("--next") => state.next = Some(PathBuf::from(args.next().ok_or(USAGE)?)),
            Some("--trace") => options.trace = true,
            Some("--software") => options.software = true,
            Some("--fade-ms") => {
                options.fade = value()?.parse()?;
                if !(300..=1000).contains(&options.fade) {
                    return Err(USAGE.into());
                }
            }
            Some("--simulate-loss") => state.loss = Some(value()?.parse()?),
            Some("--simulate-pressure") => options.pressure = true,
            Some("--listen") => options.live = Some(Arc::new(Mutex::new(None))),
            _ => return Err(USAGE.into()),
        }
    }
    if !(1..=100).contains(&state.passes) {
        return Err(USAGE.into());
    }
    if let Some(mailbox) = options.live.clone() {
        thread::spawn(move || {
            for line in std::io::stdin()
                .lock()
                .lines()
                .map_while(std::io::Result::ok)
            {
                if !line.is_empty() {
                    *mailbox.lock().unwrap() = Some(PathBuf::from(line));
                }
            }
        });
    }
    for delay in [0, 100, 250, 500, 1000] {
        if delay > 0 {
            thread::sleep(Duration::from_millis(delay));
        }
        match session(&options, &mut state) {
            Ok(()) => return Ok(()),
            Err(e)
                if delay < 1000 && (turbo_win::rebuild_requested() || device_error(e.as_ref())) =>
            {
                eprintln!("rebuild position={} reason={e}", state.position);
            }
            Err(e) => return Err(e),
        }
    }
    Err("Recovery attempts exhausted".into())
}
fn device_error(e: &(dyn std::error::Error + 'static)) -> bool {
    e.downcast_ref::<windows::core::Error>().is_some_and(|err| {
        matches!(
            err.code(),
            DXGI_ERROR_DEVICE_REMOVED
                | DXGI_ERROR_DEVICE_RESET
                | DXGI_ERROR_DEVICE_HUNG
                | DXGI_ERROR_DRIVER_INTERNAL_ERROR
        )
    })
}
struct Options {
    layout: Layout,
    gpu: String,
    software: bool,
    trace: bool,
    fade: u32,
    pressure: bool,
    live: Option<Arc<Mutex<Option<PathBuf>>>>,
}
struct State {
    path: PathBuf,
    passes: u32,
    position: i64,
    next: Option<PathBuf>,
    loss: Option<u64>,
}
fn wait(host: &Host, until: Instant) -> Result<()> {
    if !host.wait_until(until) {
        return Err("Desktop session interrupted".into());
    }
    Ok(())
}
fn receive(slot: &Slot, host: &Host, gpu: &Gpu) -> Result<Option<Ready>> {
    loop {
        match slot.frames.recv_timeout(Duration::from_millis(20)) {
            Ok(r) => {
                if r.is_err() {
                    unsafe {
                        gpu.device.GetDeviceRemovedReason()?;
                    }
                }
                return Ok(r?);
            }
            Err(std::sync::mpsc::RecvTimeoutError::Timeout) => wait(host, Instant::now())?,
            Err(_) => return Err("Reader exited unexpectedly".into()),
        }
    }
}
fn session(opt: &Options, state: &mut State) -> Result<()> {
    let launch = Instant::now();
    let _runtime = turbo_media::Runtime::start()?;
    let host = Host::new()?;
    let gpu = Gpu::open(&host, &opt.gpu)?;
    let workers = [
        preload::Worker::start(gpu.device.clone(), opt.software),
        preload::Worker::start(gpu.device.clone(), opt.software),
    ];
    let open = |index: usize, path, position| workers[index].open(index, path, position);
    let mut current = open(0, state.path.clone(), state.position)?;
    let mut frame = receive(&current, &host, &gpu)?.ok_or("No frames")?;
    let mut processor = Processor::new(&gpu, &host, frame.size, frame.rate, opt.layout)?;
    let mut pending: Option<Slot> = None;
    let mut live_request = false;
    let mut first_source = true;
    let mut first_visible = true;
    let mut total = 0;
    'source: loop {
        let mut clock = Clock::default();
        let origin = Instant::now();
        let mut pass = 1;
        let mut shown = 0;
        let mut decoded = 0;
        let mut dropped = 0;
        let mut first = true;
        let mut next_frame = Some(frame);
        let mut last = None;
        let mut end = 0;
        let mut last_duration = 0;
        loop {
            if let Some(f) = next_frame.take() {
                decoded += 1;
                let ticks = clock.deadline(f.pts);
                let at = origin + Duration::from_nanos(ticks.saturating_mul(100));
                if at.saturating_duration_since(Instant::now()) > Duration::from_secs(10) {
                    return Err("Unsupported timestamp gap".into());
                }
                wait(&host, at)?;
                last_duration = if f.duration > 0 {
                    f.duration as u64
                } else {
                    10_000_000 * f.rate.Denominator as u64 / f.rate.Numerator as u64
                };
                if last_duration == 0 || last_duration > 100_000_000 {
                    return Err("Invalid frame duration".into());
                }
                end = ticks.saturating_add(last_duration);
                if !first && at.elapsed() > Duration::from_nanos(last_duration * 100) {
                    dropped += 1;
                    current.request(Command::Skipped)?;
                } else {
                    if first_source || shown != 0 {
                        processor.present(&f.texture, f.slice)?;
                    }
                    current.request(Command::Presented)?;
                    shown += 1;
                    total += 1;
                    first = false;
                    state.position = f.pts.max(0);
                    if first_visible {
                        host.reveal()?;
                        eprintln!("first_present_ms={}", launch.elapsed().as_millis());
                        first_visible = false;
                        pending = state
                            .next
                            .clone()
                            .map(|path| open(1 - current.index, path, 0))
                            .transpose()?;
                    }
                    if opt.trace {
                        println!(
                            "frame,{pass},{},{ticks},{},{},{}",
                            f.pts,
                            origin.elapsed().as_micros(),
                            f.slice,
                            processor.count()?
                        );
                    }
                    last = Some(f);
                    if state.loss == Some(total) {
                        state.loss = None;
                        return Err(windows::core::Error::from(DXGI_ERROR_DEVICE_RESET).into());
                    }
                }
                next_frame = receive(&current, &host, &gpu)?;
            }
            let eof = next_frame.is_none();
            if eof && first {
                return Err("Empty pass".into());
            }
            let deadline = origin + Duration::from_nanos(end.saturating_mul(100));
            loop {
                if let Some(path) = opt.live.as_ref().and_then(|q| q.lock().unwrap().take()) {
                    if pending.take().is_some() {
                        eprintln!("preload_cancelled");
                    }
                    state.next = Some(path.clone());
                    pending = Some(open(1 - current.index, path, 0)?);
                    live_request = true;
                }
                let final_pass = eof && state.passes == 1;
                if (live_request || (final_pass && Instant::now() >= deadline)) && pending.is_some()
                {
                    let incoming = pending.as_ref().unwrap();
                    let ready = match incoming.frames.try_recv() {
                        Ok(Ok(Some(f))) => Some(Ok(f)),
                        Ok(Err(e)) => Some(Err(e)),
                        Err(TryRecvError::Empty) if !final_pass || Instant::now() < deadline => {
                            None
                        }
                        _ => Some(Err("no frame ready".to_owned())),
                    };
                    if let Some(result) = ready {
                        let result = result.and_then(|f| {
                            processor
                                .replacement(&gpu, &host, f.size, f.rate, opt.layout)
                                .map(|p| (f, p))
                                .map_err(|e| e.to_string())
                        });
                        match result {
                            Err(e) => {
                                unsafe {
                                    gpu.device.GetDeviceRemovedReason()?;
                                }
                                eprintln!("preload_failed={e} continuing=current");
                                pending = None;
                                state.next = None;
                                live_request = false;
                                if final_pass {
                                    state.passes += 1;
                                }
                            }
                            Ok((incoming_frame, replacement)) => {
                                if eof && !live_request {
                                    wait(&host, deadline)?;
                                }
                                summary(
                                    first_source,
                                    pass,
                                    origin,
                                    decoded,
                                    shown,
                                    dropped,
                                    processor.count()?,
                                );
                                let old = last.as_ref().ok_or("No visible source")?;
                                if opt.fade > 0 && !opt.pressure && gpu.fade_budget(&host) {
                                    if let Err(e) = replacement.fade(
                                        &gpu,
                                        &host,
                                        (&processor, &old.texture, old.slice),
                                        (&incoming_frame.texture, incoming_frame.slice),
                                        opt.fade,
                                        || {
                                            opt.live
                                                .as_ref()
                                                .is_some_and(|q| q.lock().unwrap().is_some())
                                        },
                                    ) {
                                        if device_error(&e)
                                            || e.code() == windows::Win32::Foundation::E_ABORT
                                        {
                                            return Err(e.into());
                                        }
                                        eprintln!("fade_unavailable={e} fallback=cut");
                                    }
                                }
                                if opt
                                    .live
                                    .as_ref()
                                    .is_some_and(|q| q.lock().unwrap().is_some())
                                {
                                    eprintln!("preload_superseded");
                                    processor.present(&old.texture, old.slice)?;
                                    continue;
                                }
                                replacement
                                    .present(&incoming_frame.texture, incoming_frame.slice)?;
                                let new = pending.take().unwrap();
                                eprintln!("cut=ready size={:?}", incoming_frame.size);
                                processor = replacement;
                                frame = incoming_frame;
                                current = new;
                                state.path = current.path.clone();
                                state.position = 0;
                                state.passes = 1;
                                state.next = None;
                                first_source = false;
                                live_request = false;
                                continue 'source;
                            }
                        }
                    }
                }
                if !eof || state.passes > 1 || Instant::now() >= deadline {
                    break;
                }
                let tick = if opt.live.is_some() {
                    deadline.min(Instant::now() + Duration::from_millis(25))
                } else {
                    deadline
                };
                wait(&host, tick)?;
            }
            if eof {
                eprintln!("pass={pass} decoded={decoded} presented={shown} dropped={dropped}");
                if state.passes == 1 {
                    summary(
                        first_source,
                        pass,
                        origin,
                        decoded,
                        shown,
                        dropped,
                        processor.count()?,
                    );
                    return Ok(());
                }
                state.passes -= 1;
                state.position = 0;
                current.request(Command::Rewind)?;
                clock.rewind(last_duration);
                pass += 1;
                first = true;
                next_frame = receive(&current, &host, &gpu)?;
            }
        }
    }
}
fn summary(
    initial: bool,
    pass: u32,
    origin: Instant,
    decoded: u64,
    shown: u64,
    dropped: u64,
    dxgi: u32,
) {
    let elapsed = origin.elapsed().as_secs_f64();
    if initial {
        println!(
            "loops={pass} seconds={elapsed:.3} decoded={decoded} presented={shown} dxgi={dxgi} dropped={dropped} fps={:.3}",
            shown as f64 / elapsed
        );
    } else {
        eprintln!("next_presented={shown} total_dxgi={dxgi}");
    }
}
