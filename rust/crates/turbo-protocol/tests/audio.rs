use turbo_protocol::audio::*;

#[test]
fn audio_policy_respects_mute_pause_and_concurrent_sessions() {
    let mut p = AudioPolicy::default();
    assert!(p.effective_muted());
    assert_eq!(p.effective_volume(), 0.0);

    p.user_muted = false;
    p.set_volume(0.6);
    assert!(!p.effective_muted());
    assert!((p.effective_volume() - 0.6).abs() < 1e-6);

    // Concurrent audio from another app mutes wallpaper cleanly while policy enabled.
    p.other_app_playing = true;
    assert!(p.effective_muted());
    assert_eq!(p.effective_volume(), 0.0);

    // Disabling auto-mute unmutes even while other app plays.
    p.auto_mute_concurrent = false;
    assert!(!p.effective_muted());

    // Playback pause always mutes regardless of user mute/auto-mute.
    p.playback_paused = true;
    assert!(p.effective_muted());

    // Clamping and NaN safety.
    p.set_volume(1.5);
    assert_eq!(p.volume, 1.0);
    p.set_volume(-0.2);
    assert_eq!(p.volume, 0.0);
    p.set_volume(f32::NAN);
    assert_eq!(p.volume, 1.0);
}

#[test]
fn audio_clock_sync_computes_wait_and_rejects_large_drift() {
    assert_eq!(audio_sync_wait_ns(1_000_000, -1), None);
    // Video 16.6ms ahead of audio -> wait 16.6ms.
    assert_eq!(audio_sync_wait_ns(1_166_000, 1_000_000), Some(16_600_000));
    // Video behind audio -> present immediately (0 wait).
    assert_eq!(audio_sync_wait_ns(950_000, 1_000_000), Some(0));
    // Large jump (> 2s) -> fall back to wall clock.
    assert_eq!(audio_sync_wait_ns(50_000_000, 1_000_000), None);
}

#[test]
fn volume_and_auto_mute_command_parsers() {
    assert_eq!(parse_volume_command("volume 50"), Some(Ok(0.5)));
    assert_eq!(parse_volume_command("VOLUME 0\r\n"), Some(Ok(0.0)));
    assert_eq!(parse_volume_command("volume 100"), Some(Ok(1.0)));
    assert_eq!(parse_volume_command("volume 101"), Some(Err("101".into())));
    assert_eq!(parse_volume_command("volume -5"), Some(Err("-5".into())));
    assert_eq!(parse_volume_command("mute true"), None);

    assert_eq!(
        parse_audio_auto_mute_command("audio-auto-mute true"),
        Some(Ok(true))
    );
    assert_eq!(
        parse_audio_auto_mute_command("AUDIO-AUTO-MUTE false"),
        Some(Ok(false))
    );
    assert_eq!(
        parse_audio_auto_mute_command("audio-auto-mute yes"),
        Some(Err("yes".into()))
    );
    assert_eq!(parse_audio_auto_mute_command("mute false"), None);
}
