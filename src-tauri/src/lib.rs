//! Garam desktop client: Tauri commands used by the UI in `../ui`.

mod api;
mod config;
mod cs2;
mod playback;
mod updater;
mod ws;

use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use tauri::{AppHandle, Emitter, Manager, State};
use tauri_plugin_dialog::DialogExt;

use api::ServerApi;
use config::{Config, PublicConfig};
use playback::{Options, VoiceMode, WatchMode};
use ws::PluginLink;

type CmdResult<T> = Result<T, String>;

fn err(error: impl std::fmt::Display) -> String {
    format!("{error:#}")
}

fn anyhow_err(error: anyhow::Error) -> String {
    format!("{error:#}")
}

struct GameSession {
    cs2_dir: PathBuf,
}

struct AppState {
    config: Mutex<Config>,
    link: Arc<PluginLink>,
    game: Arc<Mutex<Option<GameSession>>>,
    update: Mutex<Option<updater::AvailableUpdate>>,
}

impl AppState {
    fn config(&self) -> Config {
        self.config.lock().expect("config lock").clone()
    }

    fn api(&self) -> CmdResult<ServerApi> {
        let config = self.config();
        if config.token.is_none() {
            return Err("sign in to your Garam server first".into());
        }
        ServerApi::new(
            &config.server_url,
            config.token.clone(),
            Some(config.server_connect.as_str()),
        )
        .map_err(anyhow_err)
    }
}

fn valid_id(id: &str) -> CmdResult<&str> {
    if !id.is_empty() && id.len() <= 64 && id.chars().all(|c| c.is_ascii_alphanumeric() || c == '-') {
        Ok(id)
    } else {
        Err("invalid match id".into())
    }
}

// ---- Settings and account ---------------------------------------------------

#[tauri::command]
fn get_config(state: State<'_, AppState>) -> PublicConfig {
    state.config().public()
}

#[tauri::command]
fn save_config(state: State<'_, AppState>, update: PublicConfig) -> CmdResult<PublicConfig> {
    let connect = update.server_connect.trim();
    if !connect.is_empty() && connect.parse::<std::net::SocketAddr>().is_err() {
        return Err("the direct address must be an IP and port, e.g. 100.89.76.55:4000".into());
    }
    let mut config = state.config.lock().map_err(err)?;
    config.apply(update);
    config::save(&config).map_err(anyhow_err)?;
    Ok(config.public())
}

#[tauri::command]
async fn sign_in(
    state: State<'_, AppState>,
    server_url: String,
    username: String,
    password: String,
) -> CmdResult<PublicConfig> {
    let server_url = config::normalize_server_url(&server_url);
    // Signing in goes through the public address; the optional direct route
    // only takes effect once the URL is saved and matches the current server.
    let api = ServerApi::new(&server_url, None, None).map_err(anyhow_err)?;
    let info = api.info().await.map_err(|e| {
        format!("could not reach a Garam server at {server_url}: {e:#}")
    })?;
    if info.get("server").and_then(Value::as_str) != Some("garam") {
        return Err("that URL is not a Garam server with the client API".into());
    }
    let label = std::env::var("COMPUTERNAME").unwrap_or_else(|_| "Garam client".into());
    let response = api
        .sign_in(username.trim(), &password, &format!("Garam client ({label})"))
        .await
        .map_err(anyhow_err)?;
    let token = response
        .get("token")
        .and_then(Value::as_str)
        .ok_or("the server did not return a token")?
        .to_string();
    let mut config = state.config.lock().map_err(err)?;
    if config.server_url != server_url {
        config.server_connect.clear();
    }
    config.server_url = server_url;
    config.token = Some(token);
    config.username = response
        .get("username")
        .and_then(Value::as_str)
        .map(str::to_string);
    config::save(&config).map_err(anyhow_err)?;
    Ok(config.public())
}

#[tauri::command]
async fn sign_out(state: State<'_, AppState>) -> CmdResult<PublicConfig> {
    if let Ok(api) = state.api() {
        // Best effort: a dead server should not keep the client signed in.
        let _ = api.sign_out().await;
    }
    let mut config = state.config.lock().map_err(err)?;
    config.token = None;
    config.username = None;
    config::save(&config).map_err(anyhow_err)?;
    Ok(config.public())
}

