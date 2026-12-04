//! Finding, guarding and launching CS2, and installing the playback plugin.
//!
//! The playback plugin is CS Demo Manager's CS2 server plugin (MIT, see
//! `resources/cs2/LICENSE-cs-demo-manager.txt`). Like CS Demo Manager, the
//! client copies it into `game\csgo\csdm\bin\server.dll`, adds `csgo/csdm` to
//! `gameinfo.gi` (keeping a `.backup`), starts `cs2.exe -insecure` and undoes
//! both when the game exits. The plugin reads `<demo>.dem.json` action files
//! and connects back to the client's WebSocket server (`CSDM_WS_PORT`).

use std::path::{Path, PathBuf};
use std::process::{Child, Command};

use anyhow::{bail, Context, Result};
use serde::Serialize;
use sysinfo::{ProcessRefreshKind, ProcessesToUpdate, RefreshKind, System};

use crate::config::Config;

const CS2_APP_ID: &str = "730";
const CS2_DIR_NAME: &str = "Counter-Strike Global Offensive";
const PLUGIN_DIR: &str = "csdm";
const GAMEINFO_PLUGIN_LINE: &str = "Game\tcsgo/csdm";

// ---- Processes --------------------------------------------------------------

fn process_names() -> Vec<String> {
    let system = System::new_with_specifics(
        RefreshKind::nothing().with_processes(ProcessRefreshKind::nothing()),
    );
    system
        .processes()
        .values()
        .map(|p| p.name().to_string_lossy().to_string())
        .collect()
}

/// Running FACEIT anti-cheat/client processes (`FACEIT.exe`,
/// `FACEITService.exe`, …). CS2 must not be started with `-insecure` next to
/// them: FACEIT's anti-cheat treats a modified/insecure game as a violation.
pub fn faceit_processes() -> Vec<String> {
    let mut found: Vec<String> = process_names()
        .into_iter()
        .filter(|name| name.to_ascii_lowercase().starts_with("faceit"))
        .collect();
    found.sort();
    found.dedup();
    found
}

pub fn ensure_no_faceit() -> Result<()> {
    let running = faceit_processes();
    if !running.is_empty() {
        bail!(
            "FACEIT is running ({}). Close the FACEIT client and anti-cheat completely before \
             watching demos: starting CS2 with -insecure while FACEIT's anti-cheat is running \
             can get your account flagged.",
            running.join(", ")
        );
    }
    Ok(())
}

pub fn steam_running() -> bool {
    process_names()
        .iter()
        .any(|name| name.eq_ignore_ascii_case("steam.exe"))
}

pub fn cs2_running() -> bool {
    process_names()
        .iter()
        .any(|name| name.eq_ignore_ascii_case("cs2.exe"))
}

/// Ends every `cs2.exe`. Only called after the user confirmed it in the UI.
pub fn kill_cs2() -> usize {
    let mut system = System::new();
    system.refresh_processes(ProcessesToUpdate::All, true);
    let mut killed = 0;
    for process in system.processes().values() {
        if process.name().to_string_lossy().eq_ignore_ascii_case("cs2.exe") && process.kill() {
            killed += 1;
        }
    }
    killed
}

// ---- Install location -------------------------------------------------------

#[cfg(windows)]
fn steam_dir() -> Option<PathBuf> {
    use winreg::enums::{HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE};
    use winreg::RegKey;
    let from_user = RegKey::predef(HKEY_CURRENT_USER)
        .open_subkey("Software\\Valve\\Steam")
        .and_then(|key| key.get_value::<String, _>("SteamPath"));
    let from_machine = || {
        RegKey::predef(HKEY_LOCAL_MACHINE)
            .open_subkey("SOFTWARE\\WOW6432Node\\Valve\\Steam")
            .and_then(|key| key.get_value::<String, _>("InstallPath"))
    };
    from_user
        .or_else(|_| from_machine())
        .ok()
        .map(|path| PathBuf::from(path.replace('/', "\\")))
        .filter(|path| path.is_dir())
}

#[cfg(not(windows))]
fn steam_dir() -> Option<PathBuf> {
    None
}

