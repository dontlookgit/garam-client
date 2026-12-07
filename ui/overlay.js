// The overlay window: draws the state the CS2 plugin sends while
// "Overlay window" is on (keystrokes, speed graph, voice), with the same
// colors and rules as the plugin's in-game panels.

const tauri = window.__TAURI__;
const $ = (id) => document.getElementById(id);

const TEAM_T = 2;
const TEAM_CT = 3;

const colors = {
  accurate: "rgb(140, 220, 140)",
  inaccurate: "rgb(255, 170, 60)",
  tagged: "rgb(240, 80, 80)",
  noLimit: "rgb(220, 220, 220)",
  limitLine: "rgba(140, 220, 140, 0.67)",
  grid: "rgba(255, 255, 255, 0.11)",
  axis: "rgba(90, 90, 90, 0.86)",
  shotOutline: "rgba(10, 10, 10, 0.9)",
};

// The graph always shows at least walking and running speeds, the knife's
// 250 u/s included, and stops growing at bunny hop speeds.
const MIN_GRAPH_SPEED = 260;
const MAX_GRAPH_SPEED = 600;

let latest = null;
let frameRequested = false;

function setState(state) {
  latest = state;
  if (!frameRequested) {
    frameRequested = true;
    requestAnimationFrame(() => {
      frameRequested = false;
      render(latest);
    });
  }
}

function render(state) {
  $("waiting").hidden = !!state;
  $("overlays").hidden = !state;
  if (!state) return;
  renderKeys(state.buttons);
  renderVoice(state.voice);
  renderSpeed(state.speed);
}

function renderKeys(buttons) {
  $("keys-panel").hidden = !buttons;
  if (!buttons) return;
  const pressed = new Set(buttons.pressed || []);
  for (const key of document.querySelectorAll("#keys-panel [data-key]")) {
    key.classList.toggle("on", pressed.has(key.dataset.key));
  }
  $("keys-speed").textContent = buttons.speed ?? 0;
}

function renderVoice(voice) {
  $("voice-panel").hidden = !voice;
  if (!voice) return;
  const list = $("voice-list");
  if (!voice.length) {
    const empty = document.createElement("div");
    empty.className = "ov-voice-empty";
    empty.textContent = "Nobody is talking";
    list.replaceChildren(empty);
    return;
  }
  list.replaceChildren(
    ...voice.map((player) => {
      const row = document.createElement("div");
      const team = player.team === TEAM_CT ? "ct" : player.team === TEAM_T ? "t" : "other";
      row.className = `ov-voice-player ${team}${player.muted ? " muted" : ""}`;
      row.textContent = player.name;
      return row;
    }),
  );
}

function span(className, text) {
  const el = document.createElement("span");
  if (className) el.className = className;
  el.textContent = text;
  return el;
}

function renderSpeed(speed) {
  const panel = $("speed-panel");
  panel.hidden = !speed;
  if (!speed) return;

  panel.classList.toggle("tagged", !!speed.tagged);
  $("speed-tag").hidden = !speed.tagged;
  $("speed-slowed").textContent = `slowed to ${Math.round((speed.slowedTo ?? 1) * 100)}%`;

  const readout = [];
  if (speed.limit > 0) {
    const accurate = speed.speed <= speed.limit;
    readout.push(
      span(accurate ? "accurate" : "inaccurate", accurate ? "ACCURATE" : "INACCURATE"),
      span("muted", `  ·  ${Math.abs(speed.limit - speed.speed)} ${accurate ? "under" : "over"} limit  ·  `),
    );
  }
  readout.push(span("value", String(speed.speed)), span("muted", " u/s"));
  $("speed-readout").replaceChildren(...readout);

  $("speed-footer").textContent = !speed.weapon
    ? "No accuracy limit"
    : speed.limit > 0
      ? `${speed.weapon}  ·  limit ${speed.limit}`
      : `${speed.weapon}  ·  no accuracy limit`;

  drawGraph($("speed-graph"), speed);
}

