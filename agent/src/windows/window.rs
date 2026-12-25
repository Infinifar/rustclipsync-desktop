use super::{
    clipboard::Formats,
    runtime::{Control, STATUS_CHANGED, UPDATE_SHORTCUTS, WORKER_STOPPED},
    shortcuts::Hotkeys,
    wide,
};
use std::{
    cell::{Cell, RefCell},
    io, mem, ptr,
    sync::{atomic::Ordering, Arc},
};
use windows_sys::Win32::{
    Foundation::*,
    System::{
        DataExchange::{AddClipboardFormatListener, RemoveClipboardFormatListener},
        LibraryLoader::GetModuleHandleW,
    },
    UI::{Shell::*, WindowsAndMessaging::*},
};
const TRAY_CALLBACK: u32 = WM_APP + 1;
const TRAY_ICON_ID: u32 = 1;
const TRAY_WINDOW_TITLE: &str = "RustClipSync 托盘菜单";
const TRAY_AGENT_PROPERTY: &str = "RustClipSync.TrayMenu.Agent";
const NIN_KEYSELECT: u32 = NIN_SELECT | NINF_KEY;
const OPEN: usize = 1000;
const PAUSE: usize = 1001;
const QUIT: usize = 1002;
struct Context {
    control: Arc<Control>,
    taskbar: u32,
    hotkeys: RefCell<Hotkeys>,
    show_tray: bool,
    tray_v4: Cell<bool>,
    tray_open_message: u32,
}
pub struct Window {
    hwnd: HWND,
    _context: Box<Context>,
}
impl Window {
    pub fn create(control: Arc<Control>, show_tray: bool) -> io::Result<Self> {
        unsafe {
            let class = wide("RustClipSync.Agent.Window");
            let instance = GetModuleHandleW(ptr::null());
            let mut wc: WNDCLASSW = mem::zeroed();
            wc.lpfnWndProc = Some(procedure);
            wc.hInstance = instance;
            wc.hIcon = LoadIconW(instance, 1usize as _);
            wc.lpszClassName = class.as_ptr();
            if RegisterClassW(&wc) == 0 && GetLastError() != ERROR_CLASS_ALREADY_EXISTS {
                return Err(io::Error::last_os_error());
            }
            let mut context = Box::new(Context {
                control,
                hotkeys: RefCell::new(Hotkeys::default()),
                taskbar: RegisterWindowMessageW(wide("TaskbarCreated").as_ptr()),
                show_tray,
                tray_v4: Cell::new(false),
                tray_open_message: RegisterWindowMessageW(
                    wide("RustClipSync.TrayMenu.Open").as_ptr(),
                ),
            });
            let hwnd = CreateWindowExW(
                0,
                class.as_ptr(),
                wide("RustClipSync").as_ptr(),
                0,
                0,
                0,
                0,
                0,
                ptr::null_mut(),
                ptr::null_mut(),
                instance,
                (&mut *context as *mut Context).cast(),
            );
            if hwnd.is_null() {
                return Err(io::Error::last_os_error());
            }
            context
                .control
                .signals
                .hwnd
                .store(hwnd as usize, Ordering::SeqCst);
            let binding_failed = context
                .hotkeys
                .borrow_mut()
                .replace(hwnd as usize, &context.control.shortcuts())
                .is_err();
            context
                .control
                .shortcut_error
                .store(binding_failed, Ordering::SeqCst);
            if AddClipboardFormatListener(hwnd) == 0 {
                DestroyWindow(hwnd);
                return Err(io::Error::last_os_error());
            }
            let window = Self {
                hwnd,
                _context: context,
            };
            if show_tray && !window.tray(NIM_ADD) {
                return Err(io::Error::other("could not create notification area icon"));
            }
            Ok(window)
        }
    }
    pub fn hwnd(&self) -> usize {
        self.hwnd as usize
    }
    pub fn formats(&self) -> io::Result<Formats> {
        Formats::register()
    }
    pub fn warm_tray_menu(&self) {
        let _ = open_ui(&["--tray-host", &(self.hwnd as usize).to_string()]);
    }
    fn tray(&self, action: u32) -> bool {
        unsafe { tray(self.hwnd, &self._context, action) }
    }
    pub fn message_loop(&self) -> io::Result<()> {
        unsafe {
            let mut message: MSG = mem::zeroed();
            loop {
                let result = GetMessageW(&mut message, ptr::null_mut(), 0, 0);
                if result == 0 {
                    return Ok(());
                }
                if result == -1 {
                    return Err(io::Error::last_os_error());
                }
                TranslateMessage(&message);
                DispatchMessageW(&message);
            }
        }
    }
}
impl Drop for Window {
    fn drop(&mut self) {
        unsafe {
            self.tray(NIM_DELETE);
            self._context.hotkeys.borrow_mut().clear(self.hwnd as usize);
            RemoveClipboardFormatListener(self.hwnd);
            if IsWindow(self.hwnd) != 0 {
                DestroyWindow(self.hwnd);
            }
        }
    }
}
unsafe extern "system" fn procedure(
    hwnd: HWND,
    message: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    if message == WM_NCCREATE {
        let create = &*(lparam as *const CREATESTRUCTW);
        SetWindowLongPtrW(hwnd, GWLP_USERDATA, create.lpCreateParams as isize);
    }
    let pointer = GetWindowLongPtrW(hwnd, GWLP_USERDATA) as *const Context;
    if pointer.is_null() {
        return DefWindowProcW(hwnd, message, wparam, lparam);
    }
    let context = &*pointer;
    let control = &context.control;
    if context.show_tray && context.taskbar != 0 && message == context.taskbar {
        tray(hwnd, context, NIM_ADD);
        return 0;
    }
    match message {
        UPDATE_SHORTCUTS => {
            let request = control
                .signals
                .shortcut_request
                .lock()
                .ok()
                .and_then(|mut r| r.take());
            if let Some(request) = request {
                if !request.cancelled.load(Ordering::SeqCst) {
                    let previous = control.shortcuts();
                    let result = context
                        .hotkeys
                        .borrow_mut()
                        .replace(hwnd as usize, &request.settings);
                    if request.cancelled.load(Ordering::SeqCst) {
                        let failed = context
                            .hotkeys
                            .borrow_mut()
                            .replace(hwnd as usize, &previous)
                            .is_err();
                        control.shortcut_error.store(failed, Ordering::SeqCst);
                    } else {
                        if result.is_ok() {
                            control.shortcut_error.store(false, Ordering::SeqCst);
                        }
                        let _ = request.reply.send(result);
                    }
                }
            }
            0
        }
        WM_HOTKEY => {
            if let Some(action) = context.hotkeys.borrow().action(wparam) {
                let _ = open_ui(&[action]);
            }
            0
        }
        WM_CLIPBOARDUPDATE => {
            control.generation.fetch_add(1, Ordering::SeqCst);
            control.notify();
            0
        }
        WM_POWERBROADCAST => {
            if wparam == PBT_APMRESUMEAUTOMATIC as usize {
                control.recheck_availability();
            }
            1
        }
        STATUS_CHANGED => {
            if context.show_tray {
                tray(hwnd, context, NIM_MODIFY);
            }
            0
        }
        TRAY_CALLBACK if context.show_tray => {
            // Version 4 sends the notification in the low word and the tray ID in the high word.
            match u32::from(lparam as u16) {
                WM_LBUTTONDBLCLK | NIN_KEYSELECT => open_settings(),
                WM_CONTEXTMENU => open_tray_menu(hwnd, context),
                WM_RBUTTONUP if !context.tray_v4.get() => open_tray_menu(hwnd, context),
                _ => (),
            }
            0
        }
        WM_CLOSE => {
            control.stop.store(true, Ordering::SeqCst);
            control.generation.fetch_add(1, Ordering::SeqCst);
            control.set_status("stopping");
            control.notify();
            0
        }
        WORKER_STOPPED => {
            DestroyWindow(hwnd);
            0
        }
        WM_DESTROY => {
            context.hotkeys.borrow_mut().clear(hwnd as usize);
            if context.show_tray {
                tray(hwnd, context, NIM_DELETE);
            }
            RemoveClipboardFormatListener(hwnd);
            PostQuitMessage(0);
            0
        }
        WM_NCDESTROY => {
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, 0);
            DefWindowProcW(hwnd, message, wparam, lparam)
        }
        _ => DefWindowProcW(hwnd, message, wparam, lparam),
    }
}
unsafe fn tray(hwnd: HWND, context: &Context, action: u32) -> bool {
    let mut data: NOTIFYICONDATAW = mem::zeroed();
    data.cbSize = mem::size_of::<NOTIFYICONDATAW>() as u32;
    data.hWnd = hwnd;
    data.uID = TRAY_ICON_ID;
    data.uFlags = NIF_ICON | NIF_MESSAGE | NIF_TIP | NIF_SHOWTIP;
    data.uCallbackMessage = TRAY_CALLBACK;
    data.hIcon = LoadIconW(GetModuleHandleW(ptr::null()), 1usize as _);
    if data.hIcon.is_null() {
        data.hIcon = LoadIconW(ptr::null_mut(), IDI_APPLICATION);
    }
    let state = context.control.status.lock().map(|v| *v).unwrap_or("error");
    let tooltip = wide(&format!("RustClipSync: {state}"));
    let len = tooltip.len().min(data.szTip.len() - 1);
    data.szTip[..len].copy_from_slice(&tooltip[..len]);
    let changed = Shell_NotifyIconW(action, &data) != 0;
    if action == NIM_ADD {
        data.Anonymous.uVersion = NOTIFYICON_VERSION_4;
        context
            .tray_v4
            .set(changed && Shell_NotifyIconW(NIM_SETVERSION, &data) != 0);
    }
    changed
}

