use turbo_protocol::display::*;
use turbo_protocol::policy::Rect;

fn mon(
    name: &str,
    (left, top, w, h): (i32, i32, i32, i32),
    primary: bool,
    hz: f64,
    portrait: bool,
) -> MonitorDescriptor {
    MonitorDescriptor {
        device_name: name.into(),
        rect: Rect {
            left,
            top,
            right: left + w,
            bottom: top + h,
        },
        work_rect: Rect {
            left,
            top,
            right: left + w,
            bottom: top + h - 48,
        },
        is_primary: primary,
        refresh_hz: hz,
        orientation: if portrait {
            Orientation::Portrait
        } else {
            Orientation::Landscape
        },
        dpi: 96,
    }
}

#[test]
fn negative_origin_and_portrait_virtual_bounds() {
    // Left secondary monitor at negative X, primary at (0,0), portrait monitor on the right.
    let monitors = [
        mon(r"\\.\DISPLAY2", (-1920, 0, 1920, 1080), false, 60.0, false),
        mon(r"\\.\DISPLAY1", (0, 0, 1920, 1080), true, 144.0, false),
        mon(r"\\.\DISPLAY3", (1920, -420, 1080, 1920), false, 75.0, true),
    ];
    let bounds = virtual_desktop_bounds(&monitors).unwrap();
    assert_eq!(
        bounds,
        Rect {
            left: -1920,
            top: -420,
            right: 3000,
            bottom: 1500,
        }
    );
    assert!(monitors[2].orientation.is_portrait());
    assert!(!monitors[1].orientation.is_portrait());
}

#[test]
fn span_fill_slices_seamlessly_across_negative_origin_dual_monitors() {
    let left = mon(r"\\.\DISPLAY2", (-1920, 0, 1920, 1080), false, 60.0, false);
    let right = mon(r"\\.\DISPLAY1", (0, 0, 1920, 1080), true, 144.0, false);
    let bounds = virtual_desktop_bounds(&[left.clone(), right.clone()]).unwrap();
    // 3840x2160 video spanned across 3840x1080 virtual desktop in Fill mode:
    // source crops vertically to 3840x1080 (y=540..1620), split horizontally at x=1920.
    let (src_l, dst_l) = span_source_crop((3840, 2160), left.rect, bounds, 0).unwrap();
    let (src_r, dst_r) = span_source_crop((3840, 2160), right.rect, bounds, 0).unwrap();

    assert_eq!(
        src_l,
        Rect {
            left: 0,
            top: 540,
            right: 1920,
            bottom: 1620
        }
    );
    assert_eq!(
        src_r,
        Rect {
            left: 1920,
            top: 540,
            right: 3840,
            bottom: 1620
        }
    );
    // Exact seam continuity: right edge of left monitor equals left edge of right monitor.
    assert_eq!(src_l.right, src_r.left);
    // Both dest rects fill their own per-monitor swapchains (0..1920, 0..1080).
    assert_eq!(
        dst_l,
        Rect {
            left: 0,
            top: 0,
            right: 1920,
            bottom: 1080
        }
    );
    assert_eq!(
        dst_r,
        Rect {
            left: 0,
            top: 0,
            right: 1920,
            bottom: 1080
        }
    );
}

#[test]
fn span_fit_preserves_aspect_and_letterboxes_per_monitor() {
    let left = mon(r"\\.\DISPLAY1", (0, 0, 1920, 1080), true, 144.0, false);
    let right = mon(r"\\.\DISPLAY2", (1920, 0, 1920, 1080), false, 60.0, false);
    let bounds = virtual_desktop_bounds(&[left.clone(), right.clone()]).unwrap();
    // 1920x1080 source fitted into 3840x1080 virtual desktop -> centered at x=960..2880!
    let (src_l, dst_l) = span_source_crop((1920, 1080), left.rect, bounds, 1).unwrap();
    let (src_r, dst_r) = span_source_crop((1920, 1080), right.rect, bounds, 1).unwrap();
    assert_eq!(
        src_l,
        Rect {
            left: 0,
            top: 0,
            right: 960,
            bottom: 1080
        }
    );
    assert_eq!(
        dst_l,
        Rect {
            left: 960,
            top: 0,
            right: 1920,
            bottom: 1080
        }
    );
    assert_eq!(
        src_r,
        Rect {
            left: 960,
            top: 0,
            right: 1920,
            bottom: 1080
        }
    );
    assert_eq!(
        dst_r,
        Rect {
            left: 0,
            top: 0,
            right: 960,
            bottom: 1080
        }
    );
}

#[test]
fn per_monitor_and_duplicate_assignments_and_parser() {
    let monitors = [
        mon(r"\\.\DISPLAY1", (0, 0, 1920, 1080), true, 144.0, false),
        mon(r"\\.\DISPLAY2", (1920, 0, 1080, 1920), false, 60.0, true),
    ];
    let overrides = vec![(r"\\.\display2".into(), 5)];
    let per = resolve_assignments(&monitors, Arrangement::PerMonitor, &overrides, 2);
    assert_eq!(per[0].wallpaper_index, 2);
    assert_eq!(per[1].wallpaper_index, 5);

    let dup = resolve_assignments(&monitors, Arrangement::Duplicate, &overrides, 2);
    assert_eq!(dup[0].wallpaper_index, 2);
    assert_eq!(dup[1].wallpaper_index, 2);

    assert_eq!(
        parse_arrangement_command("arrangement span"),
        Some(Ok(Arrangement::Span))
    );
    assert_eq!(
        parse_arrangement_command("ARRANGEMENT Per-Monitor\r\n"),
        Some(Ok(Arrangement::PerMonitor))
    );
    assert_eq!(
        parse_arrangement_command("arrangement mirror"),
        Some(Err("mirror".into()))
    );
    assert_eq!(parse_arrangement_command("layout Fill"), None);
}
