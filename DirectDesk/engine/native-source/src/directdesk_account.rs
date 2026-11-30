use crate::{
    directdesk_engine::Output,
    hbbs_http::{account::AuthBody, HbbHttpResponse},
    ui_interface,
};
use hbb_common::{
    anyhow::anyhow,
    config::{self, Config},
    ResultType,
};
use reqwest::{blocking::Client, redirect::Policy, StatusCode};
use serde_derive::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::{
    fmt, fs,
    io::{self, BufRead, Read, Write},
    os::windows::ffi::OsStrExt,
    path::{Path, PathBuf},
    ptr,
    sync::{Arc, Mutex},
    thread,
    time::{Duration, Instant},
};
use url::Url;
use winapi::{
    shared::minwindef::HLOCAL,
    um::{
        dpapi::{CryptProtectData, CryptUnprotectData, CRYPTPROTECT_UI_FORBIDDEN},
        handleapi::CloseHandle,
        synchapi::{CreateMutexW, ReleaseMutex, WaitForSingleObject},
        winbase::{
            LocalFree, MoveFileExW, MOVEFILE_REPLACE_EXISTING, MOVEFILE_WRITE_THROUGH,
            WAIT_ABANDONED_0, WAIT_OBJECT_0,
        },
        wincrypt::DATA_BLOB,
        winnt::HANDLE,
    },
};

const API: &str = "https://admin.rustdesk.com";
const TIMEOUT: Duration = Duration::from_secs(180);
const MAX_RESPONSE: u64 = 64 * 1024;
const MAX_CREDENTIAL: u64 = 16 * 1024;
const USER_FILE: &str = "directdesk-public-account.bin";
const ERROR: &str = "无法完成 GitHub 登录，请检查网络后重试。";
const ACCOUNT_REQUIRED: &str = "公共服务器需要先用 GitHub 登录。";

#[derive(Deserialize)]
#[serde(tag = "command", rename_all = "kebab-case")]
enum Command {
    AccountStatus,
    AccountStart,
    AccountCancel,
    AccountLogout,
    Close,
}

#[derive(Deserialize)]
struct AuthUrl {
    code: String,
    url: Url,
}

#[derive(Serialize, Deserialize)]
struct SavedAccount {
    token: String,
    user: String,
}

