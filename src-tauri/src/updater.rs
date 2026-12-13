//! Auto-update from GitHub releases.
//!
//! At startup the UI asks [`check`] whether the repository has a newer
//! release. It downloads the release's NSIS installer, verifies the SHA-256
//! GitHub publishes for the asset, records the changelog in the config so the
//! new build can show it, and starts the installer in passive mode. The
//! installer closes this process and starts the new version (`/P /R`).

use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

use anyhow::{anyhow, bail, Context as _, Result};
use futures_util::StreamExt;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use sha2::{Digest, Sha256};
use tauri::{AppHandle, Emitter};
use tokio::io::AsyncWriteExt;

const REPO: &str = "dontlookgit/garam-client";
const API: &str = "https://api.github.com";
const DOWNLOAD_PREFIX: &str = "https://github.com/dontlookgit/garam-client/releases/download/";
const INSTALLER_ARGS: [&str; 2] = ["/P", "/R"];

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdateCommit {
    pub sha: String,
    pub message: String,
    pub author: String,
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdateInfo {
    pub version: String,
    pub current_version: String,
    pub tag: String,
    pub name: String,
    pub published_at: Option<String>,
    pub size: u64,
    pub asset_name: String,
    pub commits: Vec<UpdateCommit>,
    pub notes: String,
}

/// Saved before the installer starts, shown by the updated build once.
#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PendingUpdate {
    pub version: String,
    pub name: String,
    pub notes: String,
    pub commits: Vec<UpdateCommit>,
}

#[derive(Clone)]
pub struct AvailableUpdate {
    pub info: UpdateInfo,
    download_url: String,
    sha256: String,
    expected_size: u64,
}

impl AvailableUpdate {
    pub fn pending(&self) -> PendingUpdate {
        PendingUpdate {
            version: self.info.version.clone(),
            name: self.info.name.clone(),
            notes: self.info.notes.clone(),
            commits: self.info.commits.clone(),
        }
    }
}

/// Looks for a stable release newer than `current`.
pub async fn check(current: &semver::Version) -> Result<Option<AvailableUpdate>> {
    let client = client()?;
    let release = get_json(&client, &format!("{API}/repos/{REPO}/releases/latest")).await?;
    let tag = release
        .get("tag_name")
        .and_then(Value::as_str)
        .context("the latest GitHub release has no tag")?;
    let version = parse_tag(tag)?;
    if version <= *current {
        return Ok(None);
    }

    let assets = release
        .get("assets")
        .and_then(Value::as_array)
        .cloned()
        .unwrap_or_default();
    let asset = pick_installer(&assets)
        .ok_or_else(|| anyhow!("the {tag} release has no Windows installer"))?;
    let asset_name = asset_name(asset).to_string();
    let download_url = asset
        .get("browser_download_url")
        .and_then(Value::as_str)
        .unwrap_or_default();
    if !download_url.starts_with(DOWNLOAD_PREFIX) {
        bail!("the {tag} release's installer is not hosted on GitHub");
    }
    let expected_size = asset.get("size").and_then(Value::as_u64).unwrap_or(0);

    // GitHub stores a sha256 digest for uploaded assets; older releases may
    // only have the SHA256SUMS file.
    let mut sha256 = asset
        .get("digest")
        .and_then(Value::as_str)
        .and_then(parse_sha256);
    if sha256.is_none() {
        sha256 = checksum_from_sums(&client, &assets, &asset_name).await;
    }
    let sha256 = sha256.ok_or_else(|| {
        anyhow!("the {tag} release does not publish a SHA-256 checksum for {asset_name}")
    })?;

    let name = release
        .get("name")
        .and_then(Value::as_str)
        .unwrap_or(tag)
        .to_string();
    let notes = release
        .get("body")
        .and_then(Value::as_str)
        .unwrap_or_default()
        .chars()
        .take(20_000)
        .collect();
    let published_at = release
        .get("published_at")
        .and_then(Value::as_str)
        .map(str::to_string);
    // A release is still offered if the compare endpoint fails.
    let commits = fetch_commits(&client, current, tag)
        .await
        .unwrap_or_else(|error| {
            eprintln!("update changelog: {error:#}");
            Vec::new()
        });

    Ok(Some(AvailableUpdate {
        info: UpdateInfo {
            version: version.to_string(),
            current_version: current.to_string(),
            tag: tag.to_string(),
            name,
            published_at,
            size: expected_size,
            asset_name,
            commits,
            notes,
        },
        download_url: download_url.to_string(),
        sha256,
        expected_size,
    }))
}

