use rf_glass as glass;

#[unsafe(no_mangle)]
pub extern "C" fn start_glass(hwnd: isize) -> i32 {
    glass::take_frame(hwnd);
    glass::attach(hwnd, true) as i32
}

#[unsafe(no_mangle)]
pub extern "C" fn poll_glass(hwnd: isize, draw: extern "C" fn(*const u8, u32, u32)) -> i32 {
    match glass::state(hwnd) {
        glass::GlassState::Running => {
            if let Some((_, w, h, pixels)) = glass::take_frame(hwnd) {
                draw(pixels.as_ptr(), w, h);
            }
            1
        }
        glass::GlassState::Starting => 0,
        _ => -1,
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn stop_glass(hwnd: isize) {
    glass::detach(hwnd);
    glass::take_frame(hwnd);
}