#[derive(Clone)]
enum State {
    SignedOut,
    Starting,
    Waiting(String),
    SignedIn(String),
    Error(&'static str),
}

impl State {
    fn event(&self) -> Value {
        match self {
            Self::SignedOut => json!({"event":"account-state","state":"signed-out"}),
            Self::Starting => json!({"event":"account-state","state":"starting"}),
            Self::Waiting(url) => json!({"event":"account-state","state":"waiting","url":url}),
            Self::SignedIn(user) => json!({"event":"account-state","state":"signed-in","user":user}),
            Self::Error(error) => json!({"event":"account-state","state":"error","error":error}),
        }
    }
}

struct Attempt {
    generation: u64,
    state: State,
}

impl Attempt {
    fn update(&mut self, output: &Output, state: State) -> io::Result<()> {
        self.state = state;
        output.event(self.state.event())
    }
}

pub(crate) fn run(mut input: impl BufRead, output: Output) -> ResultType<()> {
    let attempt = Arc::new(Mutex::new(Attempt { generation: 0, state: local_state() }));
    let mut line = Vec::new();
    loop {
        line.clear();
        let count = input.by_ref().take(4097).read_until(b'\n', &mut line)?;
        if count == 0 || count > 4096 {
            break;
        }
        match serde_json::from_slice::<Command>(&line)? {
            Command::AccountStatus => {
                let mut flow = attempt.lock().unwrap();
                if matches!(flow.state, State::SignedOut | State::SignedIn(_)) {
                    flow.state = local_state();
                }
                output.event(flow.state.event())?;
            }
            Command::AccountStart => {
                let mut flow = attempt.lock().unwrap();
                if matches!(flow.state, State::Starting | State::Waiting(_)) {
                    continue;
                }
                if !is_public_configuration() {
                    flow.update(&output, State::Error("GitHub 登录适用于 RustDesk 公共服务器。"))?;
                    continue;
                }
                flow.generation = flow.generation.wrapping_add(1);
                let generation = flow.generation;
                flow.update(&output, State::Starting)?;
                let attempt = attempt.clone();
                let output = output.clone();
                thread::spawn(move || {
                    if let Err(error) = authorize(&attempt, &output, generation) {
                        let _ = publish(&attempt, &output, generation, State::Error(error));
                    }
                });
            }
            Command::AccountCancel => {
                let mut flow = attempt.lock().unwrap();
                flow.generation = flow.generation.wrapping_add(1);
                flow.update(&output, local_state())?;
            }
            Command::AccountLogout => {
                let mut flow = attempt.lock().unwrap();
                flow.generation = flow.generation.wrapping_add(1);
                match take_saved(None) {
                    Ok(saved) => {
                        // Match the stock client's bounded best-effort logout. It clears local
                        // state even when the public service is temporarily unavailable.
                        if let Some(saved) = saved {
                            let _ = logout_remote(saved);
                        }
                        flow.update(&output, State::SignedOut)?;
                    }
                    Err(_) => flow.update(&output, State::Error("无法清除本机的登录记录。"))?,
                }
            }
            Command::Close => break,
        }
    }
    Ok(())
}

fn publish(
    attempt: &Arc<Mutex<Attempt>>,
    output: &Output,
    generation: u64,
    state: State,
) -> io::Result<bool> {
    let mut flow = attempt.lock().unwrap();
    if flow.generation != generation {
        return Ok(false);
    }
    flow.update(output, state)?;
    Ok(true)
}

fn current(attempt: &Arc<Mutex<Attempt>>, generation: u64) -> bool {
    attempt.lock().unwrap().generation == generation
}

fn authorize(
    attempt: &Arc<Mutex<Attempt>>,
    output: &Output,
    generation: u64,
) -> Result<(), &'static str> {
    // Follow RustDesk's account.rs / user_model.dart flow. Keep HTTP bodies, URL
    // query codes and access tokens out of error formatting and native logs.
    let client = http(Duration::from_secs(10)).map_err(|_| ERROR)?;
    let options: Vec<String> = serde_json::from_slice(
        &read_response(client.get(format!("{API}/api/login-options")).send().map_err(|_| ERROR)?)
            .map_err(|_| ERROR)?,
    ).map_err(|_| ERROR)?;
    let provider = github_provider(&options).ok_or("公共服务器当前没有提供 GitHub 登录。")?;
    let id = Config::get_id();
    let uuid = ui_interface::get_uuid();
    if id.is_empty() || uuid.is_empty() || !current(attempt, generation) {
        return Err(ERROR);
    }
    let response = client.post(format!("{API}/api/oidc/auth")).json(&json!({
        "op": provider, "id": id, "uuid": uuid,
        "deviceInfo": ui_interface::get_login_device_info(), "apiDomain": API,
    })).send().map_err(|_| ERROR)?;
    let auth_body = read_response(response).map_err(|_| ERROR)?;
    let HbbHttpResponse::Data(auth) =
        HbbHttpResponse::<AuthUrl>::parse(std::str::from_utf8(&auth_body).map_err(|_| ERROR)?)
            .map_err(|_| ERROR)?
    else { return Err(ERROR); };
    if !github_url(&auth.url) || auth.code.is_empty() || auth.code.len() > 2048 {
        return Err("公共服务器返回了无效的 GitHub 授权地址。");
    }
    if !publish(attempt, output, generation, State::Waiting(auth.url.into())).map_err(|_| ERROR)? {
        return Ok(());
    }
    let began = Instant::now();
    let query_url = Url::parse_with_params(
        &format!("{API}/api/oidc/auth-query"), &[("code", &auth.code), ("id", &id), ("uuid", &uuid)],
    ).map_err(|_| ERROR)?;
    while current(attempt, generation) && began.elapsed() < TIMEOUT {
        if let Ok(response) = client.get(query_url.clone()).send() {
            if let Ok(bytes) = read_response(response) {
                match std::str::from_utf8(&bytes).ok().and_then(|s| HbbHttpResponse::<AuthBody>::parse(s).ok()) {
                    Some(HbbHttpResponse::Data(body)) => {
                        if body.r#type != "access_token"
                            || body.user.status != crate::hbbs_http::account::UserStatus::Normal
                            || body.user.third_auth_type.as_deref().is_some_and(|op| !op.eq_ignore_ascii_case("github"))
                            || !safe_token(&body.access_token)
                        {
                            return Err("公共服务器未授予可用的 GitHub 登录凭据。");
                        }
                        let user = body.user.name.trim().chars().filter(|c| !c.is_control()).take(80).collect::<String>();
                        let saved = SavedAccount { token: body.access_token, user };
                        let mut flow = attempt.lock().unwrap();
                        if generation != flow.generation {
                            return Ok(());
                        }
                        save(&saved).map_err(|_| "无法安全保存本机的登录记录。")?;
                        flow.update(output, State::SignedIn(saved.user)).map_err(|_| ERROR)?;
                        return Ok(());
                    }
                    Some(HbbHttpResponse::Error(message)) if !message.contains("No authed oidc is found") => {
                        return Err("公共服务器未完成授权，请重新登录。");
                    }
                    _ => {}
                }
            }
        }
        thread::sleep(Duration::from_secs(1));
    }
    if !current(attempt, generation) { return Ok(()); }
    Err("GitHub 登录已超时，请重新发起。")
}

