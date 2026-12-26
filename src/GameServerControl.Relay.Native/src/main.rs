mod firewall;

use axum::{Json, Router, extract::{DefaultBodyLimit, Path as ApiPath, Request, State, rejection::JsonRejection},
    http::{StatusCode, header::AUTHORIZATION}, middleware::{self, Next},
    response::{IntoResponse, Response}, routing::get};
use firewall::Firewall;
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{env, fs, io::Write, path::{Path, PathBuf}, sync::{Arc, RwLock, atomic::{AtomicBool, Ordering}}, time::{Duration, Instant}, collections::HashMap};
use subtle::ConstantTimeEq;
use time::{OffsetDateTime, format_description::well_known::Rfc3339};
use tokio::{net::TcpListener, sync::Mutex};

type Routes = Vec<Route>;
type Result<T> = std::result::Result<T, String>;

#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Debug, Serialize, Deserialize)]
enum Protocol { #[serde(alias = "tcp", alias = "TCP")] Tcp, #[serde(alias = "udp", alias = "UDP")] Udp }

#[derive(Clone, PartialEq, Eq, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Port {
    #[serde(alias="Name")] name: String,
    #[serde(alias="Protocol")] protocol: Protocol,
    #[serde(alias="PublicPort")] public_port: u16,
    #[serde(alias="PublicEndPort")] public_end_port: Option<u16>,
    #[serde(alias="TargetPort")] target_port: u16,
    #[serde(alias="TargetEndPort")] target_end_port: Option<u16>,
}

#[derive(Clone, PartialEq, Eq, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Route {
    #[serde(alias="ServerId")] server_id: String,
    #[serde(alias="TargetAddress")] target_address: String,
    #[serde(alias="Ports")] ports: Vec<Port>,
}


#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct SecuritySettings {
    #[serde(alias = "StrictForwarding")] strict_forwarding: bool,
    #[serde(alias = "PublicIpv4")] public_ipv4: Option<String>,
    #[serde(alias = "LeaseSeconds")] lease_seconds: u64,
}
impl SecuritySettings {
    fn validate(&self) -> Result<()> {
        if self.lease_seconds != 0 && !(90..=3600).contains(&self.lease_seconds) {
            return Err("Lease must be disabled (0) or between 90 and 3600 seconds.".into());
        }
        if let Some(ip) = &self.public_ipv4 {
            let parsed: std::net::Ipv4Addr = ip.parse().map_err(|_| "Public IPv4 must be a canonical IPv4 address.")?;
            if parsed.is_unspecified() || parsed.to_string() != *ip {
                return Err("Public IPv4 must be a canonical IPv4 address.".into());
            }
        }
        if self.lease_seconds != 0 && !self.strict_forwarding {
            return Err("Agent leases require strict forwarding.".into());
        }
        if self.strict_forwarding && self.public_ipv4.is_none() {
            return Err("Strict forwarding requires the VPS destination IPv4.".into());
        }
        Ok(())
    }
}
fn security_path(path: &Path) -> PathBuf {
    let mut name = path.as_os_str().to_os_string();
    name.push(".security.json");
    PathBuf::from(name)
}

struct Config {
    bind: String,
    token: String,
    state: PathBuf,
    fw: Firewall,
}

