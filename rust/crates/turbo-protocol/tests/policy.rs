use turbo_protocol::policy::*;

#[test]
fn independent_pause_reasons_never_clobber_each_other() {
    let mut p = PlaybackPolicy::default();
    assert!(!p.is_paused());

    // Lock -> unplug (with battery saver enabled) -> unlock must stay paused for battery.
    p.set_battery_saver_enabled(true);
    p.update_power(false, false);
    assert!(!p.is_paused());

    p.set_locked(true);
    assert!(p.is_paused());
    assert_eq!(p.reasons.active_names(), vec!["locked"]);

    p.update_power(true, false);
    assert_eq!(p.reasons.active_names(), vec!["battery", "locked"]);

    p.set_locked(false);
    assert!(p.is_paused());
    assert_eq!(p.reasons.active_names(), vec!["battery"]);

    // Plug back in -> resumes cleanly.
    p.update_power(false, false);
    assert!(!p.is_paused());
}

#[test]
fn os_battery_saver_flag_alone_never_suppresses_playback() {
    let mut p = PlaybackPolicy::default();
    p.set_battery_saver_enabled(true);
    // Plugged in (AC), even if OS SystemStatusFlag reports saver=true -> must NOT pause.
    p.update_power(false, true);
    assert!(!p.is_paused());
    assert!(p.power.os_battery_saver);

    // Unplugged (DC), BatterySaverEnabled=false -> must NOT pause even if OS saver=true.
    p.set_battery_saver_enabled(false);
    p.update_power(true, true);
    assert!(!p.is_paused());

    // Unplugged (DC), BatterySaverEnabled=true, OS saver=false -> MUST pause (AC/DC parity).
    p.set_battery_saver_enabled(true);
    p.update_power(true, false);
    assert!(p.is_paused());
    assert_eq!(p.reasons.active_names(), vec!["battery"]);
}

#[test]
fn pause_mode_none_clears_only_visibility_reason() {
    let mut p = PlaybackPolicy::default();
    p.set_host_paused(true);
    p.set_visibility_obscured(true);
    p.set_battery_saver_enabled(true);
    p.update_power(true, false);
    p.set_suspended(true);

    p.set_pause_mode(PauseMode::None.as_wire());
    assert!(!p.reasons.visibility);
    assert!(p.reasons.host);
    assert!(p.reasons.battery);
    assert!(p.reasons.suspended);
    assert!(p.is_paused());

    // Setting obscured while None must stay false.
    p.set_visibility_obscured(true);
    assert!(!p.reasons.visibility);
}

#[test]
fn swap_clears_host_and_visibility_without_overriding_power_or_lock() {
    let mut p = PlaybackPolicy::default();
    p.set_host_paused(true);
    p.set_visibility_obscured(true);
    p.set_battery_saver_enabled(true);
    p.update_power(true, false);

    p.on_swap_started();
    assert!(!p.reasons.host);
    assert!(!p.reasons.visibility);
    assert!(p.reasons.battery);
    assert!(p.is_paused());
}

#[test]
fn suspend_and_resume_preserve_other_reasons() {
    let mut p = PlaybackPolicy::default();
    p.set_host_paused(true);
    p.set_suspended(true);
    assert_eq!(p.reasons.active_names(), vec!["host", "suspended"]);

    p.set_suspended(false);
    assert!(p.is_paused());
    assert_eq!(p.reasons.active_names(), vec!["host"]);
}

#[test]
fn power_policy_extension_parser() {
    assert_eq!(
        parse_power_policy_command("power-policy true"),
        Some(Ok(true))
    );
    assert_eq!(
        parse_power_policy_command("POWER-POLICY   FaLsE \r\n"),
        Some(Ok(false))
    );
    assert_eq!(
        parse_power_policy_command("power-policy 1"),
        Some(Err("1".into()))
    );
    assert_eq!(parse_power_policy_command("pause-mode None"), None);
}

fn screen() -> Rect {
    Rect {
        left: 0,
        top: 0,
        right: 1920,
        bottom: 1080,
    }
}

fn work() -> Rect {
    Rect {
        left: 0,
        top: 0,
        right: 1920,
        bottom: 1032,
    }
}

fn normal_window(pid: u32) -> WindowCandidate {
    WindowCandidate {
        pid,
        is_visible: true,
        on_target_monitor: true,
        rect: Some(Rect {
            left: 100,
            top: 100,
            right: 900,
            bottom: 700,
        }),
        ..Default::default()
    }
}

