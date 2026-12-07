//! WebSocket server the CS2 playback plugin connects to
//! (`ws://localhost:<CSDM_WS_PORT>?process=game`).
//!
//! When CS2 is already running with the plugin, a new demo is started by
//! sending `{"name":"playdemo","payload":"<path>"}` and waiting for the
//! plugin's `{"name":"status","payload":"ok"}` instead of restarting the game.

use std::sync::{Arc, Mutex};
use std::time::Duration;

use anyhow::{anyhow, bail, Result};
use futures_util::{SinkExt, StreamExt};
use serde_json::{json, Value};
use tokio::net::TcpListener;
use tokio::sync::{broadcast, mpsc, watch};
use tokio_tungstenite::tungstenite::Message;

/// CS Demo Manager uses 4574; a different range avoids clashing with it.
const PORTS: std::ops::RangeInclusive<u16> = 4581..=4599;

pub struct PluginLink {
    pub port: u16,
    sender: Mutex<Option<mpsc::UnboundedSender<String>>>,
    incoming: broadcast::Sender<Value>,
    /// The latest overlay state the plugin sent (`{"name":"overlay"}`), `None`
    /// when there is nothing to show. Kept apart from `incoming`: it comes
    /// ~30 times a second and only the newest one matters.
    overlay: watch::Sender<Option<Value>>,
}

impl PluginLink {
    pub async fn start() -> Result<Arc<Self>> {
        let mut bound = None;
        for port in PORTS {
            if let Ok(listener) = TcpListener::bind(("127.0.0.1", port)).await {
                bound = Some((port, listener));
                break;
            }
        }
        let (port, listener) =
            bound.ok_or_else(|| anyhow!("no free local port for the CS2 plugin link"))?;
        let (incoming, _) = broadcast::channel(64);
        let (overlay, _) = watch::channel(None);
        let link = Arc::new(Self {
            port,
            sender: Mutex::new(None),
            incoming,
            overlay,
        });
        let accept_link = link.clone();
        tokio::spawn(async move {
            loop {
                let Ok((stream, _)) = listener.accept().await else {
                    continue;
                };
                let link = accept_link.clone();
                tokio::spawn(async move {
                    if let Err(error) = link.serve(stream).await {
                        eprintln!("plugin link: {error:#}");
                    }
                });
            }
        });
        Ok(link)
    }

    async fn serve(self: Arc<Self>, stream: tokio::net::TcpStream) -> Result<()> {
        let socket = tokio_tungstenite::accept_async(stream).await?;
        let (mut write, mut read) = socket.split();
        let (tx, mut rx) = mpsc::unbounded_channel::<String>();
        *self.sender.lock().map_err(|_| anyhow!("link poisoned"))? = Some(tx.clone());

        let writer = tokio::spawn(async move {
            while let Some(text) = rx.recv().await {
                if write.send(Message::Text(text.into())).await.is_err() {
                    break;
                }
            }
        });
        while let Some(message) = read.next().await {
            match message {
                Ok(Message::Text(text)) => {
                    if let Ok(mut value) = serde_json::from_str::<Value>(&text) {
                        if value.get("name").and_then(Value::as_str) == Some("overlay") {
                            let payload = value.get_mut("payload").map(Value::take);
                            self.overlay.send_replace(payload.filter(|p| !p.is_null()));
                        } else {
                            let _ = self.incoming.send(value);
                        }
                    }
                }
                Ok(Message::Close(_)) | Err(_) => break,
                _ => {}
            }
        }
        writer.abort();
        self.overlay.send_replace(None);
        // Only forget the sender if a newer connection did not replace it.
        if let Ok(mut sender) = self.sender.lock() {
            if sender.as_ref().is_some_and(|s| s.same_channel(&tx)) {
                *sender = None;
            }
        }
        Ok(())
    }

    /// Follows the overlay state the plugin sends.
    pub fn overlay_states(&self) -> watch::Receiver<Option<Value>> {
        self.overlay.subscribe()
    }

    pub fn connected(&self) -> bool {
        self.sender
            .lock()
            .map(|s| s.as_ref().is_some_and(|tx| !tx.is_closed()))
            .unwrap_or(false)
    }

    /// Asks a running CS2 to play `demo_path` (its `.json` actions are read by
    /// the plugin before it answers).
    pub async fn play_demo(&self, demo_path: &str) -> Result<()> {
        let mut replies = self.incoming.subscribe();
        let sender = self
            .sender
            .lock()
            .map_err(|_| anyhow!("link poisoned"))?
            .clone()
            .ok_or_else(|| anyhow!("CS2 plugin not connected"))?;
        sender
            .send(json!({ "name": "playdemo", "payload": demo_path }).to_string())
            .map_err(|_| anyhow!("CS2 plugin disconnected"))?;
        let wait = async {
            loop {
                let value = replies.recv().await?;
                if value.get("name").and_then(Value::as_str) == Some("status") {
                    return Ok::<_, anyhow::Error>(value);
                }
            }
        };
        match tokio::time::timeout(Duration::from_secs(5), wait).await {
            Ok(Ok(value)) if value.get("payload").and_then(Value::as_str) == Some("ok") => Ok(()),
            Ok(Ok(value)) => bail!("CS2 plugin refused the demo: {value}"),
            Ok(Err(error)) => Err(error),
            Err(_) => bail!("CS2 plugin did not answer"),
        }
    }
}
