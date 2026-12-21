#![windows_subsystem = "windows"]
mod controls;
use controls::Controls;
use std::{cell::RefCell, rc::Rc};
use windows::{
    Win32::{
        Foundation::HWND,
        Graphics::{DirectComposition::*, Dxgi::*},
    },
    core::IUnknown,
};
use windows_canvas::{ColorF, GpuDevice, Rect};
use windows_sys::Win32::{
    Foundation::RECT,
    System::Com::*,
    UI::{
        HiDpi::*,
        Input::KeyboardAndMouse::{GetKeyState, VK_LBUTTON, VK_SHIFT},
        WindowsAndMessaging::*,
    },
};
use windows_text::TextFormat;
use windows_window::{Window, run_with};

fn rect(x: f32, y: f32, w: f32, h: f32) -> Rect {
    Rect {
        left: x,
        top: y,
        right: x + w,
        bottom: y + h,
    }
}

const SETTINGS: usize = 52;
const TITLES: usize = 53;
const PLAY: usize = 54;
const FIT: usize = 55;
const FIRST_ID: usize = 100;

const MIN_CLIENT_W: f32 = 760.;
const MIN_CLIENT_H: f32 = 520.;

#[derive(Clone, Default)]
struct View {
    focus: usize,
    focus_pending: bool,
    selected: usize,
    settings: bool,
    paused: bool,
    layout: usize,
    captions_off: bool,
    offset: f32,
    width: f32,
    height: f32,
    dirty: bool,
    scale: f32,
}

