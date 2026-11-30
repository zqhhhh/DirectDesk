use hbb_common::ResultType;
use serde_json::{json, Value};
use std::{
    fs::File,
    io::{self, BufRead, BufWriter, Write},
    os::windows::io::FromRawHandle,
    path::PathBuf,
    sync::{Arc, Mutex},
};
use winapi::um::{
    handleapi::{DuplicateHandle, INVALID_HANDLE_VALUE},
    processenv::{GetStdHandle, SetStdHandle},
    processthreadsapi::GetCurrentProcess,
    winbase::{STD_ERROR_HANDLE, STD_OUTPUT_HANDLE},
    winnt::DUPLICATE_SAME_ACCESS,
};

const CONTROL_LIMIT: usize = 64 * 1024;
const FRAME_LIMIT: usize = 64 * 1024 * 1024;

#[derive(Clone)]
pub(crate) struct Output(Arc<Mutex<BufWriter<File>>>);

impl Output {
    fn new() -> io::Result<Self> {
        // The parent owns stdout as a binary channel. Preserve its handle and route
        // any upstream text output to stderr before initializing the core.
        unsafe {
            let stdout = GetStdHandle(STD_OUTPUT_HANDLE);
            let stderr = GetStdHandle(STD_ERROR_HANDLE);
            if stdout.is_null() || stdout == INVALID_HANDLE_VALUE || stderr.is_null() {
                return Err(io::Error::new(io::ErrorKind::NotConnected, "Missing DirectDesk pipes"));
            }
            let process = GetCurrentProcess();
            let mut pipe = std::ptr::null_mut();
            if DuplicateHandle(process, stdout, process, &mut pipe, 0, 0, DUPLICATE_SAME_ACCESS)
                == 0
            {
                return Err(io::Error::last_os_error());
            }
            let file = File::from_raw_handle(pipe as _);
            if SetStdHandle(STD_OUTPUT_HANDLE, stderr) == 0 {
                return Err(io::Error::last_os_error());
            }
            Ok(Self(Arc::new(Mutex::new(BufWriter::new(file)))))
        }
    }

    pub(crate) fn event(&self, event: Value) -> io::Result<()> {
        let body = serde_json::to_vec(&event)?;
        if body.len() > CONTROL_LIMIT {
            return Err(io::Error::new(io::ErrorKind::InvalidData, "Event too large"));
        }
        self.write(0, &[], &body)
    }

    pub(crate) fn frame(
        &self,
        width: u32,
        height: u32,
        stride: u32,
        bgra: &[u8],
    ) -> io::Result<()> {
        let length = stride.checked_mul(height).map(|value| value as usize);
        if width == 0 || height == 0 || width > 8192 || height > 8192
            || stride < width * 4 || stride > width * 4 + 4096
            || length != Some(bgra.len()) || bgra.len() > FRAME_LIMIT
        {
            return Err(io::Error::new(io::ErrorKind::InvalidData, "Invalid video frame"));
        }
        let mut dimensions = [0; 12];
        dimensions[..4].copy_from_slice(&width.to_le_bytes());
        dimensions[4..8].copy_from_slice(&height.to_le_bytes());
        dimensions[8..].copy_from_slice(&stride.to_le_bytes());
        self.write(1, &dimensions, bgra)
    }

    fn write(&self, kind: u8, header: &[u8], body: &[u8]) -> io::Result<()> {
        let mut writer = self.0.lock().map_err(|_| io::Error::other("DirectDesk pipe closed"))?;
        let length = (1 + header.len() + body.len()) as u32;
        writer.write_all(&length.to_le_bytes())?;
        writer.write_all(&[kind])?;
        writer.write_all(header)?;
        writer.write_all(body)?;
        writer.flush()
    }
}

pub fn run(mode: &str) -> ResultType<()> {
    if !matches!(mode, "controller" | "receiver" | "account" | "probe") {
        hbb_common::bail!("Unknown DirectDesk engine mode");
    }
    let output = Output::new()?;
    let stdin = io::stdin();
    let mut input = stdin.lock();
    let mut first = String::new();
    let length = input.read_line(&mut first)?;
    if length == 0 || length > CONTROL_LIMIT || first.trim() != "DIRECTDESK/1" {
        hbb_common::bail!("No DirectDesk owner");
    }
    output.event(json!({"event":"hello","protocol":1,"mode":mode}))?;
    if mode == "probe" {
        return Ok(());
    }
    let profile = PathBuf::from(
        std::env::var_os("DIRECTDESK_RUST_PROFILE")
            .ok_or_else(|| io::Error::new(io::ErrorKind::NotFound, "Missing DirectDesk engine profile"))?,
    );
    if !profile.is_absolute() {
        hbb_common::bail!("Invalid DirectDesk engine profile");
    }
    std::fs::create_dir_all(&profile)?;
    *hbb_common::config::APP_DIR.write().unwrap() = profile.to_string_lossy().into_owned();
    if !crate::common::global_init() {
        hbb_common::bail!("RustDesk core initialization failed");
    }
    if mode == "account" {
        return crate::directdesk_account::run(input, output);
    }
    // Use the upstream clipboard, codec and rendezvous code without launching its UI.
    crate::flutter::async_tasks::start_flutter_async_runner();
    hbb_common::init_log(false, "directdesk");
    let result = if mode == "controller" {
        crate::directdesk_controller::run(input, output.clone())
    } else {
        crate::directdesk_receiver::run(input, output.clone())
    };
    if result.is_err() {
        let _ = output.event(json!({"event":"closed","text":"原生跨网引擎已停止。"}));
    }
    result
}
