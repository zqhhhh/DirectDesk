use crate::{
    client::{Data, Interface},
    directdesk_engine::Output,
    flutter::{self, FlutterSession},
    flutter_ffi::SessionID,
    input::{
        MOUSE_BUTTON_LEFT, MOUSE_BUTTON_RIGHT, MOUSE_BUTTON_WHEEL, MOUSE_TYPE_DOWN, MOUSE_TYPE_MOVE,
        MOUSE_TYPE_UP, MOUSE_TYPE_WHEEL,
    },
    ui_session_interface::io_loop,
};
use base::message_proto::{Message, Misc, OptionMessage};
use hbb_common::{anyhow::anyhow, bail, ResultType};
use scrap::{ImageFormat, ImageRgb};
use serde::Deserialize;
use serde_json::{json, Value};
use std::{
    collections::{HashMap, HashSet, VecDeque},
    io::{self, BufRead, Read},
    sync::{Arc, Condvar, Mutex, OnceLock, Weak},
    thread,
    time::Duration,
};
use winapi::um::winuser::{GetKeyState, MapVirtualKeyW, MAPVK_VK_TO_VSC_EX, VK_CAPITAL, VK_NUMLOCK};

const MAX_COMMAND_BYTES: usize = 8192;
const MAX_FRAME_BYTES: usize = 64 * 1024 * 1024;
const MAX_EVENTS: usize = 64;

#[derive(Deserialize)]
#[serde(tag = "command", rename_all = "kebab-case")]
enum Command {
    Connect {
        id: String,
        #[serde(default)]
        relay: bool,
        #[serde(default)]
        quality: u8,
        #[serde(default = "default_fps")]
        fps: u8,
    },
    VideoSettings {
        quality: u8,
        fps: u8,
    },
    Password {
        password: String,
    },
    TwoFactor {
        code: String,
    },
    Mouse {
        #[serde(default)]
        x: i32,
        #[serde(default)]
        y: i32,
        button: u8,
        #[serde(default)]
        down: bool,
        #[serde(default)]
        delta: i32,
    },
    Key {
        vk: u32,
        down: bool,
    },
    Close,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Credential {
    Password,
    TwoFactor,
}

fn default_fps() -> u8 {
    30
}

#[derive(Clone, Copy)]
struct VideoSettings {
    image_quality: i32,
    fps: u8,
}

impl Default for VideoSettings {
    fn default() -> Self {
        Self { image_quality: 25, fps: default_fps() }
    }
}

impl VideoSettings {
    fn parse(quality: u8, fps: u8) -> ResultType<Self> {
        let image_quality = match quality {
            0 => Self::default().image_quality,
            1 => 50,
            2 => 80,
            _ => bail!("跨网画质选项无效。"),
        };
        if !matches!(fps, 30 | 60) {
            bail!("跨网帧率只能设为 30 或 60 帧/秒。");
        }
        Ok(Self { image_quality, fps })
    }

    fn apply(self, session: &Session, fps_limit: u8) {
        let fps = self.fps.min(fps_limit);
        // Keep the decoder's adaptive target in sync without writing PeerConfig.
        *session.lc.read().unwrap().custom_fps.lock().unwrap() = Some(fps as usize);
        let mut misc = Misc::new();
        misc.set_option(OptionMessage {
            custom_image_quality: self.image_quality << 8,
            custom_fps: i32::from(fps),
            ..Default::default()
        });
        let mut message = Message::new();
        message.set_misc(misc);
        session.send(Data::Message(message));
    }
}

#[derive(Default)]
struct Display {
    index: usize,
    x: i32,
    y: i32,
    width: i32,
    height: i32,
}

#[derive(Default)]
struct Remote {
    display: Display,
    secure: bool,
    authenticated: bool,
    video: VideoSettings,
    fps_limit: u8,
    keyboard_denied: bool,
    credential: Option<Credential>,
    close_reason: Option<String>,
}

impl Remote {
    fn input_allowed(&self) -> bool {
        self.secure && self.authenticated && !self.keyboard_denied
    }
}

struct Frame {
    width: u32,
    height: u32,
    stride: u32,
    bytes: Vec<u8>,
}

#[derive(Default)]
struct Pending {
    events: VecDeque<Value>,
    frame: Option<Frame>,
    back_buffer: Vec<u8>,
    finished: bool,
}

type Session = crate::ui_session_interface::Session<flutter::FlutterHandler>;

#[derive(Default)]
struct Shared {
    remote: Mutex<Remote>,
    delivery: Mutex<Pending>,
    updated: Condvar,
    session: OnceLock<Weak<Session>>,
}

#[derive(Clone, Default)]
pub(crate) struct Observer(Arc<Shared>);

impl Observer {
    fn session(&self) -> Option<FlutterSession> {
        self.0.session.get().and_then(Weak::upgrade)
    }

