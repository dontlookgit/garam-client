// Parsed usercmd buttons (round format v7 bitfield, see the server's FORMAT.md).

export const BUTTONS = {
  W: 1 << 0,
  S: 1 << 1,
  A: 1 << 2,
  D: 1 << 3,
  JUMP: 1 << 4,
  DUCK: 1 << 5,
  FIRE: 1 << 6,
  RIGHT: 1 << 7,
  RELOAD: 1 << 8,
  INSPECT: 1 << 9,
  USE: 1 << 10,
  ZOOM: 1 << 11,
  SCORE: 1 << 12,
  WALK: 1 << 13,
};

/** Value at `tick` from `[tick, value]` change pairs (sorted by tick). */
export function valueAt(changes, tick, fallback = 0) {
  let lo = 0;
  let hi = changes.length - 1;
  let found = -1;
  while (lo <= hi) {
    const mid = (lo + hi) >> 1;
    if (changes[mid][0] <= tick) {
      found = mid;
      lo = mid + 1;
    } else {
      hi = mid - 1;
    }
  }
  return found < 0 ? fallback : changes[found][1];
}

function key(label, bit, extra = "") {
  const el = document.createElement("div");
  el.className = `key ${extra}`.trim();
  el.textContent = label;
  el.dataset.bit = String(bit);
  return el;
}

/** Builds the W/A/S/D cluster plus the action keys. */
export function createKeyboard() {
  const root = document.createElement("div");
  const pad = document.createElement("div");
  pad.className = "keys";
  pad.append(
    document.createElement("div"),
    key("W", BUTTONS.W),
    document.createElement("div"),
    key("A", BUTTONS.A),
    key("S", BUTTONS.S),
    key("D", BUTTONS.D),
    key("SPACE", BUTTONS.JUMP, "wide"),
  );
  const extra = document.createElement("div");
  extra.className = "keys-extra";
  extra.append(
    key("CTRL", BUTTONS.DUCK),
    key("SHIFT", BUTTONS.WALK),
    key("LMB", BUTTONS.FIRE),
    key("RMB", BUTTONS.RIGHT | BUTTONS.ZOOM),
    key("R", BUTTONS.RELOAD),
    key("E", BUTTONS.USE),
    key("F", BUTTONS.INSPECT),
    key("TAB", BUTTONS.SCORE),
  );
  root.append(pad, extra);
  return {
    element: root,
    set(buttons) {
      for (const el of root.querySelectorAll(".key[data-bit]")) {
        el.classList.toggle("on", (buttons & Number(el.dataset.bit)) !== 0);
      }
    },
  };
}

const ROWS = [
  ["W", BUTTONS.W],
  ["A", BUTTONS.A],
  ["S", BUTTONS.S],
  ["D", BUTTONS.D],
  ["Jump", BUTTONS.JUMP],
  ["Crouch", BUTTONS.DUCK],
  ["Walk", BUTTONS.WALK],
  ["Fire", BUTTONS.FIRE],
];

/**
 * Draws a key-press timeline for one round on a canvas: one lane per key,
 * dead time shaded, voice segments as green marks along the bottom.
 */
export function drawTimeline(canvas, { changes, alive, fromTick, toTick, cursorTick, voice = [] }) {
  const ratio = window.devicePixelRatio || 1;
  const width = canvas.clientWidth;
  const height = canvas.clientHeight;
  canvas.width = Math.round(width * ratio);
  canvas.height = Math.round(height * ratio);
  const g = canvas.getContext("2d");
  g.scale(ratio, ratio);
  g.clearRect(0, 0, width, height);
  const css = getComputedStyle(document.documentElement);
  const accent = css.getPropertyValue("--accent").trim() || "#0078d4";
  const label = 46;
  const span = Math.max(1, toTick - fromTick);
  const x = (tick) => label + ((tick - fromTick) / span) * (width - label - 4);
  const laneH = (height - 16) / ROWS.length;

  g.font = "10px Consolas, monospace";
  g.textBaseline = "middle";
  // Dead time.
  for (let i = 0; i < alive.length; i++) {
    const [tick, isAlive] = alive[i];
    if (isAlive) continue;
    const end = i + 1 < alive.length ? alive[i + 1][0] : toTick;
    g.fillStyle = "rgba(255,255,255,0.04)";
    g.fillRect(x(Math.max(tick, fromTick)), 0, x(Math.min(end, toTick)) - x(Math.max(tick, fromTick)), height - 16);
  }
  ROWS.forEach(([name, bit], row) => {
    const y = row * laneH;
    g.fillStyle = "#6f6f6f";
    g.fillText(name, 4, y + laneH / 2);
    g.fillStyle = accent;
    for (let i = 0; i < changes.length; i++) {
      const [tick, buttons] = changes[i];
      if ((buttons & bit) === 0) continue;
      const end = i + 1 < changes.length ? changes[i + 1][0] : toTick;
      if (end < fromTick || tick > toTick) continue;
      const x0 = x(Math.max(tick, fromTick));
      const x1 = Math.max(x0 + 1, x(Math.min(end, toTick)));
      g.fillRect(x0, y + 3, x1 - x0, laneH - 6);
    }
  });
  // Voice.
  g.fillStyle = "#4ec9b0";
  for (const segment of voice) {
    const x0 = x(Math.max(segment.startTick, fromTick));
    const x1 = Math.max(x0 + 2, x(Math.min(segment.endTick + 16, toTick)));
    g.fillRect(x0, height - 10, x1 - x0, 6);
  }
  if (cursorTick != null) {
    g.fillStyle = "#f0f0f0";
    g.fillRect(x(cursorTick), 0, 1, height);
  }
  return (clientX) => {
    const rect = canvas.getBoundingClientRect();
    const t = (clientX - rect.left - label) / (rect.width - label - 4);
    return Math.round(fromTick + Math.min(1, Math.max(0, t)) * span);
  };
}
