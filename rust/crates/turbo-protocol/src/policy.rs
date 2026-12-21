//! Pure pause-reason state machine, AC/DC power rules, and desktop visibility evaluator.
//! Kept free of Win32/COM dependencies so every transition is unit-tested deterministically.

/// Mirrors C# `WallpaperTurbo.Core.Services.Performance.PauseMode`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PauseMode {
    Maximized = 0,
    Focused = 1,
    None = 2,
}

impl PauseMode {
    pub fn from_wire(value: i32) -> Self {
        match value {
            1 => Self::Focused,
            2 => Self::None,
            _ => Self::Maximized,
        }
    }

    pub fn as_wire(self) -> i32 {
        self as i32
    }
}

/// Five independent reasons playback may be parked. Clearing one never clears another.
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub struct PauseReasons {
    pub host: bool,
    pub visibility: bool,
    pub battery: bool,
    pub locked: bool,
    pub suspended: bool,
}

impl PauseReasons {
    pub fn is_paused(&self) -> bool {
        self.host || self.visibility || self.battery || self.locked || self.suspended
    }

    pub fn active_names(&self) -> Vec<&'static str> {
        let mut names = Vec::with_capacity(5);
        if self.host {
            names.push("host");
        }
        if self.visibility {
            names.push("visibility");
        }
        if self.battery {
            names.push("battery");
        }
        if self.locked {
            names.push("locked");
        }
        if self.suspended {
            names.push("suspended");
        }
        names
    }
}

/// Power inputs sampled from Windows (`GetSystemPowerStatus`) plus user preference.
/// `os_battery_saver` (`SystemStatusFlag == 1`) is diagnostic metadata only; AC/DC parity
/// matches WPF's `BatterySaverPolicy` (`battery_saver_enabled && on_battery`).
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub struct PowerState {
    pub battery_saver_enabled: bool,
    pub on_battery: bool,
    pub os_battery_saver: bool,
}

impl PowerState {
    pub fn suppresses_playback(&self) -> bool {
        self.battery_saver_enabled && self.on_battery
    }
}

/// Complete playback-policy state owned by the daemon.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct PlaybackPolicy {
    pub mode: PauseMode,
    pub reasons: PauseReasons,
    pub power: PowerState,
    pub power_policy_owned: bool,
}

impl Default for PlaybackPolicy {
    fn default() -> Self {
        Self {
            mode: PauseMode::Maximized,
            reasons: PauseReasons::default(),
            power: PowerState::default(),
            power_policy_owned: false,
        }
    }
}

impl PlaybackPolicy {
    pub fn is_paused(&self) -> bool {
        self.reasons.is_paused()
    }

    pub fn set_host_paused(&mut self, paused: bool) {
        self.reasons.host = paused;
    }

    pub fn set_visibility_obscured(&mut self, obscured: bool) {
        self.reasons.visibility = match self.mode {
            PauseMode::None => false,
            PauseMode::Maximized | PauseMode::Focused => obscured,
        };
    }

    pub fn set_pause_mode(&mut self, wire_mode: i32) {
        self.mode = PauseMode::from_wire(wire_mode);
        if self.mode == PauseMode::None {
            // Pause-mode None disables visibility pausing only.
            self.reasons.visibility = false;
        }
    }

    pub fn set_locked(&mut self, locked: bool) {
        self.reasons.locked = locked;
    }

    pub fn set_suspended(&mut self, suspended: bool) {
        self.reasons.suspended = suspended;
    }

    pub fn update_power(&mut self, on_battery: bool, os_battery_saver: bool) {
        self.power.on_battery = on_battery;
        self.power.os_battery_saver = os_battery_saver;
        self.reasons.battery = self.power.suppresses_playback();
    }

    pub fn set_battery_saver_enabled(&mut self, enabled: bool) {
        self.power.battery_saver_enabled = enabled;
        self.power_policy_owned = true;
        self.reasons.battery = self.power.suppresses_playback();
    }

    pub fn on_swap_started(&mut self) {
        // Swapping clears an explicit user/host pause, but never overrides battery, lock, or suspend.
        self.reasons.host = false;
        self.reasons.visibility = false;
    }
}

/// Parses the Phase 3 `power-policy <true|false>` extension command.
/// Returns `None` if the line is not a `power-policy` command, `Some(Ok(bool))` on valid boolean,
/// or `Some(Err(arg))` on malformed argument.
pub fn parse_power_policy_command(line: &str) -> Option<Result<bool, String>> {
    let trimmed = line.trim();
    let (verb, arg) = trimmed.split_once(' ').unwrap_or((trimmed, ""));
    if !verb.eq_ignore_ascii_case("power-policy") {
        return None;
    }
    let arg = arg.trim();
    if arg.eq_ignore_ascii_case("true") {
        Some(Ok(true))
    } else if arg.eq_ignore_ascii_case("false") {
        Some(Ok(false))
    } else {
        Some(Err(arg.to_owned()))
    }
}