impl View {
    fn tile(&self) -> (f32, f32) {
        let w = ((self.width - 400.) / 4.).max(60.);
        (w, w * 9. / 16. + if self.captions_off { 16. } else { 46. })
    }
    fn label(&self, id: usize) -> &'static str {
        match id {
            SETTINGS if self.settings => "Preview",
            SETTINGS => "Settings",
            TITLES if self.captions_off => "Show titles",
            TITLES => "Hide titles",
            PLAY if self.paused => "Play (P)",
            PLAY => "Pause (P)",
            FIT => [
                "Layout · Fill (F)",
                "Layout · Fit (F)",
                "Layout · Stretch (F)",
            ][self.layout],
            _ => unreachable!(),
        }
    }
    fn bounds(&self, id: usize) -> Rect {
        if id < SETTINGS {
            let (w, h) = self.tile();
            rect(
                24. + (id % 4) as f32 * (w + 16.),
                84. + (id / 4) as f32 * h - self.offset,
                w,
                h - 16.,
            )
        } else if id == SETTINGS {
            rect(self.width - 112., 20., 88., 40.)
        } else {
            rect(
                self.width - 296.,
                [132., 182., 226.][id - TITLES],
                272.,
                44.,
            )
        }
    }
    fn max_offset(&self) -> f32 {
        let (_, h) = self.tile();
        (13. * h + 84. - self.height).max(0.)
    }
    fn focus_on(&mut self, id: usize, scroll: bool) {
        self.focus = id;
        self.focus_pending = true;
        if scroll && id < SETTINGS {
            let bounds = self.bounds(id);
            if bounds.top < 84. {
                self.offset += bounds.top - 84.;
            } else if bounds.bottom > self.height - 4. {
                self.offset += bounds.bottom - self.height + 4.;
            }
            self.offset = self.offset.clamp(0., self.max_offset());
        }
        self.dirty = true;
    }
    fn tab(&mut self, reverse: bool) {
        let last = if self.settings { FIT } else { SETTINGS };
        let next = match (self.focus, reverse) {
            (id, true) if id < SETTINGS => last,
            (id, false) if id < SETTINGS => SETTINGS,
            (SETTINGS, true) => self.selected,
            (id, false) if id == last => self.selected,
            (id, true) => id - 1,
            (id, false) => id + 1,
        };
        self.focus_on(next, true);
    }
    fn activate(&mut self, id: usize) {
        match id {
            SETTINGS => self.settings = !self.settings,
            TITLES => self.captions_off = !self.captions_off,
            PLAY => self.paused = !self.paused,
            FIT => self.layout = (self.layout + 1) % 3,
            _ => self.selected = id,
        }
        self.focus_on(id, true);
    }
    fn input(
        &mut self,
        hwnd: windows_sys::Win32::Foundation::HWND,
        msg: u32,
        key: usize,
        pos: isize,
    ) -> Option<isize> {
        match msg {
            // Release the composition tree and thumbnail before destroying the HWND.
            WM_CLOSE => {
                windows_window::quit();
                return Some(0);
            }
            WM_GETMINMAXINFO if pos != 0 => {
                let dpi = (self.scale * 96.).round().max(96.) as u32;
                let mut frame = RECT {
                    left: 0,
                    top: 0,
                    right: (MIN_CLIENT_W * self.scale).ceil() as i32,
                    bottom: (MIN_CLIENT_H * self.scale).ceil() as i32,
                };
                unsafe {
                    if !hwnd.is_null() {
                        let style = GetWindowLongW(hwnd, GWL_STYLE) as u32;
                        let ex_style = GetWindowLongW(hwnd, GWL_EXSTYLE) as u32;
                        AdjustWindowRectExForDpi(&mut frame, style, 0, ex_style, dpi);
                    }
                    let info = &mut *(pos as *mut MINMAXINFO);
                    info.ptMinTrackSize.x = frame.right - frame.left;
                    info.ptMinTrackSize.y = frame.bottom - frame.top;
                }
                return Some(0);
            }
            WM_DPICHANGED if pos != 0 && !hwnd.is_null() => {
                let suggested = unsafe { *(pos as *const RECT) };
                self.scale = ((key & 0xffff) as f32 / 96.).max(0.5);
                unsafe {
                    SetWindowPos(
                        hwnd,
                        std::ptr::null_mut(),
                        suggested.left,
                        suggested.top,
                        suggested.right - suggested.left,
                        suggested.bottom - suggested.top,
                        SWP_NOZORDER | SWP_NOACTIVATE,
                    );
                }
                self.dirty = true;
                return Some(0);
            }
            WM_MOUSEWHEEL => self.offset -= (key >> 16) as i16 as f32 * 0.7,
            WM_COMMAND => {
                let id = (key & 0xffff).checked_sub(FIRST_ID)?;
                if id > FIT || (id > SETTINGS && !self.settings) {
                    return None;
                }
                match (key >> 16) as u32 {
                    BN_CLICKED => self.activate(id),
                    BN_SETFOCUS => {
                        // Do not scroll a partially visible tile away before WM_LBUTTONUP completes a click.
                        let mouse_down = unsafe { GetKeyState(VK_LBUTTON as i32) < 0 };
                        if self.focus == id && mouse_down {
                            return Some(0);
                        }
                        self.focus_on(id, !mouse_down);
                        self.focus_pending = false;
                    }
                    _ => return None,
                }
            }
            WM_SETFOCUS => self.focus_on(self.focus, false),
            WM_KEYDOWN => match key {
                9 => self.tab(unsafe { GetKeyState(VK_SHIFT as i32) < 0 }),
                13 | 32 if self.focus >= SETTINGS => self.activate(self.focus),
                32 if self.settings => self.captions_off = !self.captions_off,
                13 | 32 => self.activate(self.focus),
                35 => self.activate(51),
                36 => self.activate(0),
                37..=40 => {
                    let delta = match key {
                        37 => -1,
                        38 => -4,
                        39 => 1,
                        _ => 4,
                    };
                    self.activate((self.selected as i32 + delta).clamp(0, 51) as usize);
                }
                80 => self.paused = !self.paused,
                70 => self.layout = (self.layout + 1) % 3,
                83 => {
                    self.settings = !self.settings;
                    self.focus_on(self.selected, true);
                }
                27 => {
                    self.settings = false;
                    self.focus_on(self.selected, true);
                }
                _ => return None,
            },
            WM_PAINT | WM_SIZE => {
                self.dirty = true;
                return None;
            }
            _ => return None,
        }
        self.dirty = true;
        Some(0)
    }
}

fn main() -> Result<(), Box<dyn std::error::Error>> {
    // WIC needs COM on the drawing thread.
    if unsafe { CoInitializeEx(std::ptr::null(), COINIT_APARTMENTTHREADED as u32) } < 0 {
        return Err("COM initialization failed".into());
    }
    // windows-canvas caches its WIC factory in thread-local storage.
    // Keep the apartment alive through TLS destruction on the process main thread.
    show()
}