// ---- Server data ------------------------------------------------------------

#[tauri::command]
async fn me(state: State<'_, AppState>) -> CmdResult<Value> {
    state.api()?.get_json("/api/client/v1/me").await.map_err(anyhow_err)
}

#[tauri::command]
async fn list_matches(state: State<'_, AppState>) -> CmdResult<Value> {
    let mut matches = state
        .api()?
        .get_json("/api/client/v1/matches")
        .await
        .map_err(anyhow_err)?;
    if let Some(list) = matches.as_array_mut() {
        list.iter_mut().for_each(mark_cached);
    }
    Ok(matches)
}

#[tauri::command]
async fn get_match(state: State<'_, AppState>, id: String) -> CmdResult<Value> {
    let id = valid_id(&id)?;
    let mut meta = state
        .api()?
        .get_json(&format!("/api/client/v1/matches/{id}"))
        .await
        .map_err(anyhow_err)?;
    mark_cached(&mut meta);
    Ok(meta)
}

/// Sets `cached` on a match: whether its demo is already in the demo cache,
/// so watching it needs no download.
fn mark_cached(meta: &mut Value) {
    let cached = meta
        .get("id")
        .and_then(Value::as_str)
        .and_then(|id| valid_id(id).ok())
        .is_some_and(|id| config::demo_cache_dir().join(format!("{id}.dem")).is_file());
    if let Some(object) = meta.as_object_mut() {
        object.insert("cached".into(), Value::Bool(cached));
    }
}

#[tauri::command]
async fn get_highlights(state: State<'_, AppState>, id: String) -> CmdResult<Value> {
    let id = valid_id(&id)?;
    state
        .api()?
        .get_json(&format!("/api/client/v1/matches/{id}/highlights"))
        .await
        .map_err(anyhow_err)
}

#[tauri::command]
async fn get_inputs(
    state: State<'_, AppState>,
    id: String,
    player: u8,
    round: Option<u16>,
) -> CmdResult<Value> {
    let id = valid_id(&id)?;
    let round = round.map(|r| format!("&round={r}")).unwrap_or_default();
    state
        .api()?
        .get_json(&format!("/api/client/v1/matches/{id}/inputs?player={player}{round}"))
        .await
        .map_err(anyhow_err)
}

/// Raw voice file; the UI decodes the Opus frames with WebCodecs.
#[tauri::command]
async fn get_voice(state: State<'_, AppState>, id: String) -> CmdResult<tauri::ipc::Response> {
    let id = valid_id(&id)?;
    let bytes = state
        .api()?
        .get_bytes(&format!("/api/client/v1/matches/{id}/voice"))
        .await
        .map_err(anyhow_err)?;
    Ok(tauri::ipc::Response::new(bytes))
}

#[tauri::command]
async fn get_voice_segments(state: State<'_, AppState>, id: String) -> CmdResult<Value> {
    let id = valid_id(&id)?;
    state
        .api()?
        .get_json(&format!("/api/client/v1/matches/{id}/voice/segments"))
        .await
        .map_err(anyhow_err)
}

// ---- Local demos and upload -------------------------------------------------

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct LocalDemo {
    path: String,
    name: String,
    folder: String,
    size: u64,
    modified_ms: u64,
}

fn scan_folder(folder: &Path, out: &mut Vec<LocalDemo>) {
    let Ok(entries) = std::fs::read_dir(folder) else {
        return;
    };
    for entry in entries.flatten() {
        let path = entry.path();
        if !path
            .extension()
            .is_some_and(|ext| ext.eq_ignore_ascii_case("dem"))
        {
            continue;
        }
        let Ok(meta) = entry.metadata() else {
            continue;
        };
        if !meta.is_file() {
            continue;
        }
        let modified_ms = meta
            .modified()
            .ok()
            .and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok())
            .map(|d| d.as_millis() as u64)
            .unwrap_or(0);
        out.push(LocalDemo {
            name: entry.file_name().to_string_lossy().into_owned(),
            path: path.to_string_lossy().into_owned(),
            folder: folder.to_string_lossy().into_owned(),
            size: meta.len(),
            modified_ms,
        });
    }
}