/// Downloads the installer to the temp folder and verifies its checksum.
pub async fn download(app: &AppHandle, update: &AvailableUpdate) -> Result<PathBuf> {
    let client = client()?;
    let response = client
        .get(&update.download_url)
        .header("Accept", "application/octet-stream")
        .timeout(Duration::from_secs(30 * 60))
        .send()
        .await
        .with_context(|| format!("download {}", update.info.asset_name))?;
    let status = response.status();
    if !status.is_success() {
        bail!("GitHub returned {status} for the installer download");
    }
    let total = response.content_length().unwrap_or(update.expected_size);

    let dir = std::env::temp_dir().join("garam-client-update");
    tokio::fs::create_dir_all(&dir)
        .await
        .context("create the update folder")?;
    let file_name = safe_file_name(&update.info.asset_name);
    let target = dir.join(&file_name);
    let part = dir.join(format!("{file_name}.part"));
    let _ = tokio::fs::remove_file(&part).await;
    let mut file = tokio::fs::File::create(&part)
        .await
        .context("create the installer file")?;

    let mut hasher = Sha256::new();
    let mut done = 0u64;
    let mut last_emit = Instant::now() - Duration::from_secs(1);
    let mut stream = response.bytes_stream();
    while let Some(chunk) = stream.next().await {
        let chunk = chunk.context("read the installer download")?;
        file.write_all(&chunk)
            .await
            .context("write the installer file")?;
        hasher.update(&chunk);
        done += chunk.len() as u64;
        if last_emit.elapsed() >= Duration::from_millis(100) || (total > 0 && done >= total) {
            let _ = app.emit(
                "update-progress",
                Progress {
                    done,
                    total: total.max(done),
                },
            );
            last_emit = Instant::now();
        }
    }
    file.flush().await.context("finish the installer file")?;
    drop(file);

    if update.expected_size > 0 && done != update.expected_size {
        let _ = tokio::fs::remove_file(&part).await;
        bail!(
            "the installer download is {done} bytes, expected {}",
            update.expected_size
        );
    }
    let actual = format!("{:x}", hasher.finalize());
    if !actual.eq_ignore_ascii_case(&update.sha256) {
        let _ = tokio::fs::remove_file(&part).await;
        bail!("the installer download failed its SHA-256 check");
    }

    let _ = app.emit(
        "update-progress",
        Progress {
            done,
            total: total.max(done),
        },
    );
    let _ = tokio::fs::remove_file(&target).await;
    tokio::fs::rename(&part, &target)
        .await
        .context("save the installer")?;
    Ok(target)
}

/// Runs the NSIS installer without questions and restarts Garam afterwards.
pub fn launch_installer(path: &Path) -> Result<()> {
    #[cfg(windows)]
    {
        std::process::Command::new(path)
            .args(INSTALLER_ARGS)
            .spawn()
            .with_context(|| format!("start the installer at {}", path.display()))?;
        Ok(())
    }
    #[cfg(not(windows))]
    {
        let _ = path;
        bail!("updating is only supported on Windows")
    }
}

#[derive(Clone, Serialize)]
#[serde(rename_all = "camelCase")]
struct Progress {
    done: u64,
    total: u64,
}

