//! One worker per slot. Only D3D textures cross the MTA boundary.
use crate::{Movie, Runtime};
use std::{
    path::PathBuf,
    sync::mpsc::{self, Receiver, Sender},
    thread,
};
use windows::Win32::Graphics::{
    Direct3D11::{ID3D11Device, ID3D11Texture2D},
    Dxgi::Common::DXGI_RATIONAL,
};

pub struct Ready {
    pub texture: ID3D11Texture2D,
    pub slice: u32,
    pub still: bool,
    pub pts: i64,
    pub duration: i64,
    pub size: (u32, u32),
    pub rate: DXGI_RATIONAL,
}
pub enum Command {
    Presented,
    Skipped,
    Rewind,
}
pub type Reply = Result<Option<Ready>, String>;
pub struct Slot {
    pub path: PathBuf,
    pub frames: Receiver<Reply>,
    commands: Sender<Command>,
    pub index: usize,
}
impl Slot {
    pub fn request(&self, cmd: Command) -> Result<(), &'static str> {
        self.commands.send(cmd).map_err(|_| "decoder stopped")
    }
}
struct Job {
    path: PathBuf,
    position: i64,
    notify: Option<Box<dyn FnOnce() + Send>>,
    reply: Sender<Reply>,
    commands: Receiver<Command>,
}
// Keep one MTA per slot. Dropping a slot disconnects its command stream
// so the old reader is released before this worker opens another file.
pub struct Worker {
    jobs: Option<mpsc::SyncSender<Job>>,
    handle: Option<thread::JoinHandle<()>>,
}
impl Drop for Worker {
    fn drop(&mut self) {
        drop(self.jobs.take());
        if let Some(thread) = self.handle.take() {
            let _ = thread.join();
        }
    }
}
impl Worker {
    pub fn start(device: ID3D11Device, software: bool) -> Self {
        let (jobs, queue) = mpsc::sync_channel::<Job>(1);
        let handle = thread::spawn(move || {
            let runtime = Runtime::start();
            for Job {
                path: file,
                position,
                mut notify,
                reply: tx,
                commands: rx,
            } in queue
            {
                let mut decode = || -> Result<(), Box<dyn std::error::Error>> {
                    let runtime = runtime.as_ref().map_err(|e| e.to_string())?;
                    let temp = if file
                        .extension()
                        .is_some_and(|ext| ext.eq_ignore_ascii_case("mkv"))
                    {
                        Some(
                            import_mkv(&file, &rx)
                                .map_err(|e| format!("unsupported_media: {e}"))?,
                        )
                    } else {
                        None
                    };
                    let source = temp.as_ref().map_or(&file, |t| &t.0);
                    let mut movie = Movie::open(runtime, &device, source, software, position)?;
                    // Keep the last displayed sample leased through EOF and the fade.
                    let mut _displayed = None;
                    loop {
                        let sample = movie.read()?;
                        let ready = sample.as_ref().map(|f| Ready {
                            texture: f.texture.clone(),
                            slice: f.slice,
                            still: movie.is_still(),
                            pts: f.pts,
                            duration: f.duration,
                            size: movie.size,
                            rate: movie.rate,
                        });
                        if tx.send(Ok(ready)).is_err() {
                            break;
                        }
                        if let Some(wake) = notify.take() {
                            wake();
                        }
                        match rx.recv() {
                            Ok(Command::Presented) => _displayed = sample,
                            Ok(Command::Skipped) => {}
                            Ok(Command::Rewind) => movie.rewind()?,
                            Err(_) => break,
                        }
                    }
                    Ok(())
                };
                if let Err(e) = decode() {
                    let _ = tx.send(Err(e.to_string()));
                    if let Some(wake) = notify.take() {
                        wake();
                    }
                }
            }
        });
        Self {
            jobs: Some(jobs),
            handle: Some(handle),
        }
    }
    pub fn open(&self, index: usize, path: PathBuf, position: i64) -> Result<Slot, &'static str> {
        self.open_notified(index, path, position, None)
    }
    pub fn open_notified(
        &self,
        index: usize,
        path: PathBuf,
        position: i64,
        notify: Option<Box<dyn FnOnce() + Send>>,
    ) -> Result<Slot, &'static str> {
        let (reply, frames) = mpsc::channel();
        let (commands, rx) = mpsc::channel();
        self.jobs
            .as_ref()
            .unwrap()
            .try_send(Job {
                notify,
                path: path.clone(),
                position,
                reply,
                commands: rx,
            })
            .map_err(|_| "decoder unavailable or busy")?;
        Ok(Slot {
            path,
            frames,
            commands,
            index,
        })
    }
}

struct Temporary(std::path::PathBuf);
impl Drop for Temporary {
    fn drop(&mut self) {
        if let Err(e) = std::fs::remove_file(&self.0) {
            if e.kind() != std::io::ErrorKind::NotFound {
                eprintln!("temporary_cleanup_failed={e}");
            }
        }
    }
}
fn import_mkv(
    file: &std::path::Path,
    commands: &Receiver<Command>,
) -> Result<Temporary, Box<dyn std::error::Error>> {
    use std::{
        os::windows::process::CommandExt,
        process::Stdio,
        time::{Duration, Instant},
    };
    let id = unsafe { windows::Win32::System::Com::CoCreateGuid()? };
    let output = Temporary(std::env::temp_dir().join(format!("turbo-{id:?}.mp4")));
    let mut child = std::process::Command::new(std::env::current_exe()?)
        .arg("--internal-remux")
        .arg(file)
        .arg(&output.0)
        .creation_flags(0x08000000)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn()?;
    let deadline = Instant::now() + Duration::from_secs(60);
    loop {
        if let Some(status) = child.try_wait()? {
            if !status.success() {
                return Err("MKV stream copy failed".into());
            }
            eprintln!("import=mkv");
            return Ok(output);
        }
        if Instant::now() >= deadline
            || !matches!(
                commands.recv_timeout(Duration::from_millis(20)),
                Err(mpsc::RecvTimeoutError::Timeout)
            )
        {
            let _ = child.kill();
            let _ = child.wait();
            return Err("MKV import cancelled or timed out".into());
        }
    }
}