// Samples are [ticks ago, speed, limit, tagged, shots], oldest first.
function segmentColor([, value, limit, tagged]) {
  if (tagged) return colors.tagged;
  if (limit <= 0) return colors.noLimit;
  return value > limit ? colors.inaccurate : colors.accurate;
}

function shotColor([, value, limit]) {
  if (limit <= 0) return colors.noLimit;
  return value > limit ? colors.tagged : colors.accurate;
}

function drawGraph(canvas, speed) {
  const ratio = window.devicePixelRatio || 1;
  const width = canvas.clientWidth;
  const height = canvas.clientHeight;
  if (width <= 0 || height <= 0) return;
  if (canvas.width !== Math.round(width * ratio) || canvas.height !== Math.round(height * ratio)) {
    canvas.width = Math.round(width * ratio);
    canvas.height = Math.round(height * ratio);
  }
  const ctx = canvas.getContext("2d");
  ctx.setTransform(ratio, 0, 0, ratio, 0, 0);
  ctx.clearRect(0, 0, width, height);

  const samples = speed.samples || [];
  const maxSamples = speed.maxSamples || 256;
  let top = MIN_GRAPH_SPEED;
  for (const sample of samples) top = Math.max(top, sample[1]);
  top = Math.ceil(Math.min(top, MAX_GRAPH_SPEED) / 50) * 50;

  const pad = 5;
  const bottom = height - 1;
  const graphHeight = bottom - pad;
  const toY = (value) => bottom - (Math.min(Math.max(value, 0), top) / top) * graphHeight;
  const toX = (ticksAgo) => width - (ticksAgo / (maxSamples - 1)) * width;

  ctx.lineWidth = 1;
  ctx.strokeStyle = colors.grid;
  ctx.fillStyle = "rgba(255, 255, 255, 0.3)";
  ctx.font = "10px Consolas, monospace";
  for (let value = 100; value < top; value += 100) {
    const y = Math.round(toY(value)) + 0.5;
    ctx.beginPath();
    ctx.moveTo(0, y);
    ctx.lineTo(width, y);
    ctx.stroke();
    ctx.fillText(String(value), 2, y - 2);
  }
  ctx.strokeStyle = colors.axis;
  ctx.beginPath();
  ctx.moveTo(0, bottom + 0.5);
  ctx.lineTo(width, bottom + 0.5);
  ctx.stroke();

  if (speed.limit > 0) {
    const y = toY(speed.limit);
    ctx.save();
    ctx.setLineDash([5, 4]);
    ctx.lineWidth = 1.5;
    ctx.strokeStyle = colors.limitLine;
    ctx.beginPath();
    ctx.moveTo(0, y);
    ctx.lineTo(width, y);
    ctx.stroke();
    ctx.restore();
  }

  ctx.lineWidth = 2;
  ctx.lineCap = "round";
  for (let i = 1; i < samples.length; i++) {
    const previous = samples[i - 1];
    const sample = samples[i];
    ctx.strokeStyle = segmentColor(sample);
    ctx.beginPath();
    ctx.moveTo(toX(previous[0]), toY(previous[1]));
    ctx.lineTo(toX(sample[0]), toY(sample[1]));
    ctx.stroke();
  }

  // Shots on top of the curve, at the speed the player had when firing.
  for (const sample of samples) {
    if (!sample[4]) continue;
    const x = toX(sample[0]);
    const y = toY(sample[1]);
    ctx.fillStyle = colors.shotOutline;
    ctx.beginPath();
    ctx.arc(x, y, 5, 0, Math.PI * 2);
    ctx.fill();
    ctx.fillStyle = shotColor(sample);
    ctx.beginPath();
    ctx.arc(x, y, 3.5, 0, Math.PI * 2);
    ctx.fill();
  }
}

window.addEventListener("resize", () => render(latest));

if (tauri) {
  tauri.event.listen("overlay-state", (event) => setState(event.payload ?? null));
  tauri.core.invoke("overlay_state").then((state) => setState(state ?? null)).catch(() => {});
} else {
  render(null);
}