fn client() -> Result<reqwest::Client> {
    reqwest::Client::builder()
        .user_agent(concat!("garam-client/", env!("CARGO_PKG_VERSION")))
        .connect_timeout(Duration::from_secs(10))
        .build()
        .context("build the GitHub HTTP client")
}

async fn get_json(client: &reqwest::Client, url: &str) -> Result<Value> {
    let response = client
        .get(url)
        .header("Accept", "application/vnd.github+json")
        .header("X-GitHub-Api-Version", "2022-11-28")
        .timeout(Duration::from_secs(20))
        .send()
        .await
        .with_context(|| format!("GET {url}"))?;
    let status = response.status();
    if !status.is_success() {
        let rate_limited = response
            .headers()
            .get("x-ratelimit-remaining")
            .and_then(|value| value.to_str().ok())
            .is_some_and(|value| value == "0");
        let body = response.text().await.unwrap_or_default();
        let body: String = body.chars().take(300).collect();
        if rate_limited {
            bail!("GitHub's API rate limit was reached; try again in a little while");
        }
        bail!("GitHub returned {status}: {body}");
    }
    response.json().await.context("read GitHub's response")
}

async fn fetch_commits(
    client: &reqwest::Client,
    current: &semver::Version,
    tag: &str,
) -> Result<Vec<UpdateCommit>> {
    // Released tags normally have a `v` prefix, but a hand-made tag may not.
    let mut last = None;
    for base in [format!("v{current}"), current.to_string()] {
        let url = format!("{API}/repos/{REPO}/compare/{base}...{tag}");
        match get_json(client, &url).await {
            Ok(compare) => return Ok(parse_commits(&compare)),
            Err(error) => last = Some(error),
        }
    }
    Err(last.expect("a compare URL was tried"))
}

fn parse_commits(compare: &Value) -> Vec<UpdateCommit> {
    let Some(commits) = compare.get("commits").and_then(Value::as_array) else {
        return Vec::new();
    };
    commits
        .iter()
        .rev()
        .take(100)
        .map(|commit| {
            let sha = commit
                .get("sha")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string();
            let message = commit
                .pointer("/commit/message")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .lines()
                .next()
                .unwrap_or_default()
                .trim()
                .chars()
                .take(300)
                .collect();
            let author = commit
                .pointer("/author/login")
                .and_then(Value::as_str)
                .or_else(|| {
                    commit
                        .pointer("/commit/author/name")
                        .and_then(Value::as_str)
                })
                .unwrap_or("unknown")
                .to_string();
            UpdateCommit {
                sha,
                message,
                author,
            }
        })
        .collect()
}

async fn checksum_from_sums(
    client: &reqwest::Client,
    assets: &[Value],
    installer: &str,
) -> Option<String> {
    let sums = assets
        .iter()
        .find(|asset| asset_name(asset).eq_ignore_ascii_case("SHA256SUMS"))?;
    let url = sums.get("browser_download_url").and_then(Value::as_str)?;
    if !url.starts_with(DOWNLOAD_PREFIX) {
        return None;
    }
    let text = client
        .get(url)
        .timeout(Duration::from_secs(20))
        .send()
        .await
        .ok()?
        .error_for_status()
        .ok()?
        .text()
        .await
        .ok()?;
    for line in text.lines() {
        let mut parts = line.split_whitespace();
        let (Some(hash), Some(file)) = (parts.next(), parts.next()) else {
            continue;
        };
        if file.trim_start_matches('*') == installer {
            return parse_sha256(hash);
        }
    }
    None
}

fn parse_tag(tag: &str) -> Result<semver::Version> {
    let tag = tag.trim();
    let version = tag
        .strip_prefix('v')
        .or_else(|| tag.strip_prefix('V'))
        .unwrap_or(tag);
    semver::Version::parse(version)
        .with_context(|| format!("GitHub release tag {tag:?} is not a version"))
}