    fn event(&self, event: Value) {
        let mut pending = self.0.delivery.lock().unwrap();
        if pending.finished {
            return;
        }
        if pending.events.len() == MAX_EVENTS {
            pending.events.pop_front();
        }
        pending.events.push_back(event);
        self.0.updated.notify_one();
    }

    fn status(&self, text: impl AsRef<str>) {
        let text: String = text.as_ref().chars().take(512).collect();
        self.event(json!({"event": "status", "text": text}));
    }

    fn permissions(&self, allowed: bool) {
        self.event(json!({"event": "permissions", "keyboard": allowed, "mouse": allowed}));
    }

    fn set_video(&self, settings: VideoSettings) {
        let mut remote = self.0.remote.lock().unwrap();
        remote.video = settings;
        if remote.secure && remote.authenticated {
            if let Some(session) = self.session() {
                settings.apply(&session, remote.fps_limit);
            }
        }
    }

    fn stream_metrics(&self, fields: &HashMap<&str, Value>) {
        let remote = self.0.remote.lock().unwrap();
        if !remote.secure || !remote.authenticated {
            return;
        }
        let display = remote.display.index;
        drop(remote);
        let field = |key: &str| fields.get(key).and_then(Value::as_str).unwrap_or("");
        let mut metrics = serde_json::Map::new();
        if let Ok(rtt) = field("delay").parse::<u32>() {
            if rtt > 0 {
                metrics.insert("rtt".to_owned(), json!(rtt));
            }
        }
        if let Ok(fps_by_display) = serde_json::from_str::<HashMap<usize, u32>>(field("fps")) {
            if let Some(fps) = fps_by_display.get(&display) {
                metrics.insert("fps".to_owned(), json!(fps));
            }
        }
        if let Some(speed) = field("speed")
            .strip_suffix("kB/s")
            .and_then(|speed| speed.parse::<f64>().ok())
            .filter(|speed| speed.is_finite() && *speed >= 0.0)
        {
            // Upstream labels KiB/s as kB/s. Report decimal kilobits per second.
            let kbps = (speed * 8192.0).round() / 1000.0;
            metrics.insert("kbps".to_owned(), json!(kbps));
        }
        let codec = field("codec_format");
        if !codec.is_empty() && codec.len() <= 32 {
            metrics.insert("codec".to_owned(), json!(codec));
        }
        if !metrics.is_empty() {
            metrics.insert("event".to_owned(), json!("stream-metrics"));
            self.event(Value::Object(metrics));
        }
    }

    fn finish(&self, text: &str) {
        let reason = {
            let mut remote = self.0.remote.lock().unwrap();
            remote.authenticated = false;
            remote.credential = None;
            remote.close_reason.take()
        };
        let mut pending = self.0.delivery.lock().unwrap();
        if pending.finished {
            return;
        }
        pending.frame = None;
        pending
            .events
            .push_back(json!({"event": "closed", "text": reason.as_deref().unwrap_or(text)}));
        pending.finished = true;
        self.0.updated.notify_all();
    }

