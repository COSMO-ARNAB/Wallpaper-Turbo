// The upstream renderer owns the lower DirectComposition visual.
#[unsafe(no_mangle)]
pub extern "C" fn attach(hwnd: isize) -> bool {
    rf_glass::attach(hwnd, true)
}
#[unsafe(no_mangle)]
pub extern "C" fn running(hwnd: isize) -> bool {
    matches!(rf_glass::state(hwnd), rf_glass::GlassState::Running)
}
#[unsafe(no_mangle)]
pub extern "C" fn detach(hwnd: isize) {
    rf_glass::detach(hwnd)
}