#[tauri::command]
async fn list_local_demos(state: State<'_, AppState>) -> CmdResult<Vec<LocalDemo>> {
    let config = state.config();
    tauri::async_runtime::spawn_blocking(move || {
        let mut folders: Vec<PathBuf> = Vec::new();
        if let Some(cs2) = cs2::cs2_dir(&config) {
            folders.push(cs2::replays_dir(&cs2));
        }
        folders.extend(config.local_folders.iter().map(PathBuf::from));
        folders.dedup();
        let mut demos = Vec::new();
        for folder in &folders {
            scan_folder(folder, &mut demos);
            // CS2 keeps demos in subfolders such as replays\personal and
            // replays\pro, so look one level down too.
            if let Ok(entries) = std::fs::read_dir(folder) {
                for entry in entries.flatten() {
                    if entry.file_type().is_ok_and(|t| t.is_dir()) {
                        scan_folder(&entry.path(), &mut demos);
                    }
                }
            }
        }
        demos.sort_by(|a, b| b.modified_ms.cmp(&a.modified_ms));
        demos
    })
    .await
    .map_err(err)
}

#[tauri::command]
async fn pick_folder(app: AppHandle) -> CmdResult<Option<String>> {
    tauri::async_runtime::spawn_blocking(move || {
        app.dialog()
            .file()
            .set_title("Add a demo folder")
            .blocking_pick_folder()
            .and_then(|p| p.into_path().ok())
            .map(|p| p.to_string_lossy().into_owned())
    })
    .await
    .map_err(err)
}

#[tauri::command]
async fn pick_demos(app: AppHandle) -> CmdResult<Vec<String>> {
    tauri::async_runtime::spawn_blocking(move || {
        app.dialog()
            .file()
            .set_title("Choose demos to upload")
            .add_filter("CS2 demo", &["dem"])
            .blocking_pick_files()
            .unwrap_or_default()
            .into_iter()
            .filter_map(|p| p.into_path().ok())
            .map(|p| p.to_string_lossy().into_owned())
            .collect()
    })
    .await
    .map_err(err)
}

#[derive(Clone, Serialize)]
#[serde(rename_all = "camelCase")]
struct TransferProgress {
    key: String,
    done: u64,
    total: u64,
}

fn progress_emitter(app: &AppHandle, event: &'static str, key: String) -> api::Progress {
    let app = app.clone();
    let last = Arc::new(Mutex::new(std::time::Instant::now()));
    Arc::new(move |done, total| {
        // At most ~10 updates a second, plus the final one.
        let mut last = last.lock().expect("progress lock");
        if (total == 0 || done < total) && last.elapsed().as_millis() < 100 {
            return;
        }
        *last = std::time::Instant::now();
        let _ = app.emit(
            event,
            TransferProgress {
                key: key.clone(),
                done,
                total,
            },
        );
    })
}

#[tauri::command]
async fn upload_demo(
    app: AppHandle,
    state: State<'_, AppState>,
    path: String,
    share: Option<bool>,
) -> CmdResult<Value> {
    let file = PathBuf::from(&path);
    if !file
        .extension()
        .is_some_and(|ext| ext.eq_ignore_ascii_case("dem"))
    {
        return Err("only .dem files can be uploaded".into());
    }
    let api = state.api()?;
    let share = match share {
        Some(share) => share,
        None => state.config.lock().map_err(err)?.share_uploads,
    };
    let progress = progress_emitter(&app, "upload-progress", path.clone());
    let meta = api.upload(&file, share, progress).await.map_err(anyhow_err)?;
    // The server keeps the uploaded bytes as they are, so the local file is
    // the match's demo: put it in the cache so watching it needs no download.
    // A duplicate has the same bytes as the existing match (same SHA-256).
    let id = meta
        .get("id")
        .or_else(|| meta.get("duplicateOf"))
        .and_then(Value::as_str);
    if let Some(id) = id {
        if let Ok(id) = valid_id(id) {
            if let Err(error) = cache_uploaded_demo(&file, id).await {
                eprintln!("uploaded demo not cached: {error:#}");
            }
        }
    }
    Ok(meta)
}

