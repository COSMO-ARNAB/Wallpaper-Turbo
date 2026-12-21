#![windows_subsystem = "windows"]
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
    System::Com::*,
    UI::{HiDpi::*, WindowsAndMessaging::*},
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

#[derive(Default)]
struct View {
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
    fn input(&mut self, msg: u32, key: usize, pos: isize) -> Option<isize> {
        let (w, h) = self.tile();
        match msg {
            // Release the composition tree and thumbnail before destroying the HWND.
            WM_CLOSE => {
                windows_window::quit();
                return Some(0);
            }
            WM_MOUSEWHEEL => self.offset -= (key >> 16) as i16 as f32 * 0.7,
            WM_KEYDOWN => match key {
                37 | 38 | 39 | 40 => {
                    let delta = match key {
                        37 => -1,
                        38 => -4,
                        39 => 1,
                        _ => 4,
                    };
                    self.selected = (self.selected as i32 + delta).clamp(0, 51) as usize;
                    let top = (self.selected / 4) as f32 * h;
                    self.offset = self.offset.min(top).max(top + h - self.height + 88.);
                }
                80 => self.paused = !self.paused,
                70 => self.layout = (self.layout + 1) % 3,
                83 => self.settings = !self.settings,
                27 => self.settings = false,
                32 if self.settings => self.captions_off = !self.captions_off,
                _ => return None,
            },
            WM_LBUTTONDOWN => {
                let x = pos as i16 as f32 / self.scale;
                let y = (pos >> 16) as i16 as f32 / self.scale;
                if x >= self.width - 136. && x < self.width - 24. && (20.0..60.0).contains(&y) {
                    self.settings = !self.settings;
                } else if self.settings
                    && x >= self.width - 296.
                    && x < self.width - 24.
                    && (132.0..176.0).contains(&y)
                {
                    self.captions_off = !self.captions_off;
                } else if self.settings && x >= self.width - 296. && (182.0..270.0).contains(&y) {
                    if y < 226. {
                        self.paused = !self.paused
                    } else {
                        self.layout = (self.layout + 1) % 3
                    }
                } else if x >= 24. && y >= 84. {
                    let col = ((x - 24.) / (w + 16.)) as usize;
                    let row = ((y - 84. + self.offset) / h) as usize;
                    if col < 4
                        && row < 13
                        && (x - 24.) % (w + 16.) < w
                        && (y - 84. + self.offset) % h < h - 16.
                    {
                        self.selected = row * 4 + col;
                    }
                }
            }
            WM_DPICHANGED | WM_PAINT | WM_SIZE => {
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
        ..View::default()
    }));
    let input = state.clone();
    let window = Window::new("Wallpaper Turbo · Minimal")
        .no_redirection_bitmap()
        .client_size(
            (1120. * initial_scale) as i32,
            (760. * initial_scale) as i32,
        )
        .on_message(move |_, m, w, l| input.try_borrow_mut().ok()?.input(m, w, l))
        .create()?;
    let device = GpuDevice::new_or_warp()?;
    let mut chain = device.create_swap_chain(1120, 760)?;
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
        view.offset = view.offset.clamp(0., (13. * h + 84. - view.height).max(0.));
        let panel = view.width - 296.;
        {
            let d = chain.begin_draw()?;
            d.clear(ColorF::from_rgba8(28, 31, 38, alpha));
            d.draw_text("Library", &title, &rect(24., 20., 200., 44.), &white);
            d.draw_text(
                if view.settings { "Preview" } else { "Settings" },
                &text,
                &rect(view.width - 116., 28., 90., 32.),
                &accent,
            );
            d.with_clip(
                &rect(20., 80., (panel - 40.).max(1.), view.height.max(81.) - 80.),
                || {
                    for (i, (name, _)) in cards.iter().enumerate() {
                        let x = 24. + (i % 4) as f32 * (w + 16.);
                        let y = 84. + (i / 4) as f32 * h - view.offset;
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
            if view.settings {
                d.draw_text(
                    if view.paused { "Play (P)" } else { "Pause (P)" },
                    &text,
                    &rect(panel, 190., 260., 32.),
                    &accent,
                );
                d.draw_text(
                    [
                        "Layout · Fill (F)",
                        "Layout · Fit (F)",
                        "Layout · Stretch (F)",
                    ][view.layout],
                    &text,
                    &rect(panel, 234., 260., 32.),
                    &accent,
                );
                d.draw_text("Settings", &title, &rect(panel, 84., 270., 40.), &white);
                d.draw_text(
                    if view.captions_off {
                        "Show titles"
                    } else {
                        "Hide titles"
                    },
                    &text,
                    &rect(panel, 141., 260., 32.),
                    &accent,
                );
            } else {
                d.draw_bitmap(&images[view.selected], &rect(panel, 84., 272., 153.), 1.);
                d.draw_text(
                    &cards[view.selected].0,
                    &title,
                    &rect(panel, 255., 272., 44.),
                    &white,
                );
            }
        }
        if !chain.present()? {
            windows_window::quit()
        }
        let (index, settings, paused, layout) =
            (view.selected, view.settings, view.paused, view.layout);
        drop(view);
        if let Err(err) = preview.update(window.hwnd() as isize, index, settings, paused, layout) {
            eprintln!("{err}");
            windows_window::quit()
        }
        Ok(false)
    })?;
    Ok(())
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
        view.input(WM_KEYDOWN, 39, 0);
    }
    assert_eq!(view.selected, 51);
    assert!(view.offset > 0.);
    for key in [83, 32, 80, 70, 27] {
        view.input(WM_KEYDOWN, key, 0);
    }
    assert!(!view.settings && view.captions_off && view.paused);
    assert_eq!(view.layout, 1);
    for _ in 0..14 {
        view.input(WM_KEYDOWN, 38, 0);
    }
    assert_eq!(view.selected, 0);
}
