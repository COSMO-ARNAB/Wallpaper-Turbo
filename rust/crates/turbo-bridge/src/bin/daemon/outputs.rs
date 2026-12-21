//! Explicit monitor overrides own silent decoder clocks. Unassigned outputs share the main slot.
use super::*;
use turbo_protocol::display::resolve_assignments;

pub(super) struct Independent {
    // Drop the command sender before joining the MTA.
    slot: Slot,
    _worker: Worker,
    frame: Frame,
    queued: Option<Frame>,
    due: Instant,
    renderer: Processor,
    pub id: String,
}

impl Independent {
    fn present(&self) -> Result<()> {
        self.renderer
            .present(&self.frame.texture, self.frame.slice)?;
        Ok(())
    }

    pub fn advance(&mut self) -> Result<Option<Instant>> {
        if self.frame.still {
            return Ok(None);
        }
        if self.queued.is_none() {
            let (next, delta) = match receive(&self.slot)? {
                Some(next) => {
                    let delta = next.pts.saturating_sub(self.frame.pts);
                    (next, delta)
                }
                None => {
                    self.slot.request(Command::Rewind)?;
                    (
                        receive(&self.slot)?.ok_or("empty monitor loop")?,
                        self.frame.duration,
                    )
                }
            };
            let ticks = if delta > 0 {
                delta.min(100_000_000) as u64
            } else {
                10_000_000 * self.frame.rate.Denominator as u64
                    / self.frame.rate.Numerator.max(1) as u64
            };
            self.due += Duration::from_nanos(ticks * 100);
            self.queued = Some(next);
        }
        if Instant::now() >= self.due {
            self.frame = self.queued.take().unwrap();
            self.present()?;
            self.slot.request(Command::Presented)?;
            if self.due.elapsed() > Duration::from_millis(100) {
                self.due = Instant::now();
            }
        }
        Ok(Some(self.due))
    }
}

pub(super) type Tracks = Vec<Option<Independent>>;

pub(super) fn prepare(
    gpu: &Gpu,
    host: &MultiHost,
    descriptors: &[MonitorDescriptor],
    base: &[Processor],
    s: &Session,
    mode: Arrangement,
) -> Result<Tracks> {
    let mut tracks: Tracks = std::iter::repeat_with(|| None).take(base.len()).collect();
    if mode != Arrangement::PerMonitor {
        return Ok(tracks);
    }
    let settings = root().join("appsettings.json");
    if !settings.is_file() {
        return Ok(tracks);
    }
    let settings = json(&settings)?;
    let Some(map) = settings["MonitorWallpapers"].as_object() else {
        return Ok(tracks);
    };
    let list = library()?;
    let overrides: Vec<_> = map
        .iter()
        .filter_map(|(device, id)| {
            let id = id.as_str()?;
            let index = list.iter().position(|e| {
                !id.is_empty() && e.id.eq_ignore_ascii_case(id) && e.path.is_file()
            })?;
            Some((device.clone(), (index + 1) as i32))
        })
        .collect();
    // Zero is reserved for the shared slot, even when a pin currently matches its ID.
    for (i, assignment) in resolve_assignments(descriptors, mode, &overrides, 0)
        .into_iter()
        .enumerate()
    {
        let index = assignment.wallpaper_index as usize;
        if index == 0 {
            continue;
        }
        let entry = &list[index - 1];
        let output = &host.outputs[i];
        let worker = Worker::start(gpu.device.clone(), s.software);
        let slot = worker.open(index, entry.path.clone(), 0)?;
        let frame = receive(&slot)?.ok_or("empty monitor override")?;
        let (src, dst) = monitor_crop(frame.size, output, descriptors, mode, entry.layout);
        let renderer = base[i].replacement_bounds(
            gpu,
            (output.target.width, output.target.height),
            frame.size,
            frame.rate,
            src,
            dst,
        )?;
        slot.request(Command::Presented)?;
        tracks[i] = Some(Independent {
            slot,
            _worker: worker,
            frame,
            queued: None,
            due: Instant::now(),
            renderer,
            id: entry.id.clone(),
        });
    }
    Ok(tracks)
}

pub(super) fn present(renderers: &[Processor], tracks: &Tracks, frame: &Frame) -> Result<()> {
    for (renderer, track) in renderers.iter().zip(tracks) {
        if let Some(track) = track {
            track.present()?
        } else {
            renderer.present(&frame.texture, frame.slice)?
        }
    }
    Ok(())
}
