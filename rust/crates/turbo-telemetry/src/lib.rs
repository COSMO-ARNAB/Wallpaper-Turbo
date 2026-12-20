#[test]
fn uses_pts_instead_of_display_ticks() {
    let mut clock = Clock::default();
    assert_eq!(clock.deadline(800_000), 0);
    assert_eq!(clock.deadline(1_133_333), 333_333);
    assert_eq!(clock.deadline(1_466_667), 666_667);
}

#[derive(Default)]
pub struct Clock {
    first: Option<i64>,
    last: u64,
    offset: u64,
}
impl Clock {
    /// Normalize source timestamps (100 ns ticks) without rounding the rate per frame.
    pub fn deadline(&mut self, pts: i64) -> u64 {
        let start = *self.first.get_or_insert(pts);
        let relative = pts.saturating_sub(start).max(0) as u64;
        self.last = self.last.max(self.offset.saturating_add(relative));
        self.last
    }
    pub fn rewind(&mut self, last_duration: u64) {
        self.offset = self.last.saturating_add(last_duration);
        self.first = None;
    }
}
#[test]
fn rewind_preserves_last_frame_time() {
    let mut c = Clock::default();
    assert_eq!(c.deadline(-1), 0);
    assert_eq!(c.deadline(399999), 400000);
    assert_eq!(c.deadline(398000), 400000);
    c.rewind(400000);
    assert_eq!(c.deadline(0), 800000);
}
