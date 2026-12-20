//! Pure multi-monitor topology, arrangement, and Span sub-rect geometry.
//! Kept separate from v1 wallpaper fit (`Fill`, `Fit`, `Stretch`) and free of Win32 handles.
use crate::policy::Rect;

#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub enum Arrangement {
    PerMonitor,
    #[default]
    Duplicate,
    Span,
}

impl Arrangement {
    pub fn parse(raw: &str) -> Option<Self> {
        match raw.trim().to_ascii_lowercase().as_str() {
            "per-monitor" | "permonitor" => Some(Self::PerMonitor),
            "duplicate" | "clone" => Some(Self::Duplicate),
            "span" => Some(Self::Span),
            _ => None,
        }
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Self::PerMonitor => "per-monitor",
            Self::Duplicate => "duplicate",
            Self::Span => "span",
        }
    }
}

#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub enum Orientation {
    #[default]
    Landscape,
    Portrait,
    LandscapeFlipped,
    PortraitFlipped,
}

impl Orientation {
    pub fn from_dm_orientation(raw: u32) -> Self {
        match raw {
            1 => Self::Portrait,
            2 => Self::LandscapeFlipped,
            3 => Self::PortraitFlipped,
            _ => Self::Landscape,
        }
    }

    pub fn is_portrait(self) -> bool {
        matches!(self, Self::Portrait | Self::PortraitFlipped)
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct MonitorDescriptor {
    pub device_name: String,
    pub rect: Rect,
    pub work_rect: Rect,
    pub is_primary: bool,
    pub refresh_hz: f64,
    pub orientation: Orientation,
    pub dpi: u32,
}

impl MonitorDescriptor {
    pub fn width(&self) -> u32 {
        (self.rect.right - self.rect.left).max(0) as u32
    }

    pub fn height(&self) -> u32 {
        (self.rect.bottom - self.rect.top).max(0) as u32
    }
}

/// Computes the union bounding box across all connected monitors, preserving negative origins.
pub fn virtual_desktop_bounds(monitors: &[MonitorDescriptor]) -> Option<Rect> {
    let first = monitors.first()?;
    let mut bounds = first.rect;
    for m in &monitors[1..] {
        bounds.left = bounds.left.min(m.rect.left);
        bounds.top = bounds.top.min(m.rect.top);
        bounds.right = bounds.right.max(m.rect.right);
        bounds.bottom = bounds.bottom.max(m.rect.bottom);
    }
    Some(bounds)
}

/// Computes `(source_rect, dest_rect)` for a single monitor's output swapchain.
/// Fit modes: `0 = Fill`, `1 = Fit`, `2 = Stretch`.
pub fn fit_rects(input: (u32, u32), output: (u32, u32), fit_mode: i32) -> (Rect, Rect) {
    let whole = |(w, h): (u32, u32)| Rect {
        left: 0,
        top: 0,
        right: w as i32,
        bottom: h as i32,
    };
    let inside = |(w, h): (u32, u32), (a, b): (u32, u32)| {
        let scale = (w as f64 / a as f64).min(h as f64 / b as f64);
        let scaled_w = ((a as f64 * scale).round() as u32).min(w);
        let scaled_h = ((b as f64 * scale).round() as u32).min(h);
        let x = (w - scaled_w) / 2;
        let y = (h - scaled_h) / 2;
        Rect {
            left: x as i32,
            top: y as i32,
            right: (w - x) as i32,
            bottom: (h - y) as i32,
        }
    };
    match fit_mode {
        1 => (whole(input), inside(output, input)),
        2 => (whole(input), whole(output)),
        _ => (inside(input, output), whole(output)),
    }
}

/// Computes the exact `(source_rect, dest_rect)` slice for `monitor` when spanning a single
/// source across `virtual_bounds`. Uses per-monitor swapchain coordinates (`0..width, 0..height`)
/// so no dead-zone VRAM is allocated across mismatched or negative-origin monitor layouts.
pub fn span_source_crop(
    input: (u32, u32),
    monitor: Rect,
    virtual_bounds: Rect,
    fit_mode: i32,
) -> Option<(Rect, Rect)> {
    let vw = (virtual_bounds.right - virtual_bounds.left).max(0) as u32;
    let vh = (virtual_bounds.bottom - virtual_bounds.top).max(0) as u32;
    let mw = (monitor.right - monitor.left).max(0) as u32;
    let mh = (monitor.bottom - monitor.top).max(0) as u32;
    if vw == 0 || vh == 0 || mw == 0 || mh == 0 || input.0 == 0 || input.1 == 0 {
        return None;
    }

    let (virt_src, virt_dst) = fit_rects(input, (vw, vh), fit_mode);
    // Monitor rectangle in virtual-desktop-local coordinates (0..vw, 0..vh).
    let mon_local = Rect {
        left: monitor.left - virtual_bounds.left,
        top: monitor.top - virtual_bounds.top,
        right: monitor.right - virtual_bounds.left,
        bottom: monitor.bottom - virtual_bounds.top,
    };

    // Intersect monitor_local with virt_dst (handles letterboxed Fit across spanned monitors).
    let inter = Rect {
        left: mon_local.left.max(virt_dst.left),
        top: mon_local.top.max(virt_dst.top),
        right: mon_local.right.min(virt_dst.right),
        bottom: mon_local.bottom.min(virt_dst.bottom),
    };
    if inter.left >= inter.right || inter.top >= inter.bottom {
        return None;
    }

    let dst_w = (virt_dst.right - virt_dst.left) as f64;
    let dst_h = (virt_dst.bottom - virt_dst.top) as f64;
    let src_w = (virt_src.right - virt_src.left) as f64;
    let src_h = (virt_src.bottom - virt_src.top) as f64;

    let map_x = |vx: i32| {
        let u = (vx - virt_dst.left) as f64 / dst_w;
        (virt_src.left as f64 + u * src_w)
            .round()
            .clamp(0.0, input.0 as f64) as i32
    };
    let map_y = |vy: i32| {
        let v = (vy - virt_dst.top) as f64 / dst_h;
        (virt_src.top as f64 + v * src_h)
            .round()
            .clamp(0.0, input.1 as f64) as i32
    };

    let src = Rect {
        left: map_x(inter.left),
        top: map_y(inter.top),
        right: map_x(inter.right)
            .max(map_x(inter.left) + 1)
            .min(input.0 as i32),
        bottom: map_y(inter.bottom)
            .max(map_y(inter.top) + 1)
            .min(input.1 as i32),
    };
    let dst = Rect {
        left: inter.left - mon_local.left,
        top: inter.top - mon_local.top,
        right: inter.right - mon_local.left,
        bottom: inter.bottom - mon_local.top,
    };
    Some((src, dst))
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MonitorAssignment {
    pub device_name: String,
    pub wallpaper_index: i32,
}

/// Resolves per-monitor wallpaper index assignments cleanly across arrangement changes and
/// monitor hot-plug / disconnect events.
pub fn resolve_assignments(
    monitors: &[MonitorDescriptor],
    arrangement: Arrangement,
    overrides: &[(String, i32)],
    default_index: i32,
) -> Vec<MonitorAssignment> {
    monitors
        .iter()
        .map(|m| {
            let wallpaper_index = match arrangement {
                Arrangement::PerMonitor => overrides
                    .iter()
                    .find(|(dev, _)| dev.eq_ignore_ascii_case(&m.device_name))
                    .map(|(_, idx)| *idx)
                    .unwrap_or(default_index),
                Arrangement::Duplicate | Arrangement::Span => default_index,
            };
            MonitorAssignment {
                device_name: m.device_name.clone(),
                wallpaper_index,
            }
        })
        .collect()
}

/// Parses the Phase 3 `arrangement <per-monitor|duplicate|span>` extension command.
pub fn parse_arrangement_command(line: &str) -> Option<Result<Arrangement, String>> {
    let trimmed = line.trim();
    let (verb, arg) = trimmed.split_once(' ').unwrap_or((trimmed, ""));
    if !verb.eq_ignore_ascii_case("arrangement") {
        return None;
    }
    let arg = arg.trim();
    match Arrangement::parse(arg) {
        Some(a) => Some(Ok(a)),
        None => Some(Err(arg.to_owned())),
    }
}
