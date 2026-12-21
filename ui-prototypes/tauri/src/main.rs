#![windows_subsystem = "windows"]
use base64::{Engine, engine::general_purpose::STANDARD};
use std::sync::Mutex;

#[tauri::command]
fn library() -> Result<Vec<(String, String)>, String> {
    preview_library::cards()
        .map(|(name, path)| {
            let data =
                std::fs::read(path).map_err(|_| "Run prepare.ps1 to create the local library.")?;
            Ok((
                name,
                format!("data:image/jpeg;base64,{}", STANDARD.encode(data)),
            ))
        })
        .collect()
}

#[tauri::command]
fn preview(
    window: tauri::WebviewWindow,
    state: tauri::State<'_, Mutex<preview_library::Preview>>,
    index: usize,
    settings: bool,
    paused: bool,
    layout: usize,
) -> Result<(), String> {
    let hwnd = window.hwnd().map_err(|e| e.to_string())?.0 as isize;
    state
        .lock()
        .map_err(|_| "Preview error")?
        .update(hwnd, index, settings, paused, layout)
}
#[tauri::command]
fn material() -> String {
    preview_library::material()
}
fn main() {
    tauri::Builder::default()
        .manage(Mutex::new(preview_library::Preview::default()))
        .invoke_handler(tauri::generate_handler![library, preview, material])
        .run(tauri::generate_context!())
        .expect("WebView2 host failed");
}
