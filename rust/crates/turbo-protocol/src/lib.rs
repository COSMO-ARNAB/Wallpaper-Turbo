//! Wallpaper Turbo v1. See docs/rust-migration/COMPATIBILITY.md.
//! One UTF-8 request per connection, with CRLF included in the reply.
pub mod audio;
pub mod display;
pub mod policy;
use std::fmt;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Action {
    Swap(i32),
    Pause,
    Play,
    Trim,
    Layout(i32),
    PauseMode(i32),
    Mute(bool),
    UiPid(i32),
}

#[derive(Debug, PartialEq, Eq)]
pub enum Failure {
    NoSessionManager,
    NoWindowOrManager,
    ManifestReload,
    IndexRange(usize),
    MissingVideo(String),
    NoSessions,
    Swap(String),
    Other(String),
}
impl fmt::Display for Failure {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::NoSessionManager => f.write_str("session manager not initialized"),
            Self::NoWindowOrManager => {
                f.write_str("session manager or window handle not initialized")
            }
            Self::ManifestReload => f.write_str("manifest reload failed"),
            Self::IndexRange(n) => write!(f, "invalid wallpaper index. Must be between 1 and {n}"),
            Self::MissingVideo(path) => write!(f, "video file not found: {path}"),
            Self::NoSessions => f.write_str("no active wallpaper sessions found"),
            Self::Swap(message) => write!(f, "failed to complete hot-swap: {message}"),
            Self::Other(message) => f.write_str(message),
        }
    }
}

// C# Enum.TryParse accepts signed underlying values and comma-separated
// names (bitwise OR), including values with no declared member.
fn enum_value(arg: &str, names: [&str; 3]) -> Option<i32> {
    if let Ok(number) = arg.parse() {
        return Some(number);
    }
    arg.split(',').try_fold(0, |value, part| {
        let ordinal = names
            .iter()
            .position(|n| n.eq_ignore_ascii_case(part.trim()))?;
        Some(value | ordinal as i32)
    })
}

/// Supply only the index whose first frame has been confirmed. The engine
/// validates swap indices against its freshly reloaded manifest.
pub fn dispatch(
    line: &str,
    ready: Option<i32>,
    apply: impl FnOnce(Action) -> Result<(), Failure>,
) -> Option<String> {
    let line = line.trim_end_matches(['\r', '\n']);
    if line.is_empty() {
        return None;
    }
    let trimmed = line.trim();
    let (verb, arg) = trimmed.split_once(' ').unwrap_or((trimmed, ""));
    let arg = arg.trim();
    let error = |reason: &str| Some(format!("error: {reason}\r\n"));
    let action = match verb.to_lowercase().as_str() {
        "" => return error("empty command"),
        "ping" => return Some("pong\r\n".into()),
        "is-ready" => {
            return Some(match ready {
                Some(_) if arg.is_empty() => "ready\r\n".into(),
                Some(n) if arg.parse::<i32>() == Ok(n) => format!("ready {n}\r\n"),
                _ => "loading\r\n".into(),
            });
        }
        "pause" => Action::Pause,
        "play" => Action::Play,
        "mem" => Action::Trim,
        "swap" => match arg.parse() {
            Ok(n) => Action::Swap(n),
            Err(_) => return error("invalid index format"),
        },
        "layout" => match enum_value(arg, ["Fill", "Fit", "Stretch"]) {
            Some(n) => Action::Layout(n),
            None => return error("invalid layout mode. Use: stretch, fit, or fill"),
        },
        "pause-mode" => match enum_value(arg, ["Maximized", "Focused", "None"]) {
            Some(n) => Action::PauseMode(n),
            None => return error(&format!("invalid pause mode: {arg}")),
        },
        "mute" if arg.eq_ignore_ascii_case("true") => Action::Mute(true),
        "mute" if arg.eq_ignore_ascii_case("false") => Action::Mute(false),
        "mute" => return error(&format!("invalid mute argument: {arg}")),
        "ui-pid" => match arg.parse() {
            Ok(n) if n > 0 => Action::UiPid(n),
            _ => return error(&format!("invalid ui pid: {arg}")),
        },
        other => return error(&format!("unknown command: {other}")),
    };
    match apply(action) {
        Ok(()) => Some("success\r\n".into()),
        Err(reason) => error(&reason.to_string()),
    }
}