fn http(timeout: Duration) -> ResultType<Client> {
    Ok(Client::builder()
        .https_only(true)
        .redirect(Policy::none())
        .connect_timeout(timeout)
        .timeout(timeout)
        .build()?)
}

fn read_response(response: reqwest::blocking::Response) -> ResultType<Vec<u8>> {
    // Upstream's auth-query returns JSON error bodies while authorization is pending.
    // Reject redirects and auth failures before parsing any body.
    let status = response.status();
    if !status.is_success() && status != StatusCode::BAD_REQUEST && status != StatusCode::NOT_FOUND {
        return Err(anyhow!("Unexpected public account response"));
    }
    let mut bytes = Vec::new();
    response.take(MAX_RESPONSE + 1).read_to_end(&mut bytes)?;
    if bytes.len() as u64 > MAX_RESPONSE {
        return Err(anyhow!("Oversized public account response"));
    }
    Ok(bytes)
}

fn github_provider(options: &[String]) -> Option<String> {
    #[derive(Deserialize)]
    struct Provider { name: String }
    if let Some(common) = options.iter().find_map(|option| option.strip_prefix("common-oidc/")) {
        let providers: Vec<Provider> = serde_json::from_str(common).ok()?;
        return providers.into_iter().map(|p| p.name).find(|name| name.eq_ignore_ascii_case("github"));
    }
    options.iter().filter_map(|option| option.strip_prefix("oidc/"))
        .find(|name| name.eq_ignore_ascii_case("github")).map(str::to_owned)
}

fn github_url(url: &Url) -> bool {
    if url.scheme() != "https" || url.host_str() != Some("github.com") || url.port().is_some()
        || !url.username().is_empty() || url.password().is_some() || url.fragment().is_some()
        || url.path() != "/login/oauth/authorize" || url.as_str().len() > 8192
    {
        return false;
    }
    let mut client_id = false;
    let mut state = false;
    for (name, value) in url.query_pairs() {
        if name == "client_id" {
            if client_id || value.is_empty() { return false; }
            client_id = true;
        }
        if name == "state" {
            if state || value.is_empty() { return false; }
            state = true;
        }
        if name == "redirect_uri" && !Url::parse(&value).ok().is_some_and(|callback| {
            callback.scheme() == "https" && callback.host_str() == Some("admin.rustdesk.com")
                && callback.port().is_none() && callback.username().is_empty()
                && callback.password().is_none() && callback.fragment().is_none()
        }) {
            return false;
        }
    }
    client_id && state
}