/// Copies an uploaded demo into the cache as `<id>.dem`, via a `.part` file
/// so an interrupted copy never looks like a complete demo.
async fn cache_uploaded_demo(file: &Path, id: &str) -> anyhow::Result<()> {
    let dir = config::demo_cache_dir();
    let target = dir.join(format!("{id}.dem"));
    if target.is_file() {
        return Ok(());
    }
    tokio::fs::create_dir_all(&dir).await?;
    let part = target.with_extension("dem.part");
    if let Err(error) = tokio::fs::copy(file, &part).await {
        let _ = tokio::fs::remove_file(&part).await;
        return Err(error.into());
    }
    tokio::fs::rename(&part, &target).await?;
    Ok(())
}

#[tauri::command]
async fn set_match_shared(state: State<'_, AppState>, id: String, shared: bool) -> CmdResult<Value> {
    let id = valid_id(&id)?;
    state.api()?.set_match_shared(id, shared).await.map_err(anyhow_err)
}

// ---- CS2 --------------------------------------------------------------------

fn plugin_dll(app: &AppHandle) -> PathBuf {
    let bundled = app
        .path()
        .resource_dir()
        .map(|dir| dir.join("cs2").join("server.dll"))
        .ok()
        .filter(|path| path.is_file());
    bundled.unwrap_or_else(|| {
        PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("resources")
            .join("cs2")
            .join("server.dll")
    })
}

#[tauri::command]
async fn environment(app: AppHandle, state: State<'_, AppState>) -> CmdResult<cs2::Environment> {
    let config = state.config();
    let link_connected = state.link.connected();
    let ours = state.game.lock().map_err(err)?.is_some();
    let dll = plugin_dll(&app);
    tauri::async_runtime::spawn_blocking(move || {
        let cs2_dir = cs2::cs2_dir(&config);
        cs2::Environment {
            steam_running: cs2::steam_running(),
            cs2_running: cs2::cs2_running(),
            faceit_processes: cs2::faceit_processes(),
            plugin_installed: cs2_dir.as_deref().is_some_and(cs2::plugin_installed),
            cs2_folder: cs2_dir.map(|d| d.to_string_lossy().into_owned()),
            plugin_connected: link_connected,
            plugin_bundled: dll.is_file(),
            game_running_from_client: ours,
        }
    })
    .await
    .map_err(err)
}

/// Closes CS2. The UI asks the user before calling this.
#[tauri::command]
fn close_cs2() -> usize {
    cs2::kill_cs2()
}

