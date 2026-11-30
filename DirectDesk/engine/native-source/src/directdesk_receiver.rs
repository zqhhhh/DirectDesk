use crate::{
    directdesk_engine::Output,
    ipc::ConnectionTmpl,
    ui_cm_interface::{self, Client, ConnectionManager, InvokeUiCM, ReceiverMemberAction},
};
use hbb_common::{
    bail,
    config::{self, Config},
    log,
    password_security::{self, ApproveMode},
    tokio::{self, io::DuplexStream},
    ResultType,
};
use serde_derive::Deserialize;
use serde_json::{json, Value};
use std::{
    io::{self, BufRead, Read},
    sync::{
        atomic::{AtomicBool, Ordering},
        OnceLock,
    },
    thread,
};

const CONTROL_LINE_LIMIT: u64 = 8192;
const CM_BUFFER_SIZE: usize = 128 * 1024;

static OUTPUT: OnceLock<Output> = OnceLock::new();
static ACTIVE: AtomicBool = AtomicBool::new(false);
static WINDOW_OPEN: AtomicBool = AtomicBool::new(false);

#[derive(Deserialize)]
#[serde(tag = "command", rename_all = "kebab-case")]
enum Command {
    ReceiverStatus,
    ReceiverPassword,
    ReceiverApprove { id: i32 },
    ReceiverDeny { id: i32 },
    ReceiverDisconnect { id: i32 },
    ReceiverWindow { open: bool },
    Close,
}

pub(crate) fn run(mut input: impl BufRead, output: Output) -> ResultType<()> {
    if OUTPUT.set(output.clone()).is_err() {
        bail!("The receiver helper has already been started");
    }
    ACTIVE.store(true, Ordering::Release);
    let active = ActiveReceiver;
    ui_cm_interface::initialize_cm_clipboard();
    thread::Builder::new()
        .name("directdesk-receiver".into())
        .spawn(crate::server::start_directdesk_receiver)?;
    output.event(receiver_state())?;

    let mut line = String::new();
    loop {
        line.clear();
        let count = (&mut input)
            .take(CONTROL_LINE_LIMIT + 1)
            .read_line(&mut line)?;
        if count == 0 {
            return Ok(());
        }
        if count as u64 > CONTROL_LINE_LIMIT {
            bail!("Receiver command exceeds the supported length");
        }
        match serde_json::from_str::<Command>(&line)? {
            Command::ReceiverStatus => output.event(receiver_state())?,
            Command::ReceiverPassword => {
                let password = if password_security::temporary_enabled()
                    && password_security::approve_mode() != ApproveMode::Click
                {
                    password_security::temporary_password()
                } else {
                    String::new()
                };
                output.event(json!({"event":"receiver-password","password":password}))?;
            }
            Command::ReceiverApprove { id } => {
                member_action(&output, id, ReceiverMemberAction::Approve)?
            }
            Command::ReceiverDeny { id } => {
                member_action(&output, id, ReceiverMemberAction::Deny)?
            }
            Command::ReceiverDisconnect { id } => {
                member_action(&output, id, ReceiverMemberAction::Disconnect)?
            }
            Command::ReceiverWindow { open } => WINDOW_OPEN.store(open, Ordering::Release),
            Command::Close => {
                drop(active);
                output.event(json!({"event":"closed","text":"Receiver stopped"}))?;
                return Ok(());
            }
        }
    }
}

struct ActiveReceiver;

impl Drop for ActiveReceiver {
    fn drop(&mut self) {
        WINDOW_OPEN.store(false, Ordering::Release);
        ACTIVE.store(false, Ordering::Release);
        crate::server::input_service::fix_key_down_timeout_at_exit();
    }
}

pub(crate) fn is_receiver() -> bool {
    OUTPUT.get().is_some()
}

pub(crate) fn is_stopping() -> bool {
    is_receiver() && !ACTIVE.load(Ordering::Acquire)
}

pub(crate) fn window_open() -> Option<bool> {
    is_receiver().then(|| ACTIVE.load(Ordering::Acquire) && WINDOW_OPEN.load(Ordering::Acquire))
}

pub(crate) fn connect_cm() -> ResultType<ConnectionTmpl<DuplexStream>> {
    let Some(output) = OUTPUT.get().filter(|_| ACTIVE.load(Ordering::Acquire)) else {
        bail!("The DirectDesk receiver is inactive");
    };
    let (server, manager) = tokio::io::duplex(CM_BUFFER_SIZE);
    let cm = ConnectionManager {
        ui_handler: DirectDeskManager(output.clone()),
    };
    tokio::spawn(ui_cm_interface::serve_directdesk_cm(manager, cm));
    Ok(ConnectionTmpl::new(server))
}

pub(crate) fn report_authorized(id: i32) {
    if let Some((output, client)) = OUTPUT.get().zip(ui_cm_interface::receiver_member(id)) {
        write_update(output, member_event(&client));
    }
}

fn receiver_state() -> Value {
    let online = config::get_online_state() > 0 && Config::get_key_confirmed();
    let note = if config::is_outgoing_only() {
        Some("The saved settings allow outgoing connections only")
    } else if config::option2bool("stop-service", &Config::get_option("stop-service")) {
        Some("Incoming service is disabled by the saved settings")
    } else if Config::get_option("allow-only-conn-window-open") == "Y"
        && !WINDOW_OPEN.load(Ordering::Acquire)
    {
        Some("Incoming connections require the DirectDesk window")
    } else {
        None
    };
    json!({
        "event":"receiver-state",
        "id":Config::get_id(),
        "online":online && note.is_none(),
        "note":note
    })
}

fn member_action(output: &Output, id: i32, action: ReceiverMemberAction) -> io::Result<()> {
    match ui_cm_interface::receiver_member_action(id, action) {
        Ok(()) => Ok(()),
        Err(error) => output.event(json!({"event":"status","text":error.to_string()})),
    }
}

fn member_event(client: &Client) -> Value {
    json!({
        "event":"member",
        "id":client.id,
        "name":client.name.chars().take(128).collect::<String>(),
        "peerId":client.peer_id.chars().take(64).collect::<String>(),
        "pending":!client.authorized
    })
}

// Stock RustDesk recognizes "manually" and "failed" as non-retryable close reasons.
pub(crate) const APPROVAL_DENIED: &str = "The controlled device manually denied this connection.";
pub(crate) const APPROVAL_UNAVAILABLE: &str =
    "The controlled device failed to present the local approval request.";

fn write_update(output: &Output, event: Value) -> bool {
    if let Err(error) = output.event(event) {
        log::trace!("Failed to deliver a DirectDesk receiver event: {error}");
        return false;
    }
    true
}

#[derive(Clone)]
struct DirectDeskManager(Output);

impl InvokeUiCM for DirectDeskManager {
    fn add_connection(&self, client: &Client) {
        if !write_update(&self.0, member_event(client)) && !client.authorized {
            if let Err(error) = ui_cm_interface::receiver_member_action(
                client.id,
                ReceiverMemberAction::Unavailable,
            ) {
                log::trace!("Failed to close the unavailable DirectDesk approval: {error}");
            }
        }
    }

    fn remove_connection(&self, id: i32, _close: bool) {
        write_update(&self.0, json!({"event":"member-closed","id":id}));
    }

    fn new_message(&self, _id: i32, _text: String) {}
    fn change_theme(&self, _dark: String) {}
    fn change_language(&self) {}
    fn show_elevation(&self, _show: bool) {}
    fn update_voice_call_state(&self, _client: &Client) {}
    fn file_transfer_log(&self, _action: &str, _log: &str) {}
}