    pub(crate) fn observe_event(&self, name: &str, fields: &HashMap<&str, Value>) {
        let field = |key: &str| fields.get(key).and_then(Value::as_str).unwrap_or("");
        match name {
            "connection_ready" => {
                let secure = field("secure") == "true";
                let direct = field("direct") == "true";
                // Match RustDesk's custom-FPS limits on public relays.
                let fps_limit = if !direct && crate::using_public_server() { 30 } else { 60 };
                let mut remote = self.0.remote.lock().unwrap();
                remote.secure = secure;
                remote.authenticated = false;
                remote.fps_limit = fps_limit;
                remote.close_reason = None;
                drop(remote);
                if secure {
                    let transport: String = field("stream_type").chars().take(32).collect();
                    self.event(json!({
                        "event": "connection-metrics",
                        "direct": direct,
                        "transport": transport,
                        "fpsLimit": fps_limit,
                    }));
                    self.status(if direct {
                        "加密直连已建立，正在验证。"
                    } else {
                        "加密中继已建立，正在验证。"
                    });
                }
            }
            "update_quality_status" => self.stream_metrics(fields),
            "sync_peer_info" => {
                let mut remote = self.0.remote.lock().unwrap();
                let displays = serde_json::from_str::<Vec<Value>>(field("displays"));
                if let Some(info) = displays.as_ref().ok().and_then(|d| d.get(remote.display.index)) {
                    remote.display.x = info["x"].as_i64().and_then(|x| i32::try_from(x).ok()).unwrap_or(0);
                    remote.display.y = info["y"].as_i64().and_then(|y| i32::try_from(y).ok()).unwrap_or(0);
                }
            }
            "peer_info" => {
                let mut remote = self.0.remote.lock().unwrap();
                if !remote.secure {
                    return;
                }
                let index = field("current_display").parse::<usize>().unwrap_or(0);
                let displays = serde_json::from_str::<Vec<Value>>(field("displays"));
                let mut display = Display { index, ..Display::default() };
                if let Some(info) = displays.as_ref().ok().and_then(|d| d.get(index)) {
                    display.x = info["x"].as_i64().and_then(|x| i32::try_from(x).ok()).unwrap_or(0);
                    display.y = info["y"].as_i64().and_then(|y| i32::try_from(y).ok()).unwrap_or(0);
                }
                remote.display = display;
                remote.authenticated = true;
                remote.credential = None;
                let allowed = remote.input_allowed();
                if let Some(session) = self.session() {
                    remote.video.apply(&session, remote.fps_limit);
                }
                drop(remote);
                self.status("验证通过，正在接收画面。");
                self.permissions(allowed);
            }
            "switch_display" => {
                let index = field("display").parse::<usize>().unwrap_or(0);
                let x = field("x").parse::<i32>().unwrap_or(0);
                let y = field("y").parse::<i32>().unwrap_or(0);
                self.0.remote.lock().unwrap().display = Display {
                    index, x, y, ..Display::default()
                };
                self.0.delivery.lock().unwrap().frame = None;
            }
            "permission" if !field("keyboard").is_empty() => {
                let mut remote = self.0.remote.lock().unwrap();
                remote.keyboard_denied = field("keyboard") != "true";
                let allowed = remote.input_allowed();
                drop(remote);
                self.permissions(allowed);
            }
            "set_multiple_windows_session" => {
                let text = "被控设备要求选择 Windows 登录会话，此版本暂不支持。";
                self.0.remote.lock().unwrap().close_reason = Some(text.to_owned());
                self.status(text);
                if let Some(session) = self.session() {
                    session.close();
                }
            }
            "msgbox" => match field("type") {
                "directdesk-account-required" => {
                    let text = field("text");
                    self.0.remote.lock().unwrap().close_reason = Some(text.to_owned());
                    self.event(json!({"event":"account-required","text":text}));
                }
                "input-password" | "re-input-password" => {
                    let mut remote = self.0.remote.lock().unwrap();
                    if !remote.secure {
                        return;
                    }
                    remote.credential = Some(Credential::Password);
                    drop(remote);
                    let text = if field("type") == "input-password" {
                        "请输入被控设备的 RustDesk 连接口令。"
                    } else {
                        "连接口令不正确，请重新输入。"
                    };
                    self.event(json!({"event": "password-required", "text": text}));
                }
                "input-2fa" => {
                    let mut remote = self.0.remote.lock().unwrap();
                    if !remote.secure {
                        return;
                    }
                    remote.credential = Some(Credential::TwoFactor);
                    drop(remote);
                    self.event(json!({"event": "two-factor-required", "text": "请输入被控设备要求的两步验证码。"}));
                }
                "insecure-connection-nocancel-hasclose" => {
                    let text = "加密验证失败，已拒绝本次连接。";
                    self.0.remote.lock().unwrap().close_reason = Some(text.to_owned());
                    self.status(text);
                    if let Some(session) = self.session() {
                        session.continue_insecure_connection(false);
                    }
                }
                "wait-remote-accept-nook" => self.status("等待被控设备批准本次连接。"),
                _ => {
                    let text = match field("text") {
                        "" => field("title"),
                        crate::directdesk_receiver::APPROVAL_DENIED => "被控端拒绝了本次连接。",
                        crate::directdesk_receiver::APPROVAL_UNAVAILABLE => "被控端无法显示确认请求。",
                        text => text,
                    };
                    if !text.is_empty() {
                        if matches!(field("type"), "error" | "error-nocancel" | "error-nocancel-hasclose") {
                            self.0.remote.lock().unwrap().close_reason = Some(text.chars().take(512).collect());
                        }
                        self.status(text);
                    }
                }
            },
            _ => {}
        }
    }