fn open_settings() {
    let _ = open_ui(&[]);
}
fn open_ui(args: &[&str]) -> io::Result<u32> {
    let ui = std::env::current_exe()?.with_file_name("RustClipSync.exe");
    Ok(std::process::Command::new(ui).args(args).spawn()?.id())
}

unsafe fn open_tray_menu(hwnd: HWND, context: &Context) {
    let control = &context.control;
    let icon = NOTIFYICONIDENTIFIER {
        cbSize: mem::size_of::<NOTIFYICONIDENTIFIER>() as u32,
        hWnd: hwnd,
        uID: TRAY_ICON_ID,
        ..mem::zeroed()
    };
    let mut rect: RECT = mem::zeroed();
    let mut point: POINT = mem::zeroed();
    if Shell_NotifyIconGetRect(&icon, &mut rect) >= 0 {
        point.x = rect.left + (rect.right - rect.left) / 2;
        point.y = rect.top + (rect.bottom - rect.top) / 2;
    } else {
        GetCursorPos(&mut point);
    }
    let paused = control.paused.load(Ordering::SeqCst);
    let state = if paused { "paused" } else { "active" };
    if post_tray_menu(hwnd, context.tray_open_message, point, paused) {
        return;
    }
    if let Ok(pid) = open_ui(&[
        "--tray-host",
        &(hwnd as usize).to_string(),
        "--tray-menu",
        &point.x.to_string(),
        &point.y.to_string(),
        state,
    ]) {
        AllowSetForegroundWindow(pid);
        return;
    }

    // The standalone agent can still be paused or closed without the Windows UI.
    let menu = CreatePopupMenu();
    if menu.is_null() {
        return;
    }
    AppendMenuW(menu, MF_STRING, OPEN, wide("打开主窗口").as_ptr());
    let toggle = if paused {
        "恢复同步"
    } else {
        "暂停同步"
    };
    AppendMenuW(menu, MF_STRING, PAUSE, wide(toggle).as_ptr());
    AppendMenuW(menu, MF_SEPARATOR, 0, ptr::null());
    AppendMenuW(menu, MF_STRING, QUIT, wide("退出程序").as_ptr());
    // Only the fallback menu belongs to this window. The warm UI receives
    // foreground permission directly, without activating the hidden agent.
    SetForegroundWindow(hwnd);
    let selected = TrackPopupMenu(
        menu,
        TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON,
        point.x,
        point.y,
        0,
        hwnd,
        ptr::null(),
    ) as usize;
    DestroyMenu(menu);
    PostMessageW(hwnd, WM_NULL, 0, 0);
    match selected {
        OPEN => open_settings(),
        PAUSE => {
            control.paused.store(!paused, Ordering::SeqCst);
            control.generation.fetch_add(1, Ordering::SeqCst);
            control.notify();
        }
        QUIT => {
            PostMessageW(hwnd, WM_CLOSE, 0, 0);
        }
        _ => (),
    }
}

unsafe fn post_tray_menu(agent: HWND, message: u32, point: POINT, paused: bool) -> bool {
    if message == 0 {
        return false;
    }
    let title = wide(TRAY_WINDOW_TITLE);
    let property = wide(TRAY_AGENT_PROPERTY);
    let mut window = ptr::null_mut();
    loop {
        window = FindWindowExW(ptr::null_mut(), window, ptr::null(), title.as_ptr());
        if window.is_null() {
            return false;
        }
        if GetPropW(window, property.as_ptr()) == agent {
            let mut pid = 0;
            GetWindowThreadProcessId(window, &mut pid);
            if pid == 0 {
                return false;
            }
            AllowSetForegroundWindow(pid);
            // The desktop installer is x64. Send signed screen coordinates in
            // the low words and the pause snapshot in the remaining WPARAM bits.
            let wparam = ((u64::from(paused) << 32) | u64::from(point.x as u32)) as usize;
            return PostMessageW(window, message, wparam, point.y as isize) != 0;
        }
    }
}
