# Bridge contract v1

Treat [Program.cs](../../src/WallpaperTurbo.AppRunner/Program.cs), [WallpaperService](../../src/WallpaperTurbo.UI/Services/WallpaperService.cs) and [WallpaperStartupCoordinator](../../src/WallpaperTurbo.UI/Services/WallpaperStartupCoordinator.cs) as the reference. Capture transcripts against both C# baselines before testing Rust. Code inspection alone does not establish installed behavior.

## Launch and adoption

WPF launches `WallpaperTurbo.AppRunner.exe --detach --wallpaper N --silent --pause-mode MODE [--software-decode] --mute-audio true|false [--pipe-name NAME] --ui-pid PID`. Also preserve positional index, `--stop`, `--pause-on-focus`, bare mute (true), `--vout VALUE`, `--vout=VALUE`, `--mem-diagnostics`, `--memory-diagnostics`, `--skip-desktop-attach` and `--pipe-name=NAME`. Launch indices are clamped. Swap indices are validated.

WPF creates `WallpaperTurbo_IPC_<uiPid>_<32 hex GUID digits>`. Fallback is `WallpaperTurbo_IPC_<enginePid>`. Allow 1–128 letters, digits, underscores, hyphens or dots. Keep per-launch isolation and restrict bridge access to the current user.

Use one duplex byte pipe connection per exchange, serialized server execution, UTF-8 lines without BOM, Windows CRLF on write. Accept LF. Trim the line, split at the first space, lowercase the verb and trim the remaining argument. Empty lines get no reply. Whitespace-only gives `error: empty command`. Unknown verbs give `error: unknown command: <lowercase verb>`. Client connect limit 150 ms, response limit 1500 ms. EOF maps to `error: timeout`, caught exceptions to `error: <message>`. Never interpret a timeout as confirmation.

| Request | Response and effect |
|---|---|
| `ping` | `pong` for liveness only |
| `is-ready [N]` | `loading` until first rendered frame, also on invalid or mismatched N. Then `ready` without N or `ready N` with matching integer |
| `swap N` | Reload manifest, use one-based bundled then user order. `success` acknowledges playback start. Require indexed readiness separately |
| `pause` | `success` sets host pause and pauses sessions |
| `play` | `success` clears host pause and resumes sessions |
| `mem` | Trim working set, log memory, return `success`. Never invoke during measurement |
| `layout MODE` | Apply Fill, Fit or Stretch to sessions and return `success` |
| `pause-mode MODE` | Maximized, Focused or None. Return `success`. None resumes unless host-paused |
| `mute BOOL` | Case-insensitive true or false sets audio mute, returns `success` |
| `ui-pid PID` | Positive signed 32-bit integer updates foreground exclusion, returns `success`. UI exit does not stop playback |

Match case-insensitive .NET Enum.TryParse behavior including numeric inputs. WPF maps its Disabled preference to the wire value None. Do not overload layout with monitor topology or change Focused into a fullscreen policy. Proposed extensions `capabilities` and `telemetry` are separate commands. On unknown command, disable extensions and retain v1.

### Observed exchanges

The installed 2.1.0 and Release 2.1.5 processes returned identical replies on 20 December 2026. The PID below stands for the harness process. These command checks ran separately from the fixture sweep. In particular, mem affects later working-set readings.

```text
ping               -> pong
is-ready           -> ready
is-ready 11        -> ready 11
is-ready 99        -> loading
layout Fill        -> success
pause-mode None    -> success
mute true          -> success
ui-pid <PID>       -> success
pause              -> success
play               -> success
swap 11            -> success
is-ready 11        -> ready 11
mem                -> success
pause-mode Maximized -> success
```

### Error fixtures

All entries below follow the literal prefix `error: `. Keep trimmed input in substitutions.

- Missing session manager for pause, play or layout gives `session manager not initialized`.
- Invalid arguments give `invalid layout mode. Use: stretch, fit, or fill`, `invalid pause mode: <arg>`, `invalid mute argument: <arg>` or `invalid ui pid: <arg>`.
- Swap failures give `invalid index format`, `session manager or window handle not initialized`, `manifest reload failed`, `invalid wallpaper index. Must be between 1 and <count>`, `video file not found: <path>`, `no active wallpaper sessions found` or `failed to complete hot-swap: <message>`.

