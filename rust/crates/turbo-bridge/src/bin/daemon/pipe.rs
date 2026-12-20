use std::{
    fs::File,
    io::{self, BufRead, BufReader, Read, Write},
    os::windows::io::{AsRawHandle, FromRawHandle},
    ptr::null_mut,
    sync::mpsc::{self, Receiver, Sender},
    thread,
};
use turbo_bridge::{Result, wide};
use windows_sys::Win32::{
    Foundation::*,
    Security::{Authorization::*, *},
    Storage::FileSystem::*,
    System::{Pipes::*, Threading::*},
    UI::WindowsAndMessaging::*,
};
pub struct Request {
    pub line: String,
    pub reply: Sender<Option<String>>,
    pub flushed: Receiver<()>,
}
fn create(name: &str) -> Result<File> {
    unsafe {
        // Bind the ACL to the process user, even under an elevated token.
        let mut token = null_mut();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 {
            return Err(io::Error::last_os_error().into());
        }
        let token = turbo_bridge::Handle(token);
        let mut user = [0usize; 64];
        let mut bytes = 0;
        if GetTokenInformation(
            token.0,
            TokenUser,
            user.as_mut_ptr().cast(),
            size_of_val(&user) as u32,
            &mut bytes,
        ) == 0
        {
            return Err(io::Error::last_os_error().into());
        }
        let mut sid = null_mut();
        if ConvertSidToStringSidW((*user.as_ptr().cast::<TOKEN_USER>()).User.Sid, &mut sid) == 0 {
            return Err(io::Error::last_os_error().into());
        }
        let mut len = 0;
        while *sid.add(len) != 0 {
            len += 1;
        }
        let text = String::from_utf16_lossy(std::slice::from_raw_parts(sid, len));
        LocalFree(sid.cast());
        let mut sd = null_mut();
        let acl = wide(&format!("D:P(A;;GA;;;{text})"));
        if ConvertStringSecurityDescriptorToSecurityDescriptorW(
            acl.as_ptr(),
            SDDL_REVISION_1,
            &mut sd,
            null_mut(),
        ) == 0
        {
            return Err(io::Error::last_os_error().into());
        }
        let attrs = SECURITY_ATTRIBUTES {
            nLength: size_of::<SECURITY_ATTRIBUTES>() as u32,
            lpSecurityDescriptor: sd,
            bInheritHandle: 0,
        };
        let path = wide(&format!(r"\\.\pipe\{name}"));
        let h = CreateNamedPipeW(
            path.as_ptr(),
            PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE,
            PIPE_REJECT_REMOTE_CLIENTS,
            1,
            4096,
            4096,
            150,
            &attrs,
        );
        let err = io::Error::last_os_error();
        LocalFree(sd);
        if h == INVALID_HANDLE_VALUE {
            return Err(err.into());
        }
        Ok(File::from_raw_handle(h))
    }
}
pub fn serve(name: &str) -> Result<Receiver<Request>> {
    let mut pipe = create(name)?;
    let tid = unsafe { GetCurrentThreadId() };
    let (tx, rx) = mpsc::channel();
    thread::spawn(move || unsafe {
        let h = pipe.as_raw_handle();
        loop {
            if ConnectNamedPipe(h, null_mut()) == 0 && GetLastError() != ERROR_PIPE_CONNECTED {
                DisconnectNamedPipe(h);
                continue;
            }
            let mut line = String::new();
            if BufReader::new((&pipe).take(8193))
                .read_line(&mut line)
                .is_ok()
                && line.len() <= 8192
                && !line.is_empty()
            {
                let (reply, answer) = mpsc::channel();
                let (done, flushed) = mpsc::channel();
                if tx
                    .send(Request {
                        line,
                        reply,
                        flushed,
                    })
                    .is_err()
                {
                    break;
                }
                PostThreadMessageW(tid, WM_APP + 1, 0, 0);
                if let Ok(Some(out)) = answer.recv() {
                    if pipe.write_all(out.as_bytes()).is_ok() {
                        FlushFileBuffers(h);
                        let _ = done.send(());
                    }
                }
            }
            DisconnectNamedPipe(h);
        }
    });
    Ok(rx)
}