fn safe_token(token: &str) -> bool {
    !token.is_empty() && token.len() <= 8192 &&
        token.bytes().all(|b| b.is_ascii_graphic())
}

pub(crate) fn is_public_configuration() -> bool {
    ui_interface::get_api_server() == API
        && Config::get_option("custom-rendezvous-server").is_empty()
        && Config::get_option("relay-server").is_empty()
        && !config::use_ws()
        && Config::get_rendezvous_servers().iter().all(|server| crate::is_public(server))
}

pub(crate) fn rendezvous_token() -> String {
    if !is_public_configuration() { return String::new(); }
    load().ok().flatten().map(|saved| saved.token).unwrap_or_default()
}

pub(crate) fn protect_rendezvous(server: &str, key: &str, token: &str) -> ResultType<bool> {
    if token.is_empty() { return Ok(false); }
    if !crate::is_public(server) || key != config::RS_PUB_KEY || config::use_ws() {
        return Err(anyhow!("公共服务器凭据只能用于已验证的 RustDesk 公共服务器。"));
    }
    Ok(true)
}

fn local_state() -> State {
    match load() {
        Ok(Some(saved)) => State::SignedIn(saved.user),
        Ok(None) => State::SignedOut,
        Err(_) => State::Error("无法读取本机的登录记录，可以重新授权。"),
    }
}

fn logout_remote(saved: SavedAccount) -> ResultType<()> {
    http(Duration::from_secs(2))?
        .post(format!("{API}/api/logout"))
        .bearer_auth(&saved.token)
        .json(&json!({"id":Config::get_id(),"uuid":ui_interface::get_uuid()}))
        .send()?;
    Ok(())
}

#[derive(Debug)]
pub(crate) struct AccountRequired;

impl fmt::Display for AccountRequired {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str(ACCOUNT_REQUIRED)
    }
}

impl std::error::Error for AccountRequired {}

// This text arrives only in the rendezvous response's failure fields. Do not infer
// account policy from remote desktop login errors or any peer-provided label.
pub(crate) fn is_account_refusal(server: &str, reason: &str) -> bool {
    if !is_public_configuration() || !crate::is_public(server) { return false; }
    let reason = reason.to_ascii_lowercase();
    reason.contains("public server") && (reason.contains("requires users to log in before connecting")
        || reason.contains("please log in first and try again"))
}

pub(crate) fn reject_token(token: &str) {
    if !token.is_empty() {
        let _ = take_saved(Some(token));
    }
}

struct ProfileLock(HANDLE);

impl ProfileLock {
    fn take() -> io::Result<Self> {
        let name = wide(Path::new(r"Local\DirectDesk.PublicOAuth.v1"));
        let handle = unsafe { CreateMutexW(ptr::null_mut(), 0, name.as_ptr()) };
        if handle.is_null() { return Err(io::Error::last_os_error()); }
        let state = unsafe { WaitForSingleObject(handle, 3000) };
        if state == WAIT_OBJECT_0 || state == WAIT_ABANDONED_0 { return Ok(Self(handle)); }
        unsafe { CloseHandle(handle); }
        Err(io::Error::new(io::ErrorKind::TimedOut, "Account profile busy"))
    }
}

impl Drop for ProfileLock {
    fn drop(&mut self) {
        unsafe {
            ReleaseMutex(self.0);
            CloseHandle(self.0);
        }
    }
}

fn load() -> ResultType<Option<SavedAccount>> {
    let _lock = ProfileLock::take()?;
    load_locked(&Config::path(USER_FILE))
}

