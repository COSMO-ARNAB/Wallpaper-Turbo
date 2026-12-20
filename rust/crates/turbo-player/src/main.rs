use std::{
    env,
    path::PathBuf,
    time::{Duration, Instant},
};
use turbo_media::{Movie, Runtime};
use turbo_render::{Gpu, Layout, Processor};
use turbo_telemetry::Clock;
use turbo_win::Host;

const USAGE: &str = "turbo-player <local.mp4> [--loops 1..100] [--layout fill|fit|stretch] [--gpu auto|integrated|LUID] [--trace]";
type Result<T> = std::result::Result<T, Box<dyn std::error::Error>>;

fn main() -> Result<()> {
    let launch = Instant::now();
    let mut args = env::args_os().skip(1);
    let path = PathBuf::from(args.next().ok_or(USAGE)?);
    if path.as_os_str() == "--help" {
        println!("{USAGE}");
        return Ok(());
    }
    if !path.is_file()
        || !path
            .extension()
            .is_some_and(|ext| ext.eq_ignore_ascii_case("mp4"))
    {
        return Err(USAGE.into());
    }
    let mut loops = 1u32;
    let mut layout = Layout::Fill;
    let mut gpu_name = "auto".to_owned();
    let mut trace = false;
    while let Some(arg) = args.next() {
        let mut value = || args.next().and_then(|v| v.into_string().ok()).ok_or(USAGE);
        match arg.to_str() {
            Some("--loops") => loops = value()?.parse()?,
            Some("--layout") => {
                layout = match value()?.as_str() {
                    "fill" => Layout::Fill,
                    "fit" => Layout::Fit,
                    "stretch" => Layout::Stretch,
                    _ => return Err(USAGE.into()),
                }
            }
            Some("--gpu") => gpu_name = value()?,
            Some("--trace") => trace = true,
            _ => return Err(USAGE.into()),
        }
    }
    if !(1..=100).contains(&loops) {
        return Err(USAGE.into());
    }
    let rt = Runtime::start()?;
    let host = Host::new()?;
    let gpu = Gpu::open(&host, &gpu_name)?;
    let mut movie = Movie::open(&rt, &gpu, &path)?;
    let vp = Processor::new(&gpu, &host, movie.size, movie.rate, layout)?;
    let nominal = 10_000_000 * movie.rate.Denominator as u64 / movie.rate.Numerator as u64;
    let mut clock = Clock::default();
    let mut start = None;
    let mut shown = 0u64;
    let mut dropped = 0u64;
    let mut decoded = 0u64;
    let mut last_duration = nominal;
    let mut end = 0;
    for pass in 1..=loops {
        let mut first = true;
        while let Some(frame) = movie.read()? {
            decoded += 1;
            let origin = *start.get_or_insert_with(Instant::now);
            let ticks = clock.deadline(frame.pts);
            let at = origin + Duration::from_nanos(ticks.saturating_mul(100));
            if at.saturating_duration_since(Instant::now()) > Duration::from_secs(10) {
                return Err("Unsupported video timestamp gap".into());
            }
            if !host.wait_until(at) {
                return Err("Desktop session interrupted".into());
            }
            last_duration = if frame.duration > 0 {
                frame.duration as u64
            } else {
                nominal
            };
            if last_duration > 100_000_000 {
                return Err("Unsupported frame duration".into());
            }
            end = ticks.saturating_add(last_duration);
            if !first && at.elapsed() > Duration::from_nanos(last_duration * 100) {
                dropped += 1;
                continue;
            }
            vp.present(&frame.texture, frame.slice)?;
            shown += 1;
            if shown == 1 {
                host.reveal()?;
                eprintln!("first_present_ms={}", launch.elapsed().as_millis());
            }
            if trace {
                println!(
                    "frame,{pass},{},{ticks},{},{},{}",
                    frame.pts,
                    origin.elapsed().as_micros(),
                    frame.slice,
                    vp.count()?
                )
            }
            first = false;
        }
        if first {
            return Err("No frames decoded".into());
        }
        eprintln!("pass={pass} decoded={decoded} presented={shown} dropped={dropped}");
        if pass < loops {
            movie.rewind()?;
            clock.rewind(last_duration);
        }
    }
    let start = start.ok_or("No media time")?;
    if !host.wait_until(start + Duration::from_nanos(end.saturating_mul(100))) {
        return Err("Session ended".into());
    }
    let elapsed = start.elapsed().as_secs_f64();
    println!(
        "loops={loops} seconds={elapsed:.3} decoded={decoded} presented={shown} dxgi={} dropped={dropped} fps={:.3}",
        vp.count()?,
        shown as f64 / elapsed
    );
    Ok(())
}
