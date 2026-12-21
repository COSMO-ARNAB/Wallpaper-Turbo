//! Win32 owns accessibility, focus and hit testing. DirectComposition draws above the children.
use super::{FIRST_ID, FIT, SETTINGS, View};
use std::{io, path::PathBuf, ptr::null_mut};
use windows_sys::{
    Win32::{
        Foundation::HWND,
        Graphics::Gdi::ValidateRect,
        UI::{
            Input::KeyboardAndMouse::{GetFocus, SetFocus},
            Shell::{DefSubclassProc, SetWindowSubclass},
            WindowsAndMessaging::*,
        },
    },
    core::w,
};

#[derive(Clone, Copy, PartialEq, Eq)]
struct FrameLayout {
    width: i32,
    height: i32,
    scale_milli: i32,
}

#[derive(Clone, Copy, PartialEq, Eq)]
struct GridLayout {
    frame: FrameLayout,
    offset_px: i32,
    captions_off: bool,
}

pub(super) struct Controls {
    root: HWND,
    group: HWND,
    buttons: Vec<HWND>,
    labels: [&'static str; 4],
    selected: Option<usize>,
    settings: Option<bool>,
    frame_layout: Option<FrameLayout>,
    grid_layout: Option<GridLayout>,
}

// The subclass data is the parent window handle. Windows destroys all children with it.
unsafe extern "system" fn route(
    hwnd: HWND,
    msg: u32,
    key: usize,
    pos: isize,
    _id: usize,
    root: usize,
) -> isize {
    unsafe {
        match msg {
            WM_COMMAND | WM_MOUSEWHEEL => SendMessageW(root as HWND, msg, key, pos),
            WM_KEYDOWN if matches!(key, 9 | 13 | 27 | 32 | 35..=40 | 70 | 80 | 83) => {
                SendMessageW(root as HWND, msg, key, pos)
            }
            WM_CHAR | WM_ERASEBKGND => 1,
            WM_PAINT => {
                ValidateRect(hwnd, std::ptr::null());
                0
            }
            _ => DefSubclassProc(hwnd, msg, key, pos),
        }
    }
}

fn wide(name: &str) -> Vec<u16> {
    name.encode_utf16().chain([0]).collect()
}

unsafe fn set_tabstop(hwnd: HWND, enabled: bool) {
    unsafe {
        let style = GetWindowLongW(hwnd, GWL_STYLE) as u32;
        let next = if enabled {
            style | WS_TABSTOP
        } else {
            style & !WS_TABSTOP
        };
        if next != style {
            SetWindowLongW(hwnd, GWL_STYLE, next as i32);
        }
    }
}

unsafe fn place_batch(items: impl IntoIterator<Item = (HWND, i32, i32, i32, i32)>, count: i32) {
    const FLAGS: u32 = SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOREDRAW;
    unsafe {
        let mut hdwp = BeginDeferWindowPos(count);
        for (hwnd, x, y, w, h) in items {
            if !hdwp.is_null() {
                hdwp = DeferWindowPos(hdwp, hwnd, null_mut(), x, y, w, h, FLAGS);
            } else {
                SetWindowPos(hwnd, null_mut(), x, y, w, h, FLAGS);
            }
        }
        if !hdwp.is_null() {
            EndDeferWindowPos(hdwp);
        }
    }
}

impl Controls {
    pub(super) fn new(root: HWND, cards: &[(String, PathBuf)]) -> io::Result<Self> {
        let create = |parent, class, name: &str, style, id| unsafe {
            let child = CreateWindowExW(
                0,
                class,
                wide(name).as_ptr(),
                WS_CHILD | style,
                0,
                0,
                0,
                0,
                parent,
                id as _,
                null_mut(),
                std::ptr::null(),
            );
            if child.is_null() || SetWindowSubclass(child, Some(route), 1, root as usize) == 0 {
                return Err(io::Error::last_os_error());
            }
            Ok(child)
        };
        // BS_GROUPBOX exposes a native UIA Group container and clips scrolled tiles to its rect.
        let group = create(
            root,
            w!("BUTTON"),
            "Wallpaper library",
            WS_VISIBLE | BS_GROUPBOX as u32,
            1usize,
        )?;
        let mut buttons = Vec::with_capacity(cards.len() + 4);
        for (i, (name, _)) in cards.iter().enumerate() {
            let style = (BS_RADIOBUTTON | BS_NOTIFY) as u32
                | WS_VISIBLE
                | if i == 0 { WS_GROUP | WS_TABSTOP } else { 0 };
            buttons.push(create(group, w!("BUTTON"), name, style, FIRST_ID + i)?);
        }
        for id in SETTINGS..=FIT {
            let style = WS_TABSTOP | BS_NOTIFY as u32 | if id == SETTINGS { WS_VISIBLE } else { 0 };
            buttons.push(create(root, w!("BUTTON"), "", style, FIRST_ID + id)?);
        }
        Ok(Self {
            root,
            group,
            buttons,
            labels: [""; 4],
            selected: None,
            settings: None,
            frame_layout: None,
            grid_layout: None,
        })
    }