impl Config {
    fn load() -> Result<Self> {
        let content_root = env::current_exe().map_err(|e| e.to_string())?.parent()
            .ok_or("Missing executable directory")?.to_owned();
        let mut values = std::collections::BTreeMap::new();
        let environment = env::var("ASPNETCORE_ENVIRONMENT").or_else(|_| env::var("DOTNET_ENVIRONMENT")).unwrap_or("Production".into());
        for path in [content_root.join("appsettings.json"), content_root.join(format!("appsettings.{environment}.json"))] {
            match fs::read_to_string(path) {
                Ok(text) => {
                    let parsed: Value = serde_json::from_str(&text).map_err(|e| e.to_string())?;
                    if let Some(relay) = parsed.get("Relay").and_then(Value::as_object) {
                        for (key, value) in relay { values.insert(key.to_ascii_lowercase(), value.as_str().map(str::to_owned).unwrap_or_else(|| value.to_string())); }
                    }
                }
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => (),
                Err(e) => return Err(e.to_string()),
            }
        }
        for (key, value) in env::vars() {
            if let Some(key) = key.to_ascii_lowercase().strip_prefix("relay__") { values.insert(key.to_owned(), value); }
        }
        let mut args = env::args().skip(1);
        while let Some(arg) = args.next() {
            if let Some(option) = arg.strip_prefix("--") {
                let (key, val) = if let Some((k,v)) = option.split_once('=') { (k.to_owned(),v.to_owned()) }
                    else { (option.to_owned(), args.next().ok_or("Missing option value")?) };
                if let Some(key) = key.to_ascii_lowercase().strip_prefix("relay:") { values.insert(key.to_owned(), val); }
                else { return Err("Unsupported command-line option in native Relay preview.".into()); }
            } else { return Err("Unsupported command-line option in native Relay preview.".into()); }
        }
        let read = |key: &str, fallback: &str| values.get(key).cloned().unwrap_or_else(|| fallback.to_owned());
        let bind = read("bind", "http://127.0.0.1:5100");
        let bind = bind.strip_prefix("http://").ok_or("Native Relay preview supports HTTP on a protected Tailnet only, not HTTPS.")?.to_owned();
        let token = read("apitoken", "");
        if token.encode_utf16().count() < 24 { return Err("Relay:ApiToken must be configured with at least 24 characters.".into()); }
        let state = PathBuf::from(read("statepath", "/var/lib/gameservercontrol-relay/routes.json"));
        let state = if state.is_absolute() { state } else { content_root.join(state) };
        let iptables = read("iptablespath", "iptables");
        let save_default = if Path::new(&iptables).is_absolute() {
            Path::new(&iptables).with_file_name("iptables-save").to_string_lossy().into_owned()
        } else { "iptables-save".into() };
        let mut fw = Firewall::new(iptables, read("iptablessavepath", &save_default), read("publicinterface", ""),
            read("tailscaleinterface", "tailscale0"), read("allownontailscaletargets", "false").eq_ignore_ascii_case("true"));
        fw.restore_executable = values.get("iptablesrestorepath").cloned();
        match fs::read(security_path(&state)) {
            Ok(raw) => {
                let settings: SecuritySettings = serde_json::from_slice(&raw).map_err(|e| e.to_string())?;
                settings.validate()?;
                fw.security = Some(settings);
            }
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => (),
            Err(e) => return Err(e.to_string()),
        }
        if fw.public.trim().is_empty() || fw.tailscale.trim().is_empty() { return Err("Relay interfaces are required.".into()); }
        Ok(Self { bind, token, state, fw })
    }
}

fn forwarding() -> bool {
    fs::read_to_string("/proc/sys/net/ipv4/ip_forward").is_ok_and(|s| s.trim() == "1")
}

fn load_routes(path: &Path) -> Result<Routes> {
    let mut routes: Routes = match fs::read(path) {
        Ok(data) => serde_json::from_slice(&data).map_err(|e| format!("Cannot load Relay state: {e}"))?,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => vec![],
        Err(e) => return Err(e.to_string()),
    };
    sort_routes(&mut routes);
    Ok(routes)
}

fn sort_routes(routes: &mut Routes) {
    routes.sort_by_cached_key(|r| r.server_id.to_ascii_lowercase());
}

fn persist<T: Serialize>(path: &Path, routes: &T) -> Result<()> {
    let parent = path.parent().ok_or("Missing state file directory")?;
    fs::create_dir_all(parent).map_err(|e| e.to_string())?;
    let mut tmp = tempfile::NamedTempFile::new_in(parent).map_err(|e| e.to_string())?;
    serde_json::to_writer_pretty(tmp.as_file_mut(), routes).map_err(|e| e.to_string())?;
    tmp.flush().map_err(|e| e.to_string())?;
    tmp.as_file().sync_all().map_err(|e| e.to_string())?;
    tmp.persist(path).map_err(|e| e.to_string())?;
    Ok(())
}

struct Engine { firewall: Firewall, path: PathBuf, routes: Routes, renewed: HashMap<String, Instant> }
impl Engine {
    fn active(&self, routes: &[Route]) -> Routes {
        let lease = self.firewall.security.as_ref().map_or(0, |s| s.lease_seconds);
        routes.iter().filter(|r| lease == 0 || self.renewed.get(&r.server_id.to_ascii_lowercase())
            .is_some_and(|time| time.elapsed() < Duration::from_secs(lease))).cloned().collect()
    }
    fn repair(&mut self) {
        let active = self.active(&self.routes);
        if let Err(e) = self.firewall.rebuild(&active) { eprintln!("Relay rollback failed: {e}"); }
    }
}

#[derive(Clone)]
struct App {
    token: Arc<[u8]>,
    public: String,
    tailscale: String,
    engine: Arc<Mutex<Engine>>,
    view: Arc<RwLock<Routes>>,
    stopping: Arc<AtomicBool>,
}

async fn authorized(State(app): State<App>, request: Request, next: Next) -> Response {
    let good = request.headers().get(AUTHORIZATION).and_then(|v| v.to_str().ok()).is_some_and(|header| {
        header.get(..7).is_some_and(|p| p.eq_ignore_ascii_case("Bearer ")) &&
        header.get(7..).is_some_and(|token| bool::from(token.trim().as_bytes().ct_eq(&app.token)))
    });
    if !good { return error(StatusCode::UNAUTHORIZED, "Unauthorized"); }
    next.run(request).await
}