    pub(crate) fn observe_frame(&self, display: usize, image: &mut ImageRgb) {
        let w = image.w;
        let h = image.h;
        let Some(row_bytes) = w.checked_mul(4) else { return; };
        if w == 0 || h == 0 || w > 8192 || h > 8192 || image.raw.len() > MAX_FRAME_BYTES ||
            image.raw.len() % h != 0 || matches!(image.fmt, ImageFormat::Raw)
        {
            return;
        }
        let stride = image.raw.len() / h;
        if stride < row_bytes || stride > row_bytes + 4096 {
            return;
        }
        let mut bytes = std::mem::take(&mut image.raw);
        // libyuv ABGR stores RGBA bytes on little-endian Windows, while WPF expects BGRA.
        if matches!(image.fmt, ImageFormat::ABGR) {
            for row in bytes.chunks_exact_mut(stride) {
                for rgba in row[..row_bytes].chunks_exact_mut(4) {
                    rgba.swap(0, 2);
                }
            }
        }
        let mut remote = self.0.remote.lock().unwrap();
        if !remote.authenticated || !remote.secure || remote.display.index != display {
            image.raw = bytes;
            return;
        }
        let mut pending = self.0.delivery.lock().unwrap();
        if pending.finished {
            image.raw = bytes;
            return;
        }
        remote.display.width = w as i32;
        remote.display.height = h as i32;
        image.raw = pending.frame.take().map(|frame| frame.bytes)
            .unwrap_or_else(|| std::mem::take(&mut pending.back_buffer));
        pending.frame = Some(Frame { width: w as u32, height: h as u32, stride: stride as u32, bytes });
        self.0.updated.notify_one();
    }

    fn take_credential(&self, expected: Credential) -> bool {
        let mut remote = self.0.remote.lock().unwrap();
        if !remote.secure || remote.credential != Some(expected) {
            return false;
        }
        remote.credential = None;
        true
    }