    pub(super) fn sync(&mut self, view: &View, focus_pending: bool) {
        let px = |v: f32| (v * view.scale).round() as i32;
        let frame = FrameLayout {
            width: px(view.width),
            height: px(view.height),
            scale_milli: (view.scale * 1000.).round() as i32,
        };
        let grid = GridLayout {
            frame,
            offset_px: px(view.offset),
            captions_off: view.captions_off,
        };
        // Batch top-level children (parent = root) only on size or DPI changes.
        if self.frame_layout != Some(frame) {
            let mut items = Vec::with_capacity(5);
            items.push((
                self.group,
                px(20.),
                px(80.),
                px((view.width - 336.).max(1.)),
                px((view.height - 80.).max(1.)),
            ));
            for (offset, &button) in self.buttons[SETTINGS..=FIT].iter().enumerate() {
                let b = view.bounds(SETTINGS + offset);
                items.push((
                    button,
                    px(b.left),
                    px(b.top),
                    px(b.right - b.left),
                    px(b.bottom - b.top),
                ));
            }
            unsafe { place_batch(items, 5) };
            self.frame_layout = Some(frame);
        }
        // Batch tile radio buttons (parent = group) only on size, DPI, scroll or caption changes.
        if self.grid_layout != Some(grid) {
            let items = (0..SETTINGS).map(|id| {
                let b = view.bounds(id);
                (
                    self.buttons[id],
                    px(b.left - 20.),
                    px(b.top - 80.),
                    px(b.right - b.left),
                    px(b.bottom - b.top),
                )
            });
            unsafe { place_batch(items, SETTINGS as i32) };
            self.grid_layout = Some(grid);
        }
        for id in SETTINGS..=FIT {
            let label = view.label(id);
            if self.labels[id - SETTINGS] != label {
                unsafe {
                    SetWindowTextW(self.buttons[id], wide(label).as_ptr());
                }
                self.labels[id - SETTINGS] = label;
            }
        }
        if self.settings != Some(view.settings) {
            let show = if view.settings { SW_SHOWNA } else { SW_HIDE };
            for &button in &self.buttons[(SETTINGS + 1)..=FIT] {
                unsafe {
                    ShowWindow(button, show);
                }
            }
            self.settings = Some(view.settings);
        }
        if self.selected != Some(view.selected) {
            if let Some(old) = self.selected {
                unsafe {
                    SendMessageW(self.buttons[old], BM_SETCHECK, 0, 0);
                    set_tabstop(self.buttons[old], false);
                }
            }
            unsafe {
                SendMessageW(self.buttons[view.selected], BM_SETCHECK, 1, 0);
                set_tabstop(self.buttons[view.selected], true);
            }
            self.selected = Some(view.selected);
        }
        if focus_pending {
            let target = self.buttons[view.focus];
            unsafe {
                if GetForegroundWindow() == self.root && GetFocus() != target {
                    SetFocus(target);
                }
            }
        }
    }
}