## State and persistence

Under `%LOCALAPPDATA%\WallpaperTurbo`, the engine refreshes `active_state.json` on transitions and every 60 s. Example with synthetic values:

```json
{"ProcessId":1234,"ActiveWallpaperIndex":1,"ActiveWallpaperTitle":"Fixture","IsPlaying":true,"IsReady":true,"IpcPipeName":"WallpaperTurbo_IPC_1234","UpdatedAtUtc":"2026-12-19T10:00:00Z"}
```

Keep the v1 readers distinct. WallpaperStartupCoordinator skips its age check for an absent timestamp and uses five minutes when present. WallpaperService.ValidateStateFile requires UpdatedAtUtc and allows ten minutes. Always write the field. Replay absent, invalid, 4-, 6- and 11-minute cases through each reader. The supervisor must also reject a dead or mismatched PID, wrong engine path, stale launch pipe, invalid index and failed ping. Preserve first-frame checks with nominal 200 × 50 ms readiness budget (10 s, distinct from individual IPC waits). Test paused adoption, a late reply after swap and a UI reopen with a different PID.

WPF remains the settings writer in the bridge. Preserve JSON key casing, omitted defaults, unknown nested values, UTF-8 BOM input and backups. Write through a temporary sibling, flush and replace atomically. Recover malformed data without overwriting good copies.

| Store | Fields and invariants |
|---|---|
| appsettings.json | Theme, Layout, Language, PerformanceMode, PauseOnMaximized, MuteAudio, StartWithWindows, LastRunVersion, LastActiveWallpaperId, AutoStartWallpaperEngine, RememberLastWallpaper, GlassBackdrop, GlassOpacity, UseHardwareAcceleration, BatterySaverEnabled, LowPowerStaticPreview, GpuPreference |
| WallpaperManifest.json and WallpaperManifest.backup.json | wallpapers array with id, title, video, thumbnail, author, tags, playlists, resolution, fps, isUserImported, TagsDisplay. Preserve IDs, order, paths, Wallpapers media and sidecars, Thumbnails cache |
| recent_history.json | Most recent first, array of string IDs. Allow empty history. Ignore unresolved IDs during restore |
| updater_settings.json | AutoUpdateEnabled, CheckOnStartup, PendingInstallVersion, SkipStartupCheckOnce, ReleaseChannel |
| setup/update.json | schema_version, generated_at, version, channel, release_notes, installer_filename, download_url, sha256, file_size_bytes, min_supported_version, min_signature_required, publisher_signature, rollback_eligible |

Round-trip anonymized copies from each baseline, including old Techie settings, before enabling writes. Verify stable wallpaper identities across reorder and deletion. Deleting the last wallpaper must clear preview, telemetry and history. Preserve HKCU Run value WallpaperTurbo and migrate the existing per-executable DirectX GPU preference when the engine path changes.

- Store GlassOpacity as a fraction from 0 to 0.9. Read values in (0, 1] as fractions scaled by 100 and rounded, other finite values as rounded percentages. Clamp to 0–90. Test zero, 0.01, 0.9 and legacy 40.
- Preserve Core LayoutMode (default Fill) through UI entries that omit it. Retain MKV imports and verify unsupported-stream fallback separately from the 13 MP4 fixtures.
- Preserve WallpaperTurbo_UI_Mutex and WallpaperTurbo_AppRunner_Mutex, Inno AppId `{C7D4F608-9486-486A-BA60-DAFF6C2B3381}` and per-path values under `HKCU\Software\Microsoft\DirectX\UserGpuPreferences`. Extend WindowsProcessManager's hardcoded process list before shipping new executable names.
- Strip a leading UTF-8 BOM before JSON byte parsing. Preserve [PublisherSignature](../../src/WallpaperTurbo.Updater/Services/PublisherSignature.cs) verification with its embedded key, SHA-256, RSA PKCS#1 v1.5 and UTF-8 payload `WallpaperTurbo/v1|version|lowercase-channel|file-size-bytes|lowercase-sha256`. Verify the downloaded installer against the signed manifest.