/// Screen-space rectangle (left/top inclusive, right/bottom exclusive).
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub struct Rect {
    pub left: i32,
    pub top: i32,
    pub right: i32,
    pub bottom: i32,
}

impl Rect {
    pub fn covers(&self, area: Rect) -> bool {
        self.left <= area.left
            && self.top <= area.top
            && self.right >= area.right
            && self.bottom >= area.bottom
    }
}

/// Pure snapshot of a Win32 top-level window used for coverage decisions.
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub struct WindowCandidate {
    pub pid: u32,
    pub is_visible: bool,
    pub is_iconic: bool,
    pub is_cloaked: bool,
    pub is_transparent_overlay: bool,
    pub is_zoomed: bool,
    pub is_desktop_shell: bool,
    pub on_target_monitor: bool,
    pub rect: Option<Rect>,
}

/// Input snapshot for pure desktop-visibility evaluation.
#[derive(Debug, Clone, Copy)]
pub struct VisibilityInput<'a> {
    pub mode: PauseMode,
    pub in_grace_period: bool,
    pub first_frame_ready: bool,
    pub quns_fullscreen: bool,
    pub own_pid: u32,
    pub excluded_pid: u32,
    pub monitor_rect: Rect,
    pub work_rect: Rect,
    pub foreground: Option<WindowCandidate>,
    pub z_order: &'a [WindowCandidate],
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum VisibilityDecision {
    Visible,
    Obscured(&'static str),
}

impl VisibilityDecision {
    pub fn is_obscured(self) -> bool {
        matches!(self, Self::Obscured(_))
    }
}

/// Class names treated as desktop/shell surfaces (matches `ForegroundWindowWatcher.DesktopClasses`).
pub fn is_desktop_shell_class(class_name: &str) -> bool {
    const DESKTOP_CLASSES: [&str; 9] = [
        "WorkerW",
        "Progman",
        "SHELLDLL_DefView",
        "WindowsDashboard",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "RainmeterMeterWindow",
        "_cls_desk_",
    ];
    DESKTOP_CLASSES
        .iter()
        .any(|c| c.eq_ignore_ascii_case(class_name))
}

fn is_candidate_active(w: &WindowCandidate, own_pid: u32) -> bool {
    w.is_visible
        && !w.is_iconic
        && !w.is_cloaked
        && !w.is_transparent_overlay
        && !w.is_desktop_shell
        && w.pid != own_pid
}

/// Evaluates whether the desktop is obscured, preserving exact `ForegroundWindowWatcher`
/// semantics plus `SHQueryUserNotificationState` fullscreen/presentation detection.
pub fn evaluate_visibility(input: &VisibilityInput<'_>) -> VisibilityDecision {
    if input.mode == PauseMode::None || input.in_grace_period || !input.first_frame_ready {
        return VisibilityDecision::Visible;
    }

    if input.quns_fullscreen {
        return VisibilityDecision::Obscured("quns-fullscreen");
    }

    if input.mode == PauseMode::Focused {
        if let Some(fg) = input.foreground {
            if is_candidate_active(&fg, input.own_pid) {
                return VisibilityDecision::Obscured("focused");
            }
        }
        return VisibilityDecision::Visible;
    }

    // Maximized mode — Fast path: foreground window.
    if let Some(fg) = input.foreground {
        if is_candidate_active(&fg, input.own_pid) {
            if fg.is_zoomed && fg.on_target_monitor {
                return VisibilityDecision::Obscured("fast-zoomed");
            }
            if fg.pid != input.excluded_pid {
                if let Some(r) = fg.rect {
                    if r.covers(input.monitor_rect) || r.covers(input.work_rect) {
                        return VisibilityDecision::Obscured("fast-cover-screen");
                    }
                }
            }
        }
    }

    // Slow path: top-down Z-order walk for windows intersecting the target monitor.
    for w in input.z_order {
        if !w.on_target_monitor || !is_candidate_active(w, input.own_pid) {
            continue;
        }
        if w.is_zoomed {
            return VisibilityDecision::Obscured("slow-zoomed");
        }
        if w.pid != input.excluded_pid {
            if let Some(r) = w.rect {
                if r.covers(input.monitor_rect) || r.covers(input.work_rect) {
                    return VisibilityDecision::Obscured("slow-cover-screen");
                }
            }
        }
    }

    VisibilityDecision::Visible
}
