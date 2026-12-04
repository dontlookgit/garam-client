//! Client settings, stored as JSON in `%APPDATA%\Garam\config.json`.

use std::path::PathBuf;

use anyhow::{Context, Result};
use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct Config {
    /// Base URL of the Garam site, e.g. `https://garam.example.com`.
    pub server_url: String,
    /// Bearer token from `POST /api/client/v1/token`. Never sent to the UI.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub token: Option<String>,
    pub username: Option<String>,
    /// CS2 install folder override (the one containing `game\`). Auto-detected
    /// from Steam when empty.
    pub cs2_folder: String,
    pub width: u32,
    pub height: u32,
    /// `game` (CS2's own video settings), `windowed` or `fullscreen`.
    pub display_mode: String,
    /// Extra CS2 launch options appended after the client's own.
    pub launch_options: String,
    /// Seconds shown before each highlight action.
    pub before_seconds: u32,
    /// Seconds shown after each highlight action.
    pub after_seconds: u32,
    /// `all`, `player` (only the watched player) or `off`.
    pub voices: String,
    /// Show the in-game keystroke (WASD) overlay.
    pub buttons_overlay: bool,
    /// Extra folders scanned for local `.dem` files.
    pub local_folders: Vec<String>,
}

impl Default for Config {
    fn default() -> Self {
        Self {
            server_url: "http://127.0.0.1:3000".into(),
            token: None,
            username: None,
            cs2_folder: String::new(),
            width: 1920,
            height: 1080,
            display_mode: "game".into(),
            launch_options: String::new(),
            before_seconds: 4,
            after_seconds: 2,
            voices: "all".into(),
            buttons_overlay: true,
            local_folders: Vec::new(),
        }
    }
}

/// The settings the UI may see and change (no token).
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PublicConfig {
    pub server_url: String,
    pub username: Option<String>,
    pub signed_in: bool,
    pub cs2_folder: String,
    pub width: u32,
    pub height: u32,
    pub display_mode: String,
    pub launch_options: String,
    pub before_seconds: u32,
    pub after_seconds: u32,
    pub voices: String,
    pub buttons_overlay: bool,
    pub local_folders: Vec<String>,
}

impl Config {
    pub fn public(&self) -> PublicConfig {
        PublicConfig {
            server_url: self.server_url.clone(),
            username: self.username.clone(),
            signed_in: self.token.is_some(),
            cs2_folder: self.cs2_folder.clone(),
            width: self.width,
            height: self.height,
            display_mode: self.display_mode.clone(),
            launch_options: self.launch_options.clone(),
            before_seconds: self.before_seconds,
            after_seconds: self.after_seconds,
            voices: self.voices.clone(),
            buttons_overlay: self.buttons_overlay,
            local_folders: self.local_folders.clone(),
        }
    }

    /// Applies UI settings. Changing the server signs out, since the token
    /// belongs to the old server.
    pub fn apply(&mut self, update: PublicConfig) {
        let server_url = update.server_url.trim().trim_end_matches('/').to_string();
        if server_url != self.server_url {
            self.token = None;
            self.username = None;
        }
        self.server_url = server_url;
        self.cs2_folder = update.cs2_folder.trim().to_string();
        self.width = update.width.clamp(640, 7680);
        self.height = update.height.clamp(480, 4320);
        self.display_mode = match update.display_mode.as_str() {
            "windowed" | "fullscreen" | "game" => update.display_mode,
            _ => "game".into(),
        };
        self.launch_options = update.launch_options.trim().to_string();
        self.before_seconds = update.before_seconds.clamp(1, 30);
        self.after_seconds = update.after_seconds.clamp(1, 30);
        self.voices = match update.voices.as_str() {
            "all" | "player" | "off" => update.voices,
            _ => "all".into(),
        };
        self.buttons_overlay = update.buttons_overlay;
        self.local_folders = update
            .local_folders
            .into_iter()
            .map(|f| f.trim().to_string())
            .filter(|f| !f.is_empty())
            .collect();
    }
}

pub fn app_dir() -> PathBuf {
    dirs::config_dir()
        .unwrap_or_else(std::env::temp_dir)
        .join("Garam")
}

/// Downloaded server demos.
pub fn demo_cache_dir() -> PathBuf {
    dirs::cache_dir()
        .unwrap_or_else(std::env::temp_dir)
        // Not %LOCALAPPDATA%\Garam: that is the installer's program folder.
        .join("Garam Demos")
}

fn config_path() -> PathBuf {
    app_dir().join("config.json")
}

pub fn load() -> Config {
    std::fs::read(config_path())
        .ok()
        .and_then(|bytes| serde_json::from_slice(&bytes).ok())
        .unwrap_or_default()
}

pub fn save(config: &Config) -> Result<()> {
    let path = config_path();
    std::fs::create_dir_all(path.parent().context("config dir")?)?;
    let tmp = path.with_extension("json.tmp");
    std::fs::write(&tmp, serde_json::to_vec_pretty(config)?)?;
    std::fs::rename(&tmp, &path)?;
    Ok(())
}
