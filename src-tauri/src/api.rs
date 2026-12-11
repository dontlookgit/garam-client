//! HTTP client for the Garam site (`/api/client/v1` plus the shared
//! `/matches` endpoints). Runs in Rust so the token never reaches the webview
//! and large uploads/downloads stream from disk.

use std::net::SocketAddr;
use std::path::Path;
use std::sync::Arc;
use std::time::Duration;

use anyhow::{anyhow, bail, Context, Result};
use futures_util::StreamExt;
use reqwest::{Client, RequestBuilder, Response, StatusCode};
use serde_json::Value;
use tokio::io::AsyncWriteExt;

#[derive(Clone)]
pub struct ServerApi {
    client: Client,
    base: String,
    token: Option<String>,
}

/// Progress callback: `(bytes done, total bytes)`.
pub type Progress = Arc<dyn Fn(u64, u64) + Send + Sync>;

impl ServerApi {
    pub fn new(base: &str, token: Option<String>, connect: Option<&str>) -> Result<Self> {
        let mut base = crate::config::normalize_server_url(base);
        if !(base.starts_with("http://") || base.starts_with("https://")) {
            bail!("the server URL must start with http:// or https://");
        }
        let mut builder = Client::builder()
            .user_agent(concat!("garam-client/", env!("CARGO_PKG_VERSION")))
            .connect_timeout(Duration::from_secs(10));
        if let Some(connect) = connect.map(str::trim).filter(|c| !c.is_empty()) {
            // Connect to the direct address but keep the URL's host name: it
            // is part of the HTTP Host header, and servers behind a proxy
            // often route on it. The port has to match the direct service.
            let addr: SocketAddr = connect.parse().with_context(|| {
                format!(
                    "the direct address {connect:?} must be an IP and port, e.g. 100.89.76.55:4000"
                )
            })?;
            let mut url = reqwest::Url::parse(&base).context("server URL")?;
            let host = url
                .host_str()
                .context("the server URL has no host name")?
                .to_string();
            url.set_port(Some(addr.port()))
                .map_err(|_| anyhow!("the server URL cannot use port {}", addr.port()))?;
            base = url.to_string().trim_end_matches('/').to_string();
            builder = builder.resolve(&host, addr);
        }
        let client = builder.build()?;
        Ok(Self {
            client,
            base,
            token,
        })
    }

    fn url(&self, path: &str) -> String {
        format!("{}{}", self.base, path)
    }

    fn authed(&self, request: RequestBuilder) -> RequestBuilder {
        match &self.token {
            Some(token) => request.bearer_auth(token),
            None => request,
        }
    }

    async fn check(response: Response) -> Result<Response> {
        let status = response.status();
        if status.is_success() {
            return Ok(response);
        }
        let body = response.text().await.unwrap_or_default();
        let message = serde_json::from_str::<Value>(&body)
            .ok()
            .and_then(|v| v.get("error").and_then(Value::as_str).map(str::to_string))
            .unwrap_or_else(|| body.chars().take(200).collect());
        if status == StatusCode::UNAUTHORIZED {
            bail!("signed out: {message}");
        }
        bail!("server returned {status}: {message}")
    }

    pub async fn get_json(&self, path: &str) -> Result<Value> {
        let response = self
            .authed(self.client.get(self.url(path)))
            .timeout(Duration::from_secs(60))
            .send()
            .await
            .with_context(|| format!("GET {path}"))?;
        Ok(Self::check(response).await?.json().await?)
    }

    pub async fn get_bytes(&self, path: &str) -> Result<Vec<u8>> {
        let response = self
            .authed(self.client.get(self.url(path)))
            .timeout(Duration::from_secs(120))
            .send()
            .await
            .with_context(|| format!("GET {path}"))?;
        Ok(Self::check(response).await?.bytes().await?.to_vec())
    }

    pub async fn info(&self) -> Result<Value> {
        self.get_json("/api/client/v1/info").await
    }

    /// Exchanges a username/password for a long-lived client token.
    pub async fn sign_in(&self, username: &str, password: &str, label: &str) -> Result<Value> {
        let response = self
            .client
            .post(self.url("/api/client/v1/token"))
            .json(&serde_json::json!({
                "username": username,
                "password": password,
                "label": label,
            }))
            .timeout(Duration::from_secs(30))
            .send()
            .await
            .context("connect to the server")?;
        Ok(Self::check(response).await?.json().await?)
    }