#[test]
fn visibility_respects_grace_first_frame_and_quns() {
    let base = VisibilityInput {
        mode: PauseMode::Maximized,
        in_grace_period: false,
        first_frame_ready: true,
        quns_fullscreen: true,
        own_pid: 10,
        excluded_pid: 20,
        monitor_rect: screen(),
        work_rect: work(),
        foreground: None,
        z_order: &[],
    };
    assert_eq!(
        evaluate_visibility(&base),
        VisibilityDecision::Obscured("quns-fullscreen")
    );
    assert_eq!(
        evaluate_visibility(&VisibilityInput {
            in_grace_period: true,
            ..base
        }),
        VisibilityDecision::Visible
    );
    assert_eq!(
        evaluate_visibility(&VisibilityInput {
            first_frame_ready: false,
            ..base
        }),
        VisibilityDecision::Visible
    );
    assert_eq!(
        evaluate_visibility(&VisibilityInput {
            mode: PauseMode::None,
            ..base
        }),
        VisibilityDecision::Visible
    );
}

#[test]
fn visibility_maximized_distinguishes_zoomed_excluded_pid_and_z_order() {
    // Excluded UI PID: pauses when explicitly zoomed, does NOT pause when unzoomed fullscreen cover.
    let mut ui_win = normal_window(20);
    ui_win.rect = Some(screen());
    let input = VisibilityInput {
        mode: PauseMode::Maximized,
        in_grace_period: false,
        first_frame_ready: true,
        quns_fullscreen: false,
        own_pid: 10,
        excluded_pid: 20,
        monitor_rect: screen(),
        work_rect: work(),
        foreground: Some(ui_win),
        z_order: &[ui_win],
    };
    assert_eq!(evaluate_visibility(&input), VisibilityDecision::Visible);

    ui_win.is_zoomed = true;
    assert_eq!(
        evaluate_visibility(&VisibilityInput {
            foreground: Some(ui_win),
            ..input
        }),
        VisibilityDecision::Obscured("fast-zoomed")
    );

    // Small foreground window above a background maximized window on same monitor -> slow-zoomed.
    let small_fg = normal_window(30);
    let mut bg_max = normal_window(40);
    bg_max.is_zoomed = true;
    assert_eq!(
        evaluate_visibility(&VisibilityInput {
            foreground: Some(small_fg),
            z_order: &[small_fg, bg_max],
            ..input
        }),
        VisibilityDecision::Obscured("slow-zoomed")
    );

    // Background maximized window on a DIFFERENT monitor -> Visible.
    bg_max.on_target_monitor = false;
    assert_eq!(
        evaluate_visibility(&VisibilityInput {
            foreground: Some(small_fg),
            z_order: &[small_fg, bg_max],
            ..input
        }),
        VisibilityDecision::Visible
    );

    // Foreground zoom on another output must still allow the local Z-order walk.
    let mut local = normal_window(41);
    local.is_zoomed = true;
    for (windows, expected) in [
        (&[bg_max][..], VisibilityDecision::Visible),
        (
            &[bg_max, local][..],
            VisibilityDecision::Obscured("slow-zoomed"),
        ),
    ] {
        assert_eq!(
            evaluate_visibility(&VisibilityInput {
                foreground: Some(bg_max),
                z_order: windows,
                ..input
            }),
            expected
        );
    }

    // Cloaked or transparent overlay covering full screen -> ignored.
    let mut overlay = normal_window(50);
    overlay.rect = Some(screen());
    overlay.is_transparent_overlay = true;
    let mut cloaked = normal_window(60);
    cloaked.rect = Some(screen());
    cloaked.is_cloaked = true;
    assert_eq!(
        evaluate_visibility(&VisibilityInput {
            foreground: Some(overlay),
            z_order: &[overlay, cloaked],
            ..input
        }),
        VisibilityDecision::Visible
    );

    // Non-excluded borderless window covering work area -> fast-cover-screen.
    let mut borderless = normal_window(70);
    borderless.rect = Some(work());
    assert_eq!(
        evaluate_visibility(&VisibilityInput {
            foreground: Some(borderless),
            z_order: &[borderless],
            ..input
        }),
        VisibilityDecision::Obscured("fast-cover-screen")
    );
}

#[test]
fn visibility_focused_mode_pauses_non_desktop_only() {
    let mut shell = normal_window(30);
    shell.is_desktop_shell = true;
    let app = normal_window(40);
    let base = VisibilityInput {
        mode: PauseMode::Focused,
        in_grace_period: false,
        first_frame_ready: true,
        quns_fullscreen: false,
        own_pid: 10,
        excluded_pid: 20,
        monitor_rect: screen(),
        work_rect: work(),
        foreground: Some(shell),
        z_order: &[],
    };
    assert_eq!(evaluate_visibility(&base), VisibilityDecision::Visible);
    assert_eq!(
        evaluate_visibility(&VisibilityInput {
            foreground: Some(app),
            ..base
        }),
        VisibilityDecision::Obscured("focused")
    );
    assert!(is_desktop_shell_class("SHELLDLL_DefView"));
    assert!(is_desktop_shell_class("shell_traywnd"));
    assert!(!is_desktop_shell_class("Chrome_WidgetWin_1"));
}