fn show() -> Result<(), Box<dyn std::error::Error>> {
    let cards: Vec<_> = preview_library::cards().collect();
    if cards.iter().any(|(_, p)| !p.is_file()) {
        return Err("Run prepare.ps1 to create the local library.".into());
    }
    // Set awareness on the UI thread before constructing its first HWND.
    unsafe {
        SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    }
    let initial_scale = unsafe { GetDpiForSystem() } as f32 / 96.;
    let state = Rc::new(RefCell::new(View {
        scale: initial_scale,
        dirty: true,
        focus_pending: true,
        ..View::default()
    }));
    let input = state.clone();
    let window = Window::new("Wallpaper Turbo · Minimal")
        .no_redirection_bitmap()
        .client_size(
            (1120. * initial_scale) as i32,
            (760. * initial_scale) as i32,
        )
        .on_message(move |h, m, w, l| input.try_borrow_mut().ok()?.input(h, m, w, l))
        .create()?;
    let mut controls = Controls::new(window.hwnd(), &cards)?;
    let device = GpuDevice::new_or_warp()?;
    let (init_w, init_h) = window.client_size();
    let mut chain = device.create_swap_chain(init_w.max(1) as u32, init_h.max(1) as u32)?;
    let _scene = unsafe {
        let comp: IDCompositionDevice = DCompositionCreateDevice(None::<&IDXGIDevice>)?;
        let target = comp.CreateTargetForHwnd(HWND(window.hwnd()), true)?;
        let visual = comp.CreateVisual()?;
        let content = chain.to_interface::<IUnknown>()?;
        visual.SetContent(&content)?;
        target.SetRoot(&visual)?;
        comp.Commit()?;
        (comp, target, visual)
    };
    let mut preview = preview_library::Preview::default();
    let alpha = if preview_library::material() == "solid" {
        255
    } else {
        175
    };
    let images = cards
        .iter()
        .map(|(_, p)| chain.load_bitmap(p))
        .collect::<windows_canvas::Result<Vec<_>>>()?;
    let title = TextFormat::new("Segoe UI Semibold", 26.);
    let text = TextFormat::new("Segoe UI", 15.);
    let white = chain.create_solid_brush(ColorF::from_rgb8(238, 241, 247))?;
    let accent = chain.create_solid_brush(ColorF::from_rgb8(157, 215, 252))?;
    let track_thumb = chain.create_solid_brush(ColorF::from_rgba8(238, 241, 247, 92))?;
    run_with(|| {
        let (width, height) = window.client_size();
        let mut view = state.borrow_mut();
        if !view.dirty || width < 1 || height < 1 {
            return Ok(false);
        }
        view.dirty = false;
        if (chain.width(), chain.height()) != (width as u32, height as u32) {
            chain.resize(width as u32, height as u32)?;
        }
        // The HWND is owned by window throughout this callback.
        let dpi = unsafe { GetDpiForWindow(window.hwnd()) }.max(1) as f32;
        chain.set_dpi(dpi, dpi);
        view.scale = dpi / 96.;
        view.width = width as f32 / view.scale;
        view.height = height as f32 / view.scale;
        let (w, h) = view.tile();
        let max_offset = view.max_offset();
        view.offset = view.offset.clamp(0., max_offset);
        let panel = view.width - 296.;
        {
            let d = chain.begin_draw()?;
            d.clear(ColorF::from_rgba8(28, 31, 38, alpha));
            d.draw_text("Library", &title, &rect(24., 20., 200., 44.), &white);
            d.draw_text(
                view.label(SETTINGS),
                &text,
                &rect(view.width - 96., 29., 72., 24.),
                &accent,
            );
            d.with_clip(
                &rect(20., 80., (panel - 40.).max(1.), view.height.max(81.) - 80.),
                || {
                    for (i, (name, _)) in cards.iter().enumerate() {
                        let bounds = view.bounds(i);
                        let (x, y) = (bounds.left, bounds.top);
                        if y > view.height || y + h < 80. {
                            continue;
                        }
                        d.draw_bitmap(&images[i], &rect(x, y, w, w * 9. / 16.), 1.);
                        if i == view.selected {
                            d.draw_rect(
                                &rect(x - 2., y - 2., w + 4., w * 9. / 16. + 4.),
                                &accent,
                                2.,
                            )
                        }
                        if i == view.focus {
                            d.draw_rect(
                                &rect(x + 3., y + 3., w - 6., w * 9. / 16. - 6.),
                                &white,
                                2.,
                            );
                        }
                        if !view.captions_off {
                            d.draw_text(
                                name,
                                &text,
                                &rect(x, y + w * 9. / 16. + 5., w, 24.),
                                &white,
                            )
                        }
                    }
                },
            );
            if max_offset > 0. {
                let track_h = (view.height - 96.).max(24.);
                let content_h = (view.height - 80.) + max_offset;
                let thumb_h = ((view.height - 80.) / content_h * track_h).clamp(28., track_h);
                let thumb_y = 84. + (view.offset / max_offset) * (track_h - thumb_h);
                d.fill_rect(&rect(panel - 16., thumb_y, 4., thumb_h), &track_thumb);
            }
            if view.settings {
                d.draw_text("Settings", &title, &rect(panel, 84., 270., 40.), &white);
                for id in TITLES..=FIT {
                    d.draw_text(
                        view.label(id),
                        &text,
                        &rect(panel + 12., view.bounds(id).top + 11., 248., 24.),
                        &accent,
                    );
                }
            } else {
                d.draw_bitmap(&images[view.selected], &rect(panel, 84., 272., 153.), 1.);
                d.draw_text(
                    &cards[view.selected].0,
                    &title,
                    &rect(panel, 255., 272., 44.),
                    &white,
                );
            }
            if view.focus >= SETTINGS {
                d.draw_rect(&view.bounds(view.focus), &white, 2.);
            }
        }
        if !chain.present()? {
            windows_window::quit()
        }
        let focus_pending = std::mem::take(&mut view.focus_pending);
        let snapshot = view.clone();
        drop(view);
        // Drop the RefCell borrow before Win32 focus or layout updates dispatch messages.
        controls.sync(&snapshot, focus_pending);
        if let Err(err) = preview.update(
            window.hwnd() as isize,
            snapshot.selected,
            snapshot.settings,
            snapshot.paused,
            snapshot.layout,
        ) {
            eprintln!("{err}");
            windows_window::quit()
        }
        Ok(false)
    })?;
    Ok(())
}

