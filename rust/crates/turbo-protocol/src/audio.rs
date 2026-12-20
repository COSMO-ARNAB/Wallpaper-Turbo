//! Pure audio mute/volume/concurrent-session policy and audio-clock video pacing math.

/// Maximum clock divergence (2 seconds in 100 ns MF ticks) before falling back to monotonic wall clock.
const MAX_AUDIO_DRIFT_100NS: i64 = 20_000_000;

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct AudioPolicy {
    pub user_muted: bool,
    pub volume: f32,
    pub auto_mute_concurrent: bool,
    pub other_app_playing: bool,
    pub playback_paused: bool,
}

impl Default for AudioPolicy {
    fn default() -> Self {
        Self {
            user_muted: true,
            volume: 1.0,
            auto_mute_concurrent: true,
            other_app_playing: false,
            playback_paused: false,
        }
    }
}

impl AudioPolicy {
    pub fn set_volume(&mut self, volume: f32) {
        self.volume = if volume.is_finite() {
            volume.clamp(0.0, 1.0)
        } else {
            1.0
        };
    }

    pub fn effective_muted(&self) -> bool {
        self.user_muted
            || self.playback_paused
            || (self.auto_mute_concurrent && self.other_app_playing)
    }

    pub fn effective_volume(&self) -> f32 {
        if self.effective_muted() {
            0.0
        } else {
            self.volume
        }
    }
}

/// Computes nanoseconds to wait before presenting a video frame at `frame_pts_100ns` given
/// an active WASAPI audio clock position `audio_pts_100ns`.
/// Returns `None` if `audio_pts_100ns` is negative (inactive) or diverges beyond 2 seconds.
pub fn audio_sync_wait_ns(frame_pts_100ns: i64, audio_pts_100ns: i64) -> Option<u64> {
    if audio_pts_100ns < 0 {
        return None;
    }
    let lead = frame_pts_100ns.saturating_sub(audio_pts_100ns);
    if lead.abs() > MAX_AUDIO_DRIFT_100NS {
        return None;
    }
    if lead <= 0 {
        Some(0)
    } else {
        Some((lead as u64).saturating_mul(100))
    }
}

/// Parses `volume <0..=100>` percentage into `0.0..=1.0`.
pub fn parse_volume_command(line: &str) -> Option<Result<f32, String>> {
    let trimmed = line.trim();
    let (verb, arg) = trimmed.split_once(' ').unwrap_or((trimmed, ""));
    if !verb.eq_ignore_ascii_case("volume") {
        return None;
    }
    let arg = arg.trim();
    match arg.parse::<f32>() {
        Ok(pct) if pct.is_finite() && (0.0..=100.0).contains(&pct) => Some(Ok(pct / 100.0)),
        _ => Some(Err(arg.to_owned())),
    }
}

/// Parses `audio-auto-mute <true|false>` for concurrent-audio ducking/muting.
pub fn parse_audio_auto_mute_command(line: &str) -> Option<Result<bool, String>> {
    let trimmed = line.trim();
    let (verb, arg) = trimmed.split_once(' ').unwrap_or((trimmed, ""));
    if !verb.eq_ignore_ascii_case("audio-auto-mute") {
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
