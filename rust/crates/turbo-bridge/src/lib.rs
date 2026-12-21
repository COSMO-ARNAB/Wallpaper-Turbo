use serde_json::Value;
use std::{
    env, fs,
    io::{self, Write},
    path::{Path, PathBuf},
    ptr::null,
    time::Duration,
};
use windows_sys::Win32::{Foundation::*, Storage::FileSystem::*, System::Threading::*};
pub type Result<T> = std::result::Result<T, Box<dyn std::error::Error>>;
pub fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain([0]).collect()
}
pub fn dir() -> PathBuf {
    env::current_exe().unwrap().parent().unwrap().to_owned()
}
pub fn root() -> PathBuf {
    if cfg!(feature = "sandbox") {
        return dir().join("test-state");
    }
    PathBuf::from(env::var_os("LOCALAPPDATA").expect("LOCALAPPDATA")).join("WallpaperTurbo")
}
pub fn name(s: &str) -> String {
    if cfg!(feature = "sandbox") {
        format!("TestPhase2_{s}")
    } else {
        s.to_owned()
    }
}
pub const ENGINE: &str = "WallpaperTurbo_AppRunner_Mutex";
pub const SUPERVISOR: &str = "WallpaperTurbo_Supervisor_Mutex";
pub const STOP: &str = "WallpaperTurbo_Supervisor_Stop";
pub struct Handle(pub HANDLE);
impl Drop for Handle {
    fn drop(&mut self) {
        unsafe {
            CloseHandle(self.0);
        }
    }
}
impl Handle {
    pub fn unique(key: &str, mutex: bool) -> Result<Self> {
        Self::create(key, mutex, true)
    }
    pub fn auto_event(key: &str) -> Result<Self> {
        Self::create(key, false, false)
    }
    fn create(key: &str, mutex: bool, manual: bool) -> Result<Self> {
        let s = wide(&name(key));
        unsafe {
            SetLastError(0);
            let raw = if mutex {
                CreateMutexW(null(), 1, s.as_ptr())
            } else {
                CreateEventW(null(), manual.into(), 0, s.as_ptr())
            };
            let err = GetLastError();
            if raw.is_null() {
                return Err(io::Error::from_raw_os_error(err as i32).into());
            }
            let h = Self(raw);
            if err == ERROR_ALREADY_EXISTS {
                return Err(format!("{key} already active").into());
            }
            Ok(h)
        }
    }
    pub fn signal(key: &str) -> Result<()> {
        unsafe {
            let h = OpenEventW(EVENT_MODIFY_STATE, 0, wide(key).as_ptr());
            if h.is_null() {
                return Err(io::Error::last_os_error().into());
            }
            if SetEvent(Self(h).0) == 0 {
                return Err(io::Error::last_os_error().into());
            }
        }
        Ok(())
    }
    pub fn stopped(&self) -> bool {
        unsafe { WaitForSingleObject(self.0, 0) == WAIT_OBJECT_0 }
    }
}
pub fn value(key: &str) -> Option<String> {
    let mut args = env::args().skip(1);
    while let Some(a) = args.next() {
        if a == key {
            return args.next();
        }
        if let Some(v) = a.strip_prefix(&format!("{key}=")) {
            return Some(v.into());
        }
    }
    None
}
pub fn flag(key: &str) -> bool {
    env::args().any(|s| s.eq_ignore_ascii_case(key))
}
pub fn positional_index() -> Option<i32> {
    let mut args = env::args().skip(1);
    while let Some(a) = args.next() {
        if matches!(
            a.to_ascii_lowercase().as_str(),
            "--wallpaper"
                | "--wallpaper-id"
                | "--pause-mode"
                | "--ui-pid"
                | "--pipe-name"
                | "--vout"
                | "--layout"
        ) {
            let _ = args.next();
            continue;
        }
        if a.eq_ignore_ascii_case("--mute-audio") {
            continue;
        }
        if let Ok(n) = a.parse::<i32>() {
            return Some(n);
        }
    }
    None
}
pub fn pipe_from(raw: Option<String>) -> Result<String> {
    let s = raw.unwrap_or_else(|| format!("WallpaperTurbo_IPC_{}", std::process::id()));
    if s.is_empty()
        || s.len() > 128
        || !s
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b"_-.".contains(&b))
    {
        return Err("invalid pipe".into());
    }
    Ok(s)
}
pub fn pipe() -> Result<String> {
    pipe_from(value("--pipe-name"))
}
pub fn json(path: &Path) -> Result<Value> {
    let bytes = fs::read(path)?;
    Ok(serde_json::from_slice(
        bytes.strip_prefix(&[239, 187, 191]).unwrap_or(&bytes),
    )?)
}
pub fn state_path() -> PathBuf {
    root().join("active_state.json")
}
pub fn save(path: &Path, obj: &Value) -> Result<()> {
    let temp = path.with_extension(format!("{}.tmp", std::process::id()));
    let bytes = serde_json::to_vec(obj)?;
    {
        let mut file = fs::File::create(&temp)?;
        file.write_all(&bytes)?;
        file.sync_all()?;
    }
    let src = wide(&temp.to_string_lossy());
    let dst = wide(&path.to_string_lossy());
    let mut last_err = None;
    for attempt in 0..5 {
        let ok = unsafe {
            MoveFileExW(
                src.as_ptr(),
                dst.as_ptr(),
                MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH,
            )
        };
        if ok != 0 {
            return Ok(());
        }
        let err = io::Error::last_os_error();
        last_err = Some(err);
        if attempt < 4 {
            std::thread::sleep(Duration::from_millis(10));
        }
    }
    let _ = fs::remove_file(&temp);
    Err(last_err.unwrap().into())
}
#[derive(Clone)]
pub struct Entry {
    pub id: String,
    pub title: String,
    pub path: PathBuf,
    pub layout: i32,
}
pub fn library() -> Result<Vec<Entry>> {
    let mut entries = Vec::new();
    for file in [
        dir().join("Assets/WallpaperManifest.json"),
        root().join("WallpaperManifest.json"),
    ] {
        if !file.try_exists()? {
            continue;
        }
        let doc = json(&file)?;
        let items = doc
            .get("wallpapers")
            .or_else(|| doc.get("Wallpapers"))
            .and_then(Value::as_array)
            .ok_or("invalid manifest")?;
        for item in items {
            let field = |k: &str| {
                item.as_object()
                    .and_then(|o| o.iter().find(|(key, _)| key.eq_ignore_ascii_case(k)))
                    .and_then(|(_, v)| v.as_str())
                    .unwrap_or("")
            };
            let layout = match field("layoutMode").to_ascii_lowercase().as_str() {
                "fit" | "1" => 1,
                "stretch" | "2" => 2,
                _ => 0,
            };
            entries.push(Entry {
                id: field("id").into(),
                title: field("title").into(),
                path: dir().join(field("video")),
                layout,
            });
        }
    }
    Ok(entries)
}
pub fn item(index: i32, id: Option<&str>) -> Result<(i32, Entry)> {
    let entries = library()?;
    let n = match id.filter(|s| !s.is_empty()) {
        Some(key) => entries
            .iter()
            .position(|e| e.id.eq_ignore_ascii_case(key))
            .ok_or("wallpaper ID no longer exists")?,
        None => (index.max(1) as usize - 1).min(entries.len().saturating_sub(1)),
    };
    Ok((
        n as i32 + 1,
        entries.into_iter().nth(n).ok_or("empty library")?,
    ))
}
pub fn now() -> String {
    let mut t = SYSTEMTIME::default();
    unsafe {
        windows_sys::Win32::System::SystemInformation::GetSystemTime(&mut t);
    }
    format!(
        "{:04}-{:02}-{:02}T{:02}:{:02}:{:02}.{:03}Z",
        t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond, t.wMilliseconds
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json as j;

    #[test]
    fn save_replaces_atomically_and_json_strips_utf8_bom() {
        let dir = env::temp_dir().join(format!("wt-bridge-test-{}", std::process::id()));
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join("state.json");
        save(&path, &j!({"ProcessId": 1, "IsReady": false})).unwrap();
        save(&path, &j!({"ProcessId": 2, "IsReady": true})).unwrap();
        let parsed = json(&path).unwrap();
        assert_eq!(parsed["ProcessId"], 2);
        assert_eq!(parsed["IsReady"], true);
        let bom_path = dir.join("bom.json");
        let mut raw = vec![0xEF, 0xBB, 0xBF];
        raw.extend_from_slice(br#"{"ok":true}"#);
        fs::write(&bom_path, raw).unwrap();
        assert_eq!(json(&bom_path).unwrap()["ok"], true);
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn pipe_validation_matches_v1_contract() {
        assert_eq!(
            pipe_from(Some("WallpaperTurbo_IPC_12_ab.-".into())).unwrap(),
            "WallpaperTurbo_IPC_12_ab.-"
        );
        assert!(pipe_from(Some("".into())).is_err());
        assert!(pipe_from(Some("a".repeat(129))).is_err());
        assert!(pipe_from(Some(r"bad\pipe".into())).is_err());
        assert!(pipe_from(Some("has space".into())).is_err());
    }
}