    fn write(&self, output: Output) -> io::Result<()> {
        loop {
            let pending = self.0.delivery.lock().unwrap();
            let mut pending = self.0.updated
                .wait_while(pending, |p| p.events.is_empty() && p.frame.is_none() && !p.finished)
                .unwrap();
            if let Some(event) = pending.events.pop_front() {
                drop(pending);
                output.event(event)?;
            } else if let Some(frame) = pending.frame.take() {
                drop(pending);
                output.frame(frame.width, frame.height, frame.stride, &frame.bytes)?;
                self.0.delivery.lock().unwrap().back_buffer = frame.bytes;
            } else {
                return Ok(());
            }
        }
    }
}

struct Controller {
    session_id: SessionID,
    session: FlutterSession,
    observer: Observer,
    held_keys: HashSet<u32>,
    held_buttons: HashSet<u8>,
    pointer: (i32, i32),
}

impl Controller {
    fn start(id: &str, relay: bool, observer: Observer) -> ResultType<Self> {
        if !(6..=16).contains(&id.len()) || !id.bytes().all(|c| c.is_ascii_digit()) {
            bail!("请输入 6–16 位跨网数字设备码。");
        }
        let session_id = SessionID::new_v4();
        let session = flutter::session_add(
            &session_id, id, false, false, false, false, false, "", relay,
            String::new(), false, None, "",
        )?;
        session.lc.write().unwrap().require_directdesk_explicit_auth();
        session.ui_handler.attach_directdesk_observer(observer.clone());
        observer.0.session.set(Arc::downgrade(&session))
            .map_err(|_| anyhow!("跨网控制进程已有会话。"))?;
        flutter::set_cur_session_id(session_id);
        observer.status("正在建立跨网连接…");
        let worker_session = (*session).clone();
        let worker_observer = observer.clone();
        if let Err(err) = thread::Builder::new().name("directdesk-session".to_owned()).spawn(move || {
            let run = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                let round = worker_session.connection_round_state.lock().unwrap().new_round();
                io_loop(worker_session, round);
            }));
            worker_observer.finish(if run.is_ok() { "跨网连接已结束。" } else { "跨网会话异常退出。" });
        }) {
            crate::flutter_ffi::session_close(session_id);
            return Err(err.into());
        }
        Ok(Self {
            session_id, session, observer, held_keys: HashSet::new(), held_buttons: HashSet::new(),
            pointer: (0, 0),
        })
    }

    fn modifiers(&self) -> (bool, bool, bool, bool) {
        let has = |keys: &[u32]| keys.iter().any(|k| self.held_keys.contains(k));
        (
            has(&[0x12, 0xa4, 0xa5]),
            has(&[0x11, 0xa2, 0xa3]),
            has(&[0x10, 0xa0, 0xa1]),
            has(&[0x5b, 0x5c]),
        )
    }

    fn mouse(&mut self, x: i32, y: i32, button: u8, down: bool, delta: i32) {
        let remote = self.observer.0.remote.lock().unwrap();
        if !remote.input_allowed() || remote.display.width == 0 || remote.display.height == 0 {
            return;
        }
        self.pointer = (x, y);
        let x = x.clamp(0, remote.display.width - 1).saturating_add(remote.display.x);
        let y = y.clamp(0, remote.display.height - 1).saturating_add(remote.display.y);
        drop(remote);
        let (alt, ctrl, shift, command) = self.modifiers();
        let send = |mask: i32, x: i32, y: i32| {
            self.session.send_mouse(mask, x, y, alt, ctrl, shift, command);
        };
        match button {
            0 => send(MOUSE_TYPE_MOVE, x, y),
            1..=3 => {
                if down {
                    self.held_buttons.insert(button);
                } else {
                    self.held_buttons.remove(&button);
                }
                let kind = [MOUSE_BUTTON_LEFT, MOUSE_BUTTON_RIGHT, MOUSE_BUTTON_WHEEL][(button - 1) as usize];
                send(MOUSE_TYPE_MOVE, x, y);
                send((kind << 3) | if down { MOUSE_TYPE_DOWN } else { MOUSE_TYPE_UP }, x, y);
            }
            4 | 5 if delta != 0 => {
                let steps = (delta / 120).clamp(-10, 10);
                let steps = if steps == 0 { delta.signum() } else { steps };
                send(MOUSE_TYPE_WHEEL, 0, steps);
            }
            _ => {}
        }
    }

    fn key(&mut self, vk: u32, down: bool) {
        if !(1..=254).contains(&vk) || !self.observer.0.remote.lock().unwrap().input_allowed() {
            return;
        }
        let scan = unsafe { MapVirtualKeyW(vk, MAPVK_VK_TO_VSC_EX) };
        if scan == 0 {
            return;
        }
        if down {
            self.held_keys.insert(vk);
        } else {
            self.held_keys.remove(&vk);
        }
        // RustDesk uses bit 1 for Caps Lock and bit 2 for Num Lock.
        let caps = unsafe { GetKeyState(VK_CAPITAL) } as i32 & 1;
        let num = unsafe { GetKeyState(VK_NUMLOCK) } as i32 & 1;
        let mode = self.session.get_keyboard_mode();
        self.session.handle_flutter_raw_key_event(
            self.session_id, &mode, "directdesk", vk as i32, scan as i32,
            (caps << 1) | (num << 2), down,
        );
    }
}