    pub async fn sign_out(&self) -> Result<()> {
        let response = self
            .authed(self.client.delete(self.url("/api/client/v1/token")))
            .timeout(Duration::from_secs(15))
            .send()
            .await?;
        Self::check(response).await?;
        Ok(())
    }

    /// Streams a demo to `POST /matches`. The server parses it before
    /// answering, so the response arrives some seconds after the last byte.
    /// `share` shares the match with the uploader's team. A demo already in
    /// the library comes back as `{"duplicateOf": id, "message": ...}`.
    pub async fn upload(&self, path: &Path, share: bool, progress: Progress) -> Result<Value> {
        let file = tokio::fs::File::open(path)
            .await
            .with_context(|| format!("open {}", path.display()))?;
        let total = file.metadata().await?.len();
        let name = path
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("demo.dem")
            .to_string();
        let mut sent = 0_u64;
        let stream = tokio_util::io::ReaderStream::with_capacity(file, 256 * 1024).map(
            move |chunk| {
                if let Ok(bytes) = &chunk {
                    sent += bytes.len() as u64;
                    progress(sent, total);
                }
                chunk
            },
        );
        let body = reqwest::Body::wrap_stream(stream);
        let part = reqwest::multipart::Part::stream_with_length(body, total)
            .file_name(name)
            .mime_str("application/octet-stream")?;
        let form = reqwest::multipart::Form::new().part("file", part);
        let share = if share { "team" } else { "private" };
        let response = self
            .authed(self.client.post(self.url(&format!("/matches?share={share}"))))
            .multipart(form)
            .timeout(Duration::from_secs(30 * 60))
            .send()
            .await
            .context("upload demo")?;
        if response.status() == StatusCode::CONFLICT {
            let body: Value = response.json().await.unwrap_or(Value::Null);
            let message = body
                .get("error")
                .and_then(Value::as_str)
                .unwrap_or("this demo is already being uploaded")
                .to_string();
            return match body.get("matchId").and_then(Value::as_str) {
                Some(id) => Ok(serde_json::json!({ "duplicateOf": id, "message": message })),
                None => bail!("{message}"),
            };
        }
        Ok(Self::check(response).await?.json().await?)
    }

    /// `PATCH /matches/{id}`: shares a match with its uploader's team or
    /// makes it private.
    pub async fn set_match_shared(&self, id: &str, shared: bool) -> Result<Value> {
        let response = self
            .authed(self.client.patch(self.url(&format!("/matches/{id}"))))
            .json(&serde_json::json!({ "shared": shared }))
            .timeout(Duration::from_secs(30))
            .send()
            .await
            .context("change sharing")?;
        Ok(Self::check(response).await?.json().await?)
    }

    /// Downloads a match's original demo to `target` (via a `.part` file).
    pub async fn download_demo(&self, id: &str, target: &Path, progress: Progress) -> Result<()> {
        let response = self
            .authed(
                self.client
                    .get(self.url(&format!("/api/client/v1/matches/{id}/demo"))),
            )
            .timeout(Duration::from_secs(30 * 60))
            .send()
            .await
            .context("download demo")?;
        let response = Self::check(response).await?;
        let total = response.content_length().unwrap_or(0);
        if let Some(parent) = target.parent() {
            tokio::fs::create_dir_all(parent).await?;
        }
        let part = target.with_extension("dem.part");
        let mut file = tokio::fs::File::create(&part).await?;
        let mut done = 0_u64;
        let mut stream = response.bytes_stream();
        while let Some(chunk) = stream.next().await {
            let chunk = chunk.map_err(|e| anyhow!("download interrupted: {e}"))?;
            file.write_all(&chunk).await?;
            done += chunk.len() as u64;
            progress(done, total);
        }
        file.flush().await?;
        drop(file);
        if total != 0 && done != total {
            let _ = tokio::fs::remove_file(&part).await;
            bail!("download incomplete ({done} of {total} bytes)");
        }
        tokio::fs::rename(&part, target).await?;
        Ok(())
    }
}