fn load_locked(path: &Path) -> ResultType<Option<SavedAccount>> {
    let file = match fs::File::open(path) {
        Ok(file) => file,
        Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(None),
        Err(error) => return Err(error.into()),
    };
    let mut bytes = Vec::new();
    file.take(MAX_CREDENTIAL + 1).read_to_end(&mut bytes)?;
    if bytes.len() as u64 > MAX_CREDENTIAL { return Err(anyhow!("Account record exceeds limit")); }
    let mut clear = dpapi(&mut bytes, false)?;
    let saved: Result<SavedAccount, _> = serde_json::from_slice(&clear);
    clear.fill(0);
    let saved = saved?;
    if !safe_token(&saved.token) || saved.user.chars().count() > 80 || saved.user.chars().any(char::is_control) {
        return Err(anyhow!("Account record is invalid"));
    }
    Ok(Some(saved))
}

fn save(saved: &SavedAccount) -> ResultType<()> {
    let mut clear = serde_json::to_vec(saved)?;
    let encrypted = dpapi(&mut clear, true);
    clear.fill(0);
    let encrypted = encrypted?;
    if encrypted.len() as u64 > MAX_CREDENTIAL { return Err(anyhow!("Account record exceeds limit")); }
    let _lock = ProfileLock::take()?;
    let path = Config::path(USER_FILE);
    let temporary = path.with_extension(format!("{}.new", hbb_common::uuid::Uuid::new_v4()));
    let write = (|| -> ResultType<()> {
        let mut file = fs::OpenOptions::new().write(true).create_new(true).open(&temporary)?;
        file.write_all(&encrypted)?;
        file.sync_all()?;
        drop(file);
        let from = wide(&temporary);
        let to = wide(&path);
        if unsafe { MoveFileExW(from.as_ptr(), to.as_ptr(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) } == 0 {
            return Err(io::Error::last_os_error().into());
        }
        Ok(())
    })();
    if write.is_err() { let _ = fs::remove_file(temporary); }
    write
}

fn take_saved(expected: Option<&str>) -> ResultType<Option<SavedAccount>> {
    let _lock = ProfileLock::take()?;
    let path: PathBuf = Config::path(USER_FILE);
    let account = match load_locked(&path) {
        Ok(value) => value,
        Err(_) if expected.is_none() => None, // Allow clearing a damaged local record.
        Err(error) => return Err(error),
    };
    if let Some(expected) = expected {
        if !account.as_ref().is_some_and(|value| value.token == expected) { return Ok(None); }
    }
    match fs::remove_file(path) {
        Ok(()) => {}
        Err(error) if error.kind() == io::ErrorKind::NotFound => {}
        Err(error) => return Err(error.into()),
    }
    Ok(account)
}

fn wide(path: &Path) -> Vec<u16> {
    path.as_os_str().encode_wide().chain(std::iter::once(0)).collect()
}

fn dpapi(bytes: &mut [u8], encrypt: bool) -> io::Result<Vec<u8>> {
    let mut input = DATA_BLOB { cbData: bytes.len() as u32, pbData: bytes.as_mut_ptr() };
    let mut entropy_bytes = *b"DirectDesk/public-account/v1";
    let mut entropy = DATA_BLOB { cbData: entropy_bytes.len() as u32, pbData: entropy_bytes.as_mut_ptr() };
    let mut output = DATA_BLOB { cbData: 0, pbData: ptr::null_mut() };
    unsafe {
        let ok = if encrypt {
            CryptProtectData(&mut input, ptr::null(), &mut entropy, ptr::null_mut(),
                ptr::null_mut(), CRYPTPROTECT_UI_FORBIDDEN, &mut output)
        } else {
            CryptUnprotectData(&mut input, ptr::null_mut(), &mut entropy, ptr::null_mut(),
                ptr::null_mut(), CRYPTPROTECT_UI_FORBIDDEN, &mut output)
        };
        if ok == 0 { return Err(io::Error::last_os_error()); }
        if output.pbData.is_null() || output.cbData == 0 {
            if !output.pbData.is_null() { LocalFree(output.pbData as HLOCAL); }
            return Err(io::Error::new(io::ErrorKind::InvalidData, "Empty protected data"));
        }
        let data = std::slice::from_raw_parts_mut(output.pbData, output.cbData as usize);
        let result = data.to_vec();
        data.fill(0);
        LocalFree(output.pbData as HLOCAL);
        Ok(result)
    }
}
