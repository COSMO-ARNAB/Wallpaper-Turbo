type Frame = (isize, u32, u32, Vec<u8>);
static LATEST: std::sync::Mutex<Option<Frame>> = std::sync::Mutex::new(None);

fn publish_frame(hwnd: isize, width: u32, height: u32, pixels: Vec<u8>) {
    if let Ok(mut slot) = LATEST.lock() {
        *slot = Some((hwnd, width, height, pixels));
    }
}

pub fn take_frame(hwnd: isize) -> Option<Frame> {
    LATEST.lock().ok()?.take().filter(|f| f.0 == hwnd)
}