#[test]
fn keyboard_focus_follows_visible_controls() {
    let mut view = View {
        width: 1120.,
        height: 760.,
        scale: 1.,
        ..View::default()
    };
    view.input(std::ptr::null_mut(), WM_KEYDOWN, 35, 0);
    assert_eq!((view.selected, view.focus), (51, 51));
    assert!(view.offset > 0.);
    view.tab(false);
    assert_eq!(view.focus, SETTINGS);
    view.input(std::ptr::null_mut(), WM_KEYDOWN, 13, 0);
    assert!(view.settings);
    view.tab(false);
    assert_eq!(view.focus, TITLES);
    view.input(std::ptr::null_mut(), WM_KEYDOWN, 32, 0);
    assert!(view.captions_off);
    view.tab(true);
    assert_eq!(view.focus, SETTINGS);
    view.tab(true);
    assert_eq!(view.focus, 51);
    view.tab(true);
    assert_eq!(view.focus, FIT);
    view.input(std::ptr::null_mut(), WM_KEYDOWN, 27, 0);
    assert_eq!(view.focus, 51);
    assert!(!view.settings);
    view.input(std::ptr::null_mut(), WM_KEYDOWN, 36, 0);
    assert_eq!((view.selected, view.offset), (0, 0.));
}

#[test]
fn keyboard_navigation() {
    let mut view = View {
        width: 1120.,
        height: 760.,
        scale: 1.,
        ..Default::default()
    };
    for _ in 0..55 {
        view.input(std::ptr::null_mut(), WM_KEYDOWN, 39, 0);
    }
    assert_eq!(view.selected, 51);
    assert!(view.offset > 0.);
    for key in [83, 32, 80, 70, 27] {
        view.input(std::ptr::null_mut(), WM_KEYDOWN, key, 0);
    }
    assert!(!view.settings && view.captions_off && view.paused);
    assert_eq!(view.layout, 1);
    for _ in 0..14 {
        view.input(std::ptr::null_mut(), WM_KEYDOWN, 38, 0);
    }
    assert_eq!(view.selected, 0);
}

#[test]
fn minimum_window_fits_four_columns_without_clipping() {
    let mut view = View {
        width: MIN_CLIENT_W,
        height: MIN_CLIENT_H,
        scale: 1.25,
        ..Default::default()
    };
    let mut minmax = MINMAXINFO::default();
    assert_eq!(
        view.input(
            std::ptr::null_mut(),
            WM_GETMINMAXINFO,
            0,
            std::ptr::from_mut(&mut minmax) as isize,
        ),
        Some(0)
    );
    assert_eq!(minmax.ptMinTrackSize.x, (MIN_CLIENT_W * 1.25).ceil() as i32);
    assert_eq!(minmax.ptMinTrackSize.y, (MIN_CLIENT_H * 1.25).ceil() as i32);
    let col4 = view.bounds(3);
    let clip_right = 20. + (view.width - 336.);
    assert!(col4.right <= clip_right);
}