fn parse_sha256(value: &str) -> Option<String> {
    let value = value.trim();
    let hash = value.strip_prefix("sha256:").unwrap_or(value);
    (hash.len() == 64 && hash.chars().all(|c| c.is_ascii_hexdigit()))
        .then(|| hash.to_ascii_lowercase())
}

fn asset_name(asset: &Value) -> &str {
    asset
        .get("name")
        .and_then(Value::as_str)
        .unwrap_or_default()
}

fn pick_installer(assets: &[Value]) -> Option<&Value> {
    let mut candidates: Vec<&Value> = assets
        .iter()
        .filter(|asset| {
            let name = asset_name(asset).to_ascii_lowercase();
            name.ends_with(".exe") && name.contains("setup") && !name.contains("arm64")
        })
        .collect();
    candidates.sort_by_key(|asset| {
        let name = asset_name(asset).to_ascii_lowercase();
        !name.contains("x64") && !name.contains("x86_64")
    });
    candidates.into_iter().next()
}

fn safe_file_name(name: &str) -> String {
    let base = Path::new(name)
        .file_name()
        .and_then(|name| name.to_str())
        .unwrap_or_default();
    let cleaned: String = base
        .chars()
        .map(|c| {
            if c.is_ascii_alphanumeric() || matches!(c, '-' | '_' | '.') {
                c
            } else {
                '_'
            }
        })
        .collect();
    if cleaned.to_ascii_lowercase().ends_with(".exe") && !cleaned.starts_with('.') {
        cleaned
    } else {
        "Garam-update-setup.exe".into()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn parses_release_tags() {
        assert_eq!(parse_tag("v0.1.9").unwrap(), semver::Version::new(0, 1, 9));
        assert_eq!(parse_tag("1.2.3").unwrap(), semver::Version::new(1, 2, 3));
        assert!(parse_tag("release").is_err());
    }

    #[test]
    fn picks_the_x64_setup_asset() {
        let assets = vec![
            json!({"name": "Garam-0.1.9-windows-x64.zip"}),
            json!({"name": "Garam_0.1.9_arm64-setup.exe"}),
            json!({"name": "Garam_0.1.9_x64-setup.exe"}),
        ];
        assert_eq!(
            asset_name(pick_installer(&assets).unwrap()),
            "Garam_0.1.9_x64-setup.exe"
        );
    }

    #[test]
    fn parses_github_asset_digests() {
        let digest = "sha256:4440C6EABA7E86FA8D6CAAD63355AC51D433BE7FB8BE133321B33DD43220BD95";
        assert_eq!(
            parse_sha256(digest).unwrap(),
            "4440c6eaba7e86fa8d6caad63355ac51d433be7fb8be133321b33dd43220bd95"
        );
        assert!(parse_sha256("md5:abc").is_none());
        assert!(parse_sha256("not-a-hash").is_none());
    }

    #[test]
    fn keeps_installer_file_names_safe() {
        assert_eq!(
            safe_file_name("Garam_0.1.9_x64-setup.exe"),
            "Garam_0.1.9_x64-setup.exe"
        );
        assert_eq!(
            safe_file_name("../someone else's.exe"),
            "someone_else_s.exe"
        );
        assert_eq!(safe_file_name("notes.txt"), "Garam-update-setup.exe");
    }

    #[test]
    fn commits_are_newest_first_and_use_the_subject() {
        let compare = json!({"commits": [
            {"sha": "aaa", "commit": {"message": "old\nmore detail", "author": {"name": "A"}}, "author": {"login": "alice"}},
            {"sha": "bbb", "commit": {"message": "new", "author": {"name": "B"}}}
        ]});
        let commits = parse_commits(&compare);
        assert_eq!(commits[0].sha, "bbb");
        assert_eq!(commits[0].message, "new");
        assert_eq!(commits[0].author, "B");
        assert_eq!(commits[1].message, "old");
        assert_eq!(commits[1].author, "alice");
    }
}