/// Library folders from `libraryfolders.vdf`, the one holding app 730 first.
fn steam_libraries(steam: &Path) -> Vec<PathBuf> {
    let vdf = std::fs::read_to_string(steam.join("steamapps").join("libraryfolders.vdf"))
        .unwrap_or_default();
    let mut libraries = Vec::new();
    let mut with_cs2 = Vec::new();
    let mut current: Option<PathBuf> = None;
    for line in vdf.lines() {
        let parts: Vec<&str> = line.split('"').collect();
        // `"path"   "D:\\SteamLibrary"` splits into ["\t\t", "path", "\t\t", "D:\\\\SteamLibrary", ""].
        if parts.len() >= 4 && parts[1] == "path" {
            let path = PathBuf::from(parts[3].replace("\\\\", "\\"));
            libraries.push(path.clone());
            current = Some(path);
        } else if parts.len() >= 2 && parts[1] == CS2_APP_ID {
            if let Some(path) = &current {
                with_cs2.push(path.clone());
            }
        }
    }
    libraries.insert(0, steam.to_path_buf());
    with_cs2.extend(libraries);
    with_cs2.dedup();
    with_cs2
}

/// The CS2 folder (containing `game\`), from the override or Steam.
pub fn cs2_dir(config: &Config) -> Option<PathBuf> {
    if !config.cs2_folder.is_empty() {
        let path = PathBuf::from(&config.cs2_folder);
        return cs2_exe(&path).is_file().then_some(path);
    }
    let steam = steam_dir()?;
    steam_libraries(&steam)
        .into_iter()
        .map(|library| library.join("steamapps").join("common").join(CS2_DIR_NAME))
        .find(|dir| cs2_exe(dir).is_file())
}

pub fn cs2_exe(cs2: &Path) -> PathBuf {
    cs2.join("game").join("bin").join("win64").join("cs2.exe")
}

/// CS2's own replay folder, where matchmaking demos are downloaded.
pub fn replays_dir(cs2: &Path) -> PathBuf {
    cs2.join("game").join("csgo").join("replays")
}

fn gameinfo_path(cs2: &Path) -> PathBuf {
    cs2.join("game").join("csgo").join("gameinfo.gi")
}

fn plugin_dir(cs2: &Path) -> PathBuf {
    cs2.join("game").join("csgo").join(PLUGIN_DIR)
}

// ---- Plugin -----------------------------------------------------------------

pub fn install_plugin(cs2: &Path, plugin_dll: &Path) -> Result<()> {
    if !plugin_dll.is_file() {
        bail!("the playback plugin is missing at {}", plugin_dll.display());
    }
    let bin = plugin_dir(cs2).join("bin");
    std::fs::create_dir_all(&bin).context("create plugin folder")?;
    std::fs::copy(plugin_dll, bin.join("server.dll")).context(
        "copy the playback plugin (is CS2 still running from an earlier launch?)",
    )?;

    let gameinfo = gameinfo_path(cs2);
    let content = std::fs::read_to_string(&gameinfo).context("read gameinfo.gi")?;
    if !content.contains(GAMEINFO_PLUGIN_LINE) {
        let backup = gameinfo.with_extension("gi.backup");
        std::fs::copy(&gameinfo, &backup).context("back up gameinfo.gi")?;
        if !content.contains("Game\tcsgo") {
            bail!("gameinfo.gi has an unexpected layout; not modifying it");
        }
        let patched = content.replacen(
            "Game\tcsgo",
            &format!("{GAMEINFO_PLUGIN_LINE}\n\t\t\tGame\tcsgo"),
            1,
        );
        std::fs::write(&gameinfo, patched).context("write gameinfo.gi")?;
    }
    Ok(())
}

/// Restores `gameinfo.gi` and removes the plugin, so normal (secure) CS2
/// sessions run unmodified.
pub fn uninstall_plugin(cs2: &Path) -> Result<()> {
    let gameinfo = gameinfo_path(cs2);
    let backup = gameinfo.with_extension("gi.backup");
    if backup.is_file() {
        std::fs::copy(&backup, &gameinfo).context("restore gameinfo.gi")?;
        std::fs::remove_file(&backup).ok();
    } else if let Ok(content) = std::fs::read_to_string(&gameinfo) {
        if content.contains(GAMEINFO_PLUGIN_LINE) {
            let cleaned = content.replacen(&format!("{GAMEINFO_PLUGIN_LINE}\n\t\t\t"), "", 1);
            std::fs::write(&gameinfo, cleaned).ok();
        }
    }
    let dir = plugin_dir(cs2);
    if dir.exists() {
        std::fs::remove_dir_all(&dir).context("remove plugin folder")?;
    }
    Ok(())
}

pub fn plugin_installed(cs2: &Path) -> bool {
    plugin_dir(cs2).join("bin").join("server.dll").is_file()
}