/// Removes the plugin and restores gameinfo.gi, e.g. after a crash left them.
#[tauri::command]
fn remove_plugin(state: State<'_, AppState>) -> CmdResult<()> {
    if cs2::cs2_running() {
        return Err("close CS2 first".into());
    }
    let config = state.config();
    let cs2 = cs2::cs2_dir(&config).ok_or("CS2 not found")?;
    cs2::uninstall_plugin(&cs2).map_err(anyhow_err)
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase", tag = "kind")]
enum WatchSource {
    Server { id: String },
    Local { path: String },
}

#[tauri::command]
async fn watch(
    app: AppHandle,
    state: State<'_, AppState>,
    source: WatchSource,
    mode: WatchMode,
) -> CmdResult<String> {
    // Checked before any download so the user learns about it right away;
    // checked again right before the game starts.
    cs2::ensure_no_faceit().map_err(anyhow_err)?;
    let config = state.config();
    let cs2_dir = cs2::cs2_dir(&config).ok_or(
        "CS2 was not found. Set its folder in Settings (the folder that contains \"game\").",
    )?;

    let (demo, highlights) = match &source {
        WatchSource::Local { path } => {
            let path = PathBuf::from(path);
            if !path.is_file() {
                return Err("the demo file no longer exists".into());
            }
            (path, None)
        }
        WatchSource::Server { id } => {
            let id = valid_id(id)?.to_string();
            let api = state.api()?;
            let needs_highlights = !matches!(mode, WatchMode::Demo);
            let highlights = if needs_highlights {
                Some(
                    api.get_json(&format!("/api/client/v1/matches/{id}/highlights"))
                        .await
                        .map_err(anyhow_err)?,
                )
            } else {
                None
            };
            let demo = config::demo_cache_dir().join(format!("{id}.dem"));
            if !demo.is_file() {
                let progress = progress_emitter(&app, "download-progress", id.clone());
                api.download_demo(&id, &demo, progress)
                    .await
                    .map_err(anyhow_err)?;
            }
            (demo, highlights)
        }
    };

    let tick_rate = highlights
        .as_ref()
        .and_then(|h| h.get("tickRate"))
        .and_then(Value::as_i64)
        .unwrap_or(64);
    let options = Options {
        tick_rate,
        before_seconds: config.before_seconds as i64,
        after_seconds: config.after_seconds as i64,
        voices: VoiceMode::parse(&config.voices),
        buttons_overlay: config.buttons_overlay,
        speed_overlay: config.speed_overlay,
        overlay_window: config.overlay_window,
    };
    let actions = playback::build(&mode, highlights.as_ref(), options).map_err(anyhow_err)?;
    let actions_path = actions.write(&demo).map_err(anyhow_err)?;
    if config.overlay_window {
        if let Err(error) = show_overlay_window(&app, false) {
            eprintln!("overlay window: {error:#}");
        }
    }
    let demo_arg = demo.to_string_lossy().replace('\\', "/");

    let ours = state.game.lock().map_err(err)?.is_some();
    if ours && state.link.connected() {
        cs2::ensure_no_faceit().map_err(anyhow_err)?;
        let result = state.link.play_demo(&demo_arg).await;
        // The plugin has read the action file once it answered.
        let _ = std::fs::remove_file(&actions_path);
        result.map_err(anyhow_err)?;
        return Ok("playing in the running CS2".into());
    }
    if cs2::cs2_running() {
        let _ = std::fs::remove_file(&actions_path);
        return Err("CS2_RUNNING".into());
    }

    let dll = plugin_dll(&app);
    let args = cs2::launch_args(&config, &demo);
    let link_port = state.link.port;
    let game = state.game.clone();
    let app_for_exit = app.clone();
    let cs2_for_session = cs2_dir.clone();
    tauri::async_runtime::spawn_blocking(move || -> CmdResult<()> {
        cs2::install_plugin(&cs2_dir, &dll).map_err(anyhow_err)?;
        let mut child = match cs2::spawn(&cs2_dir, &args, link_port) {
            Ok(child) => child,
            Err(error) => {
                let _ = cs2::uninstall_plugin(&cs2_dir);
                let _ = std::fs::remove_file(&actions_path);
                return Err(anyhow_err(error));
            }
        };
        *game.lock().map_err(err)? = Some(GameSession {
            cs2_dir: cs2_for_session,
        });
        std::thread::spawn(move || {
            let _ = child.wait();
            // Give CS2 a moment to release the plugin DLL before removing it.
            std::thread::sleep(std::time::Duration::from_millis(1500));
            let session = game.lock().ok().and_then(|mut g| g.take());
            if let Some(session) = session {
                if let Err(error) = cs2::uninstall_plugin(&session.cs2_dir) {
                    eprintln!("plugin cleanup failed: {error:#}");
                }
            }
            let _ = std::fs::remove_file(&actions_path);
            let _ = app_for_exit.emit("game-exited", ());
        });
        Ok(())
    })
    .await
    .map_err(err)??;
    Ok("CS2 is starting".into())
}

// ---- Overlay window -----------------------------------------------------------

/// Opens the window the overlays are drawn in when they are not drawn over
/// the game, or brings it forward when `focus` is set.
fn show_overlay_window(app: &AppHandle, focus: bool) -> tauri::Result<()> {
    if let Some(window) = app.get_webview_window("overlay") {
        if focus {
            let _ = window.unminimize();
            window.set_focus()?;
        }
        return Ok(());
    }
    tauri::WebviewWindowBuilder::new(app, "overlay", tauri::WebviewUrl::App("overlay.html".into()))
        .title("Garam overlays")
        .inner_size(640.0, 460.0)
        .min_inner_size(380.0, 280.0)
        .focused(focus)
        .build()?;
    Ok(())
}

#[tauri::command]
async fn open_overlay_window(app: AppHandle) -> CmdResult<()> {
    show_overlay_window(&app, true).map_err(err)
}

/// The overlay state the plugin sent last, for a window that just opened.
#[tauri::command]
fn overlay_state(state: State<'_, AppState>) -> Option<Value> {
    state.link.overlay_states().borrow().clone()
}

#[tauri::command]
fn open_cache_folder() -> CmdResult<String> {
    let dir = config::demo_cache_dir();
    std::fs::create_dir_all(&dir).map_err(err)?;
    Ok(dir.to_string_lossy().into_owned())
}

#[tauri::command]
fn app_info(app: AppHandle) -> Value {
    json!({ "version": app.package_info().version.to_string() })
}

// ---- Updates ----------------------------------------------------------------

/// Asks GitHub for the latest release and remembers it for `install_update`.
#[tauri::command]
async fn check_for_update(
    app: AppHandle,
    state: State<'_, AppState>,
    manual: bool,
) -> CmdResult<Option<updater::UpdateInfo>> {
    // A debug build (cargo run) should not offer to replace the installed app
    // every time it starts; the Settings button still checks on demand.
    if cfg!(debug_assertions) && !manual {
        return Ok(None);
    }
    let current = app.package_info().version.clone();
    let found = updater::check(&current).await.map_err(anyhow_err)?;
    let info = found.as_ref().map(|update| update.info.clone());
    *state.update.lock().map_err(err)? = found;
    Ok(info)
}

/// Downloads the checked update, remembers its changelog and starts the
/// installer. The installer closes this process and starts the new version.
#[tauri::command]
async fn install_update(app: AppHandle, state: State<'_, AppState>) -> CmdResult<()> {
    let update = state
        .update
        .lock()
        .map_err(err)?
        .clone()
        .ok_or("no update has been checked yet")?;
    let installer = updater::download(&app, &update).await.map_err(anyhow_err)?;
    {
        let mut config = state.config.lock().map_err(err)?;
        config.pending_update = Some(update.pending());
        config::save(&config).map_err(anyhow_err)?;
    }
    updater::launch_installer(&installer).map_err(anyhow_err)?;
    // Let the UI show "Installing…" before the installer closes the window.
    let app = app.clone();
    tauri::async_runtime::spawn(async move {
        tokio::time::sleep(std::time::Duration::from_millis(900)).await;
        app.exit(0);
    });
    Ok(())
}

/// The changelog of the update that produced this build, if any.
#[tauri::command]
fn take_pending_changelog(
    app: AppHandle,
    state: State<'_, AppState>,
) -> CmdResult<Option<updater::PendingUpdate>> {
    let mut config = state.config.lock().map_err(err)?;
    let Some(pending) = config.pending_update.take() else {
        return Ok(None);
    };
    config::save(&config).map_err(anyhow_err)?;
    // Only show it when the install actually ran: an update that failed to
    // replace the old build should not show a changelog for a version the
    // user is not running.
    if pending.version == app.package_info().version.to_string() {
        Ok(Some(pending))
    } else {
        Ok(None)
    }
}

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    tauri::Builder::default()
        .plugin(tauri_plugin_dialog::init())
        .setup(|app| {
            let link = tauri::async_runtime::block_on(PluginLink::start())?;
            let config = config::load();
            // A previous run may have crashed while CS2 was open.
            if !cs2::cs2_running() {
                if let Some(cs2_dir) = cs2::cs2_dir(&config) {
                    if cs2::plugin_installed(&cs2_dir) {
                        let _ = cs2::uninstall_plugin(&cs2_dir);
                    }
                }
            }
            // Forwards the plugin's overlay state to the overlay window, if open.
            let mut overlay_states = link.overlay_states();
            let handle = app.handle().clone();
            tauri::async_runtime::spawn(async move {
                while overlay_states.changed().await.is_ok() {
                    let state = overlay_states.borrow_and_update().clone();
                    if handle.get_webview_window("overlay").is_some() {
                        let _ = handle.emit_to("overlay", "overlay-state", state);
                    }
                }
            });
            app.manage(AppState {
                config: Mutex::new(config),
                link,
                game: Arc::new(Mutex::new(None)),
                update: Mutex::new(None),
            });
            Ok(())
        })
        .invoke_handler(tauri::generate_handler![
            get_config,
            save_config,
            sign_in,
            sign_out,
            me,
            list_matches,
            get_match,
            get_highlights,
            get_inputs,
            get_voice,
            get_voice_segments,
            list_local_demos,
            pick_folder,
            pick_demos,
            upload_demo,
            set_match_shared,
            environment,
            close_cs2,
            remove_plugin,
            watch,
            open_cache_folder,
            open_overlay_window,
            overlay_state,
            app_info,
            check_for_update,
            install_update,
            take_pending_changelog,
        ])
        .run(tauri::generate_context!())
        .expect("error while running the Garam client");
}