fn error(code: StatusCode, message: impl Into<String>) -> Response {
    (code, Json(json!({ "error": message.into() }))).into_response()
}

async fn health(State(app): State<App>) -> Json<Value> {
    let forward = forwarding();
    let count = app.view.read().unwrap().len();
    Json(json!({ "ok": forward, "ipForwarding": forward, "publicInterface": app.public,
        "tailscaleInterface": app.tailscale, "routeSets": count,
        "ts": OffsetDateTime::now_utc().format(&Rfc3339).unwrap_or_default() }))
}

async fn list_routes(State(app): State<App>) -> Json<Routes> { Json(app.view.read().unwrap().clone()) }

async fn route(State(app): State<App>, ApiPath(id): ApiPath<String>) -> Response {
    let routes = app.view.read().unwrap();
    routes.iter().find(|r| r.server_id.eq_ignore_ascii_case(&id)).map_or_else(
        || StatusCode::NOT_FOUND.into_response(), |r| Json(r.clone()).into_response())
}

async fn mutate(app: App, id: String, definition: Option<Route>) -> Response {
    if app.stopping.load(Ordering::Acquire) { return StatusCode::SERVICE_UNAVAILABLE.into_response(); }
    let guard = app.engine.clone().lock_owned().await;
    if app.stopping.load(Ordering::Acquire) { return StatusCode::SERVICE_UNAVAILABLE.into_response(); }
    // iptables and state writes are blocking; serialize them off the async I/O
    // thread. Retain the owned guard until the entire operation completes.
    match tokio::task::spawn_blocking(move || {
        let mut engine = guard;
        let mut new_routes = engine.routes.clone();
        let existing = new_routes.iter().position(|r| r.server_id.eq_ignore_ascii_case(&id));
        if let Some(new) = &definition {
            if let Some(idx) = existing {
                if &new_routes[idx] == new {
                    let key = id.to_ascii_lowercase();
                    let previous = engine.renewed.insert(key.clone(), Instant::now());
                    let active = engine.active(&new_routes);
                    return match engine.firewall.ensure(&active) {
                        Ok(()) => Json(new.clone()).into_response(),
                        Err(e) => {
                            if let Some(time) = previous { engine.renewed.insert(key, time); }
                            else { engine.renewed.remove(&key); }
                            engine.repair();
                            error(StatusCode::BAD_GATEWAY, e)
                        },
                    };
                }
                new_routes.remove(idx);
            }
            new_routes.push(new.clone());
        } else if let Some(idx) = existing {
            new_routes.remove(idx);
        } else {
            return StatusCode::NO_CONTENT.into_response();
        }
        sort_routes(&mut new_routes);
        if let Err(e) = firewall::validate(&new_routes, engine.firewall.allow_non_tailscale) {
            return error(StatusCode::BAD_REQUEST, e);
        }
        let key = id.to_ascii_lowercase();
        let previous = if definition.is_some() { engine.renewed.insert(key.clone(), Instant::now()) }
            else { engine.renewed.remove(&key) };
        let active = engine.active(&new_routes);
        if let Err(e) = engine.firewall.rebuild(&active).and_then(|_| persist(&engine.path, &new_routes)) {
            if let Some(time) = previous { engine.renewed.insert(key, time); }
            else { engine.renewed.remove(&key); }
            engine.repair();
            return error(StatusCode::BAD_GATEWAY, e);
        }
        engine.routes = new_routes.clone();
        *app.view.write().unwrap() = new_routes;
        definition.map_or_else(|| StatusCode::NO_CONTENT.into_response(), |r| Json(r).into_response())
    }).await {
        Ok(response) => response,
        Err(e) => error(StatusCode::INTERNAL_SERVER_ERROR, e.to_string()),
    }
}

async fn put_route(State(app): State<App>, ApiPath(id): ApiPath<String>, body: std::result::Result<Json<Route>, JsonRejection>) -> Response {
    let definition = match body { Ok(Json(r)) => r, Err(e) => return error(StatusCode::BAD_REQUEST, e.body_text()) };
    if !id.eq_ignore_ascii_case(&definition.server_id) { return error(StatusCode::BAD_REQUEST, "Route serverId must match the URL."); }
    if !forwarding() { return error(StatusCode::SERVICE_UNAVAILABLE, "IPv4 forwarding is disabled on the relay host."); }
    mutate(app, id, Some(definition)).await
}

async fn delete_route(State(app): State<App>, ApiPath(id): ApiPath<String>) -> Response { mutate(app, id, None).await }