// ---- Launch -----------------------------------------------------------------

pub fn launch_args(config: &Config, demo: &Path) -> Vec<String> {
    let mut args: Vec<String> = vec!["-insecure".into(), "-novid".into()];
    match config.display_mode.as_str() {
        "fullscreen" => {
            args.extend(["-width".into(), config.width.to_string()]);
            args.extend(["-height".into(), config.height.to_string()]);
            args.push("-fullscreen".into());
        }
        "windowed" => {
            args.extend(["-width".into(), config.width.to_string()]);
            args.extend(["-height".into(), config.height.to_string()]);
            args.push("-sw".into());
        }
        // "game": keep the resolution and mode from CS2's own video settings.
        _ => {}
    }
    args.push("+playdemo".into());
    args.push(demo.to_string_lossy().replace('\\', "/"));
    args.extend(config.launch_options.split_whitespace().map(str::to_string));
    args
}

pub fn spawn(cs2: &Path, args: &[String], ws_port: u16) -> Result<Child> {
    if !steam_running() {
        bail!("Steam is not running. Start Steam and try again.");
    }
    ensure_no_faceit()?;
    let exe = cs2_exe(cs2);
    let mut command = Command::new(&exe);
    command
        .args(args)
        .current_dir(exe.parent().context("cs2.exe folder")?)
        .env("CSDM_WS_PORT", ws_port.to_string());
    command
        .spawn()
        .with_context(|| format!("start {}", exe.display()))
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Environment {
    pub steam_running: bool,
    pub cs2_folder: Option<String>,
    pub cs2_running: bool,
    pub faceit_processes: Vec<String>,
    pub plugin_installed: bool,
    pub plugin_connected: bool,
    pub plugin_bundled: bool,
    pub game_running_from_client: bool,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn launch_args_quote_free_and_insecure() {
        let config = Config::default();
        let args = launch_args(&config, Path::new("C:\\Demos\\my demo.dem"));
        assert_eq!(args[0], "-insecure");
        let at = args.iter().position(|a| a == "+playdemo").unwrap();
        assert_eq!(args[at + 1], "C:/Demos/my demo.dem");
    }

    #[test]
    fn libraryfolders_prefers_cs2_library() {
        let dir = std::env::temp_dir().join(format!("garam-vdf-{}", std::process::id()));
        std::fs::create_dir_all(dir.join("steamapps")).unwrap();
        std::fs::write(
            dir.join("steamapps").join("libraryfolders.vdf"),
            "\"libraryfolders\"\n{\n\t\"0\"\n\t{\n\t\t\"path\"\t\t\"C:\\\\Steam\"\n\t\t\"apps\"\n\t\t{\n\t\t\t\"228980\"\t\t\"1\"\n\t\t}\n\t}\n\t\"1\"\n\t{\n\t\t\"path\"\t\t\"D:\\\\Lib\"\n\t\t\"apps\"\n\t\t{\n\t\t\t\"730\"\t\t\"1\"\n\t\t}\n\t}\n}\n",
        )
        .unwrap();
        let libraries = steam_libraries(&dir);
        assert_eq!(libraries[0], PathBuf::from("D:\\Lib"));
        std::fs::remove_dir_all(dir).ok();
    }

    #[test]
    fn plugin_install_patches_and_restores_gameinfo() {
        let cs2 = std::env::temp_dir().join(format!("garam-cs2-{}", std::process::id()));
        let csgo = cs2.join("game").join("csgo");
        std::fs::create_dir_all(&csgo).unwrap();
        let original = "\"GameInfo\"\n{\n\tFileSystem\n\t{\n\t\tSearchPaths\n\t\t{\n\t\t\tGame\tcsgo\n\t\t}\n\t}\n}\n";
        std::fs::write(csgo.join("gameinfo.gi"), original).unwrap();
        let dll = cs2.join("plugin.dll");
        std::fs::write(&dll, b"dll").unwrap();
        install_plugin(&cs2, &dll).unwrap();
        let patched = std::fs::read_to_string(csgo.join("gameinfo.gi")).unwrap();
        assert!(patched.contains("Game\tcsgo/csdm\n\t\t\tGame\tcsgo"));
        assert!(plugin_installed(&cs2));
        uninstall_plugin(&cs2).unwrap();
        assert_eq!(std::fs::read_to_string(csgo.join("gameinfo.gi")).unwrap(), original);
        assert!(!plugin_installed(&cs2));
        std::fs::remove_dir_all(cs2).ok();
    }
}