impl Drop for Controller {
    fn drop(&mut self) {
        let keys: Vec<_> = self.held_keys.iter().copied().collect();
        for key in keys {
            self.key(key, false);
        }
        let buttons: Vec<_> = self.held_buttons.iter().copied().collect();
        for button in buttons {
            self.mouse(self.pointer.0, self.pointer.1, button, false, 0);
        }
        crate::flutter_ffi::session_close(self.session_id);
    }
}

pub(crate) fn run(mut input: impl BufRead, output: Output) -> ResultType<()> {
    let observer = Observer::default();
    let writer_observer = observer.clone();
    let writer = thread::Builder::new().name("directdesk-output".to_owned())
        .spawn(move || writer_observer.write(output))?;
    let mut controller = None;
    let mut line = Vec::new();
    let result = (|| -> ResultType<()> {
        loop {
            line.clear();
            let count = input.by_ref().take((MAX_COMMAND_BYTES + 1) as u64).read_until(b'\n', &mut line)?;
            if count == 0 {
                break;
            }
            if count > MAX_COMMAND_BYTES {
                bail!("跨网命令超过长度限制。");
            }
            let command = serde_json::from_slice::<Command>(&line);
            line.fill(0);
            match command {
                Ok(Command::Connect { id, relay, quality, fps }) if controller.is_none() => {
                    observer.set_video(VideoSettings::parse(quality, fps)?);
                    controller = Some(Controller::start(&id, relay, observer.clone())?);
                }
                Ok(Command::Close) => break,
                Ok(command) => {
                    let Some(controller) = controller.as_mut() else { continue; };
                    match command {
                        Command::VideoSettings { quality, fps } => {
                            match VideoSettings::parse(quality, fps) {
                                Ok(settings) => observer.set_video(settings),
                                Err(error) => observer.status(error.to_string()),
                            }
                        }
                        Command::Password { password } if !password.is_empty() && password.len() <= 256 => {
                            if observer.take_credential(Credential::Password) {
                                controller.session.login(String::new(), String::new(), password, false);
                            }
                        }
                        Command::TwoFactor { code } if !code.is_empty() && code.len() <= 32 => {
                            if observer.take_credential(Credential::TwoFactor) {
                                controller.session.send2fa(code, false);
                            }
                        }
                        Command::Mouse { x, y, button, down, delta } => controller.mouse(x, y, button, down, delta),
                        Command::Key { vk, down } => controller.key(vk, down),
                        _ => {}
                    }
                }
                Err(_) => bail!("未识别的跨网控制命令。"),
            }
        }
        Ok(())
    })();
    drop(controller);
    observer.finish("跨网连接已结束。");
    let written = writer.join().map_err(|_| anyhow!("跨网输出线程异常退出。"))?;
    result?;
    written?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_authenticated_secure_sessions_publish_frames() {
        let observer = Observer::default();
        let mut frame = ImageRgb::new(ImageFormat::ABGR, 1);
        frame.w = 1;
        frame.h = 1;
        frame.raw = vec![1, 2, 3, 255];

        observer.observe_event("peer_info", &HashMap::new());
        observer.observe_frame(0, &mut frame);
        assert!(observer.0.delivery.lock().unwrap().frame.is_none());

        observer.observe_event(
            "connection_ready",
            &HashMap::from([("secure", json!("true"))]),
        );
        observer.observe_frame(0, &mut frame);
        assert!(observer.0.delivery.lock().unwrap().frame.is_none());

        frame.raw = vec![1, 2, 3, 255];
        observer.observe_event("peer_info", &HashMap::new());
        observer.observe_frame(0, &mut frame);
        let result = observer.0.delivery.lock().unwrap().frame.take().unwrap();
        assert_eq!((result.width, result.height, result.stride), (1, 1, 4));
        assert_eq!(result.bytes, [3, 2, 1, 255]);
    }

    #[test]
    fn revoked_input_permissions_do_not_enable_input_when_login_completes() {
        let observer = Observer::default();
        observer.observe_event(
            "connection_ready",
            &HashMap::from([("secure", json!("true"))]),
        );
        observer.observe_event(
            "permission",
            &HashMap::from([("keyboard", json!("false"))]),
        );
        observer.observe_event("peer_info", &HashMap::new());
        assert!(!observer.0.remote.lock().unwrap().input_allowed());
    }
}