async fn get_security(State(app): State<App>) -> Response {
    let guard = app.engine.clone().lock_owned().await;
    match tokio::task::spawn_blocking(move || {
        let engine = guard;
        let active = engine.active(&engine.routes);
        let inactive: Routes = engine.routes.iter().filter(|r| !active.contains(r)).cloned().collect();
        let diagnostics = engine.firewall.security_tool("diagnostics", &active).unwrap_or_else(|e|
            json!({"backend":"unknown","guardPresent":false,"warnings":[e]}));
        Json(json!({"settings": engine.firewall.security.clone().unwrap_or_default(),
            "transactional": engine.firewall.security.is_some(), "activeRoutes": active,
            "inactiveRoutes": inactive, "diagnostics": diagnostics})).into_response()
    }).await {
        Ok(response) => response,
        Err(e) => error(StatusCode::INTERNAL_SERVER_ERROR, e.to_string()),
    }
}

async fn put_security(State(app): State<App>, Json(settings): Json<SecuritySettings>) -> Response {
    if let Err(e) = settings.validate() { return error(StatusCode::BAD_REQUEST, e); }
    let guard = app.engine.clone().lock_owned().await;
    if app.stopping.load(Ordering::Acquire) { return StatusCode::SERVICE_UNAVAILABLE.into_response(); }
    match tokio::task::spawn_blocking(move || {
        let mut engine = guard;
        let previous = engine.firewall.security.clone();
        engine.firewall.security = Some(settings.clone());
        let active = engine.active(&engine.routes);
        if let Err(e) = engine.firewall.rebuild(&active).and_then(|_| persist(&security_path(&engine.path), &settings)) {
            engine.firewall.security = Some(previous.clone().unwrap_or_default());
            engine.repair();
            if previous.is_none() {
                engine.firewall.security = None;
                engine.repair();
            }
            return error(StatusCode::BAD_GATEWAY, e);
        }
        Json(settings).into_response()
    }).await {
        Ok(response) => response,
        Err(e) => error(StatusCode::INTERNAL_SERVER_ERROR, e.to_string()),
    }
}

async fn signal(app: App) {
    let mut terminate = tokio::signal::unix::signal(tokio::signal::unix::SignalKind::terminate()).expect("Register SIGTERM");
    tokio::select! { _ = terminate.recv() => (), _ = tokio::signal::ctrl_c() => () }
    app.stopping.store(true, Ordering::Release);
}

async fn run() -> Result<()> {
    let config = Config::load()?;
    let routes = load_routes(&config.state)?;
    firewall::validate(&routes, config.fw.allow_non_tailscale)?;
    let listener = TcpListener::bind(&config.bind).await.map_err(|e| e.to_string())?;
    let app = App {
        token: config.token.into_bytes().into(), public: config.fw.public.clone(),
        tailscale: config.fw.tailscale.clone(), view: Arc::new(RwLock::new(routes.clone())),
        engine: Arc::new(Mutex::new(Engine { firewall: config.fw, path: config.state, routes, renewed: HashMap::new() })),
        stopping: Arc::new(AtomicBool::new(false)),
    };
    // First repair immediately, then keep the existing 30-second recovery loop.
    let bg = app.clone();
    let reconcile = tokio::spawn(async move {
        loop {
            let guard = bg.engine.clone().lock_owned().await;
            if bg.stopping.load(Ordering::Acquire) { break; }
            let result = tokio::task::spawn_blocking(move || {
                let mut engine = guard;
                let desired = engine.active(&engine.routes);
                engine.firewall.ensure(&desired)
            }).await;
            if !matches!(result, Ok(Ok(()))) { eprintln!("Relay firewall reconciliation failed: {result:?}"); }
            tokio::time::sleep(Duration::from_secs(30)).await;
        }
    });
    let server = Router::new()
        .route("/api/health", get(health)).route("/api/routes", get(list_routes))
        .route("/api/security", get(get_security).put(put_security))
        .route("/api/routes/{serverId}", get(route).put(put_route).delete(delete_route))
        .layer(DefaultBodyLimit::max(2 * 1024 * 1024))
        .layer(middleware::from_fn_with_state(app.clone(), authorized))
        .with_state(app.clone());
    let result = axum::serve(listener, server).with_graceful_shutdown(signal(app.clone())).await;
    app.stopping.store(true, Ordering::Release);
    reconcile.abort();
    let guard = app.engine.clone().lock_owned().await;
    let flush = tokio::task::spawn_blocking(move || { let mut e = guard; e.firewall.rebuild(&[]) }).await;
    if !matches!(flush, Ok(Ok(()))) { eprintln!("Could not flush public relay rules during shutdown: {flush:?}"); }
    result.map_err(|e| e.to_string())
}

fn main() {
    // One asynchronous I/O thread; kernel netfilter handles game packets.
    let runtime = tokio::runtime::Builder::new_current_thread().enable_all().max_blocking_threads(4).build().expect("Build runtime");
    if let Err(e) = runtime.block_on(run()) { eprintln!("Relay: {e}"); std::process::exit(1); }
}
