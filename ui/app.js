// Garam client UI. Talks to the C# side through window.garam (see
// src/Garam.Client/WebWindow.cs); never to the server directly (the token stays in C#).
import { parseVoice, voiceSupported, VoicePlayer } from "./voice.js";
import { createKeyboard, drawTimeline, valueAt } from "./keys.js";

const { invoke, listen } = window.garam;

// ---------------------------------------------------------------- helpers

function h(tag, attrs = {}, ...children) {
  const el = document.createElement(tag);
  for (const [key, value] of Object.entries(attrs || {})) {
    if (value == null || value === false) continue;
    if (key === "class") el.className = value;
    else if (key === "style") el.setAttribute("style", value);
    else if (key.startsWith("on")) el.addEventListener(key.slice(2).toLowerCase(), value);
    else if (key === "disabled" || key === "checked" || key === "selected") el[key] = !!value;
    else if (key === "value") el.value = value;
    else el.setAttribute(key, value === true ? "" : value);
  }
  for (const child of children.flat(Infinity)) {
    if (child == null || child === false) continue;
    el.append(child instanceof Node ? child : document.createTextNode(String(child)));
  }
  return el;
}

const $ = (id) => document.getElementById(id);

function toast(message, kind = "", ms = 5000) {
  const el = h("div", { class: `toast ${kind}` }, message);
  $("toasts").append(el);
  if (ms) setTimeout(() => el.remove(), ms);
  return el;
}

function errorText(error) {
  return typeof error === "string" ? error : error?.message || String(error);
}

function fail(error) {
  toast(errorText(error), "error", 9000);
}

function confirmModal(title, text, okLabel = "OK", danger = false) {
  return new Promise((resolve) => {
    const close = (value) => {
      back.remove();
      resolve(value);
    };
    const back = h(
      "div",
      { class: "modal-back" },
      h(
        "div",
        { class: "modal" },
        h("h2", {}, title),
        h("div", { class: "muted", style: "margin-top:8px" }, text),
        h(
          "div",
          { class: "actions" },
          h("button", { class: "btn", onclick: () => close(false) }, "Cancel"),
          h("button", { class: `btn ${danger ? "danger" : "primary"}`, onclick: () => close(true) }, okLabel),
        ),
      ),
    );
    document.body.append(back);
  });
}

function commitRows(commits) {
  return h(
    "div",
    { class: "commit-list" },
    ...commits.map((commit) =>
      h(
        "div",
        { class: "commit" },
        h("code", { class: "commit-sha" }, String(commit.sha || "").slice(0, 7)),
        h(
          "div",
          { class: "commit-body" },
          h("div", { class: "commit-msg" }, commit.message || "(no message)"),
          commit.author ? h("div", { class: "commit-author" }, commit.author) : null,
        ),
      ),
    ),
  );
}

function updateChanges(update) {
  const commits = Array.isArray(update.commits) ? update.commits : [];
  if (commits.length) return [h("h3", {}, "Commit changes"), commitRows(commits)];
  return [
    h("h3", {}, "Release notes"),
    h("pre", { class: "release-notes" }, update.notes || "No changelog was published for this release."),
  ];
}

function showUpdatePrompt(update) {
  return new Promise((resolve) => {
    let unlisten = null;
    const close = () => {
      if (unlisten) unlisten();
      back.remove();
      resolve();
    };
    const bar = h("div", { class: "progress" }, h("div"));
    const status = h("div", { class: "dim", style: "margin-top:8px" });
    const progress = h("div", { class: "hidden" }, bar, status);
    const installBtn = h("button", { class: "btn primary", onclick: install }, "Install update");
    const laterBtn = h("button", { class: "btn", onclick: close }, "Later");
    const back = h(
      "div",
      { class: "modal-back" },
      h(
        "div",
        { class: "modal wide" },
        h("h2", {}, "Update available"),
        h(
          "div",
          { class: "update-versions" },
          h("span", { class: "badge accent" }, `${update.currentVersion} → ${update.version}`),
          update.size ? h("span", { class: "dim" }, `${fmtSize(update.size)} installer`) : null,
        ),
        h("div", { class: "sub", style: "margin-top:10px" }, update.name || `Garam ${update.version} is available.`),
        ...updateChanges(update),
        h(
          "div",
          { class: "dim", style: "margin-top:12px" },
          "Garam will download the installer, then close and restart to finish the update.",
        ),
        progress,
        h("div", { class: "actions" }, laterBtn, installBtn),
      ),
    );
    document.body.append(back);

    async function install() {
      installBtn.disabled = true;
      laterBtn.disabled = true;
      progress.classList.remove("hidden");
      status.textContent = "Downloading the installer…";
      try {
        unlisten = await listen("update-progress", ({ done, total }) => {
          const pct = total ? Math.min(100, Math.round((done / total) * 100)) : 0;
          bar.firstChild.style.width = `${pct}%`;
          status.textContent = total
            ? `Downloading the installer… ${pct}% (${fmtSize(done)} of ${fmtSize(total)})`
            : `Downloading the installer… ${fmtSize(done)}`;
        });
        await invoke("install_update");
        status.textContent = "Installing… Garam will close and restart.";
      } catch (error) {
        if (unlisten) unlisten();
        unlisten = null;
        progress.classList.add("hidden");
        installBtn.disabled = false;
        laterBtn.disabled = false;
        fail(error);
      }
    }
  });
}

async function showInstalledChangelog() {
  let pending;
  try {
    pending = await invoke("take_pending_changelog");
  } catch {
    return;
  }
  if (!pending) return;
  await new Promise((resolve) => {
    const back = h(
      "div",
      { class: "modal-back" },
      h(
        "div",
        { class: "modal wide" },
        h("h2", {}, `Garam ${pending.version} is installed`),
        h("div", { class: "sub", style: "margin-top:6px" }, pending.name || "Here is what changed in this update."),
        ...updateChanges(pending),
        h(
          "div",
          { class: "actions" },
          h("button", { class: "btn primary", onclick: () => { back.remove(); resolve(); } }, "Done"),
        ),
      ),
    );
    document.body.append(back);
  });
}

async function checkForUpdates({ manual = false } = {}) {
  if (state.updatePromptOpen) return;
  if (state.checkingUpdate) {
    if (manual) toast("Already checking for updates…");
    return;
  }
  state.checkingUpdate = true;
  try {
    const update = await invoke("check_for_update", { manual });
    if (!update) {
      if (manual) toast(state.appVersion ? `Garam ${state.appVersion} is up to date` : "Garam is up to date", "ok");
      return;
    }
    state.updatePromptOpen = true;
    try {
      await showUpdatePrompt(update);
    } finally {
      state.updatePromptOpen = false;
    }
  } catch (error) {
    if (manual) fail(error);
  } finally {
    state.checkingUpdate = false;
  }
}

const fmtSize = (bytes) =>
  bytes > 1e9 ? `${(bytes / 1e9).toFixed(2)} GB` : bytes > 1e6 ? `${(bytes / 1e6).toFixed(1)} MB` : `${Math.round(bytes / 1e3)} KB`;
const fmtDate = (ms) => (ms ? new Date(ms).toLocaleString(undefined, { dateStyle: "medium", timeStyle: "short" }) : "");
const fmtClock = (seconds) => {
  const s = Math.max(0, Math.floor(seconds));
  return `${Math.floor(s / 60)}:${String(s % 60).padStart(2, "0")}`;
};
const mapLabel = (map) => (map || "unknown").replace(/^de_/, "").replace(/^\w/, (c) => c.toUpperCase());

// ------------------------------------------------------------------ state

const state = {
  config: null,
  env: null,
  view: "library",
  matchId: null,
  matches: null,
  transfers: new Map(), // key -> {done,total}
  voiceOk: null,
  me: undefined, // GET /me: { username, isAdmin, team }; null when it failed
  appVersion: null,
  checkingUpdate: false,
  updatePromptOpen: false,
  libraryFilters: new Set(),
};

function radarUrl(map) {
  return state.config?.serverUrl ? `${state.config.serverUrl}/maps/${encodeURIComponent(map)}/radar.png` : "";
}

// --------------------------------------------------------------- shell UI

function setCrumbs(...parts) {
  const el = $("crumbs");
  el.replaceChildren();
  parts.forEach((part, i) => {
    if (i) el.append(h("span", { class: "sep" }, "›"));
    el.append(part instanceof Node ? part : h(i === parts.length - 1 ? "b" : "span", {}, part));
  });
}

function setActions(...buttons) {
  $("topActions").replaceChildren(...buttons);
}

function renderAccount() {
  const el = $("railAccount");
  const c = state.config;
  if (!c?.signedIn) {
    el.replaceChildren(h("div", { class: "muted" }, "Not signed in"), h("div", { class: "server" }, c?.serverUrl || ""));
    return;
  }
  el.replaceChildren(h("div", { class: "who" }, c.username || "signed in"), h("div", { class: "server" }, c.serverUrl));
}

function envLine(level, text) {
  return h("div", { class: "env-line" }, h("span", { class: `dot ${level}` }), h("span", {}, text));
}

function renderEnv() {
  const e = state.env;
  const el = $("railEnv");
  if (!e) {
    el.replaceChildren(envLine("", "Checking…"));
    return;
  }
  const lines = [
    e.faceitProcesses.length ? envLine("bad", "FACEIT running: playback blocked") : envLine("ok", "FACEIT not running"),
    envLine(e.steamRunning ? "ok" : "warn", e.steamRunning ? "Steam running" : "Steam not running"),
    envLine(e.cs2Folder ? "ok" : "bad", e.cs2Folder ? (e.cs2Running ? "CS2 running" : "CS2 found") : "CS2 not found"),
    e.gameRunningFromClient
      ? envLine(e.pluginConnected ? "ok" : "warn", e.pluginConnected ? "Playback plugin connected" : "Plugin loading…")
      : null,
  ];
  el.replaceChildren(...lines.filter(Boolean));
}

async function refreshEnv() {
  try {
    state.env = await invoke("environment");
  } catch {
    state.env = null;
  }
  renderEnv();
}

function faceitBanner() {
  const running = state.env?.faceitProcesses || [];
  // An empty fragment, not null: DOM append() would print "null".
  if (!running.length) return document.createDocumentFragment();
  return h(
    "div",
    { class: "banner" },
    h("b", {}, "FACEIT is running."),
    h(
      "span",
      {},
      ` CS2 playback is disabled while ${running.join(", ")} ${running.length > 1 ? "are" : "is"} open, because starting CS2 with -insecure next to FACEIT's anti-cheat can get your account flagged. Close FACEIT completely to watch demos.`,
    ),
  );
}

function navigate(view, matchId = null) {
  state.view = view;
  state.matchId = matchId;
  for (const item of document.querySelectorAll(".rail-item")) {
    item.classList.toggle("active", item.dataset.view === (view === "match" ? "library" : view));
  }
  if (activeRound) activeRound.dispose();
  activeRound = null;
  render();
}

function render() {
  const view = $("view");
  view.replaceChildren();
  setActions();
  if (state.view === "settings") return renderSettings(view);
  if (state.view === "local") return renderLocal(view);
  if (!state.config?.signedIn) return renderLogin(view);
  if (state.view === "match") return renderMatch(view, state.matchId);
  return renderLibrary(view);
}

// ------------------------------------------------------------------ watch

// Players whose voice the user turned off, per server match (player indexes).
// Kept between visits; applied when watching in CS2 and in the round player.
const mutedVoicesKey = (id) => `garam.mutedVoices.${id}`;

function mutedVoices(id) {
  try {
    const list = JSON.parse(localStorage.getItem(mutedVoicesKey(id)) || "[]");
    return new Set(Array.isArray(list) ? list.filter(Number.isInteger) : []);
  } catch {
    return new Set();
  }
}

function setVoiceMuted(id, index, muted) {
  const set = mutedVoices(id);
  if (muted) set.add(index);
  else set.delete(index);
  if (set.size) localStorage.setItem(mutedVoicesKey(id), JSON.stringify([...set]));
  else localStorage.removeItem(mutedVoicesKey(id));
}

async function watch(source, mode, label) {
  if (state.env?.faceitProcesses?.length) {
    await refreshEnv();
    if (state.env?.faceitProcesses?.length) {
      fail(`FACEIT is running (${state.env.faceitProcesses.join(", ")}). Close it completely before watching demos.`);
      return;
    }
  }
  const note = toast(`Preparing ${label}…`, "", 0);
  try {
    const muted = source.kind === "server" ? [...mutedVoices(source.id)] : [];
    const message = await invoke("watch", { source, mode, muted });
    note.remove();
    // The demo is in the cache now, downloaded if it wasn't already.
    if (source.kind === "server") {
      const match = state.matches?.find((m) => m.id === source.id);
      if (match) match.cached = true;
    }
    toast(`${label}: ${message}`, "ok");
  } catch (error) {
    note.remove();
    if (errorText(error) === "CS2_RUNNING") {
      const ok = await confirmModal(
        "Close CS2?",
        "CS2 is already running without the Garam playback plugin. It has to restart with -insecure and the plugin to play this demo. Close CS2 now?",
        "Close CS2 and watch",
        true,
      );
      if (!ok) return;
      await invoke("close_cs2");
      toast("Closing CS2…");
      setTimeout(() => watch(source, mode, label), 3000);
      return;
    }
    fail(error);
  } finally {
    refreshEnv();
  }
}

// ------------------------------------------------------------------ login

function renderLogin(view) {
  setCrumbs("Sign in");
  const server = h("input", { type: "text", spellcheck: "false", value: state.config?.serverUrl || "", placeholder: "https://example.com/garam" });
  const user = h("input", { type: "text", autocomplete: "username" });
  const pass = h("input", { type: "password", autocomplete: "current-password" });
  const go = h("button", { class: "btn primary", type: "submit" }, "Sign in");
  const form = h(
    "form",
    {
      class: "form",
      onsubmit: async (event) => {
        event.preventDefault();
        go.disabled = true;
        try {
          state.config = await invoke("sign_in", { serverUrl: server.value, username: user.value, password: pass.value });
          state.me = undefined;
          renderAccount();
          state.matches = null;
          render();
        } catch (error) {
          fail(error);
        } finally {
          go.disabled = false;
        }
      },
    },
    h("label", {}, "Garam server"),
    server,
    h("label", {}, "Username"),
    user,
    h("label", {}, "Password"),
    pass,
    h("div", {}, go),
  );
  view.append(
    h(
      "div",
      { class: "login" },
      h("h2", {}, "Sign in to Garam"),
      h("div", { class: "sub" }, "Use your Garam site account. The client keeps a device token, not your password."),
      form,
    ),
  );
}

// ---------------------------------------------------------------- library

async function loadMe() {
  if (state.me === undefined) state.me = await invoke("me").catch(() => null);
  return state.me;
}

async function uploadFiles(paths) {
  if (!paths?.length) return;
  for (const path of paths) {
    const name = path.split(/[\\/]/).pop();
    const note = toast(`Uploading ${name}…`, "", 0);
    try {
      const meta = await invoke("upload_demo", { path });
      note.remove();
      if (meta.duplicateOf) {
        // The server already has this exact file: point at that match.
        const id = meta.duplicateOf;
        toast(
          h(
            "span",
            {},
            `${name}: ${meta.message || "already on Garam"}. `,
            h("a", { class: "toast-link", onclick: () => navigate("match", id) }, "Open it"),
          ),
          "",
          9000,
        );
        continue;
      }
      toast(`${name} uploaded and parsed: ${mapLabel(meta.map)}, ${meta.roundCount} rounds`, "ok");
    } catch (error) {
      note.remove();
      fail(`${name}: ${errorText(error)}`);
    } finally {
      state.transfers.delete(path);
    }
  }
  state.matches = null;
  if (state.view === "library" || state.view === "local") render();
}

// The match's demo is already on this PC, so watching it starts without a download.
function localBadge(m) {
  return m.cached ? h("span", { class: "badge local", title: "Already downloaded to this PC: watching starts without a download" }, "local") : null;
}

// The signed-in username. Usernames are case-insensitive (garam-web 0.8
// lowercases them), and /me is fresher than the name saved at sign-in.
function myName() {
  return (state.me?.username || state.config?.username || "").toLowerCase();
}

function isMine(m) {
  return !!m.owner && m.owner.toLowerCase() === myName();
}

// garam-web 0.8 keeps demos in libraries: each account's own ("user") and
// each team's ("team"). Older servers send no `library`: every demo is then
// the uploader's, shared with at most one team.
function inTeamLibrary(m) {
  return m.library?.kind === "team";
}

// Uploaded privately (or before teams existed): only the uploader and admins see it.
function isPrivateDemo(m) {
  return !m.team && !inTeamLibrary(m) && !!m.owner;
}

function isTeamDemo(m) {
  return !!m.team || inTeamLibrary(m);
}

const LIBRARY_FILTER_LABELS = { private: "Private", team: "Team", local: "Local" };

// Visibility filters widen (Private or Team); Local narrows the result to
// demos already downloaded to this PC. An empty set shows everything.
function matchesLibraryFilters(m) {
  const filters = state.libraryFilters;
  const anyVisibility = filters.has("private") || filters.has("team");
  const visible = (filters.has("private") && isPrivateDemo(m)) || (filters.has("team") && isTeamDemo(m));
  return (!anyVisibility || visible) && (!filters.has("local") || !!m.cached);
}

function privateBadge(m) {
  if (!isPrivateDemo(m)) return null;
  return h("span", { class: "badge private", title: isMine(m) ? "Only you can see this demo" : `Only ${m.owner} can see this demo` }, "private");
}

// Where a shared demo lives: a team's library, or a personal demo shared with teams.
function teamBadge(m) {
  if (inTeamLibrary(m)) {
    const by = m.owner ? `, uploaded by ${m.owner}` : "";
    return h("span", { class: "badge team", title: `In ${m.library.name}'s team library${by}` }, m.library.name);
  }
  if (!m.team) return null;
  const extra = Math.max((m.sharedTeams?.length || 1) - 1, 0);
  const label = extra ? `${m.team} +${extra}` : m.team;
  const title = extra ? `Shared with ${m.team} and ${extra} more team${extra > 1 ? "s" : ""}` : `Shared with ${m.team}`;
  return h("span", { class: "badge team", title }, label);
}

// Share/unshare button for the uploader (or an admin). Only personal demos
// can be shared from the client; a demo in a team library is managed on the
// website.
function shareButton(m, onChange) {
  const me = state.me;
  const mine = isMine(m);
  if (!m.owner || inTeamLibrary(m) || !(mine || me?.isAdmin)) return null;
  if (!m.team && mine && !me?.team) return null; // no team to share with
  const listed = state.matches?.find((x) => x.id === m.id);
  const teams = listed?.sharedTeams?.length || (m.team ? 1 : 0);
  const button = h(
    "button",
    {
      class: "btn",
      title: m.team
        ? `Shared with ${teams > 1 ? `${teams} teams` : m.team}. Make it visible only to ${mine ? "you" : m.owner}.`
        : `Let ${mine ? "your" : `${m.owner}'s`} team see this demo`,
      onclick: async () => {
        button.disabled = true;
        try {
          const updated = await invoke("set_match_shared", { id: m.id, shared: !m.team });
          m.team = updated.team ?? null;
          if (updated.library) m.library = updated.library;
          // The list's sharedTeams is now stale: reload it next time.
          state.matches = null;
          toast(m.team ? `Shared with ${m.team}` : "Now private: only the uploader can see it", "ok");
          onChange();
        } catch (error) {
          button.disabled = false;
          fail(error);
        }
      },
    },
    m.team ? "Make private" : "Share with team",
  );
  return button;
}

function matchCard(m) {
  const lineup = h(
    "div",
    { class: "card-lineup" },
    h("div", { class: "ct" }, (m.ctPlayers || []).join(", ") || "—"),
    h("div", { class: "t" }, (m.tPlayers || []).join(", ") || "—"),
  );
  return h(
    "div",
    { class: "card", onclick: () => navigate("match", m.id) },
    h("div", { class: "thumb", style: `background-image:url("${radarUrl(m.map)}")` }),
    h(
      "div",
      {},
      h(
        "div",
        { class: "card-head" },
        h("span", { class: "card-map" }, mapLabel(m.map)),
        m.platform ? h("span", { class: "badge accent" }, m.platform) : null,
        h("span", { class: "card-score" }, h("span", { class: "ct" }, m.ctScore), h("span", { class: "dim" }, " : "), h("span", { class: "t" }, m.tScore)),
      ),
      lineup,
      h(
        "div",
        { class: "card-meta" },
        h("span", {}, fmtDate(m.createdAtMs)),
        h("span", {}, `${m.roundCount} rounds`),
        m.hasDemo ? h("span", { class: "badge good" }, "CS2 ready") : h("span", { class: "badge", title: "The server does not have this match's .dem file (parsed before it kept demo files, or the server does not keep them); re-upload to watch in CS2" }, "no demo file"),
        localBadge(m),
        privateBadge(m),
        teamBadge(m),
        m.hasVoice ? h("span", { class: "badge good" }, "voice") : null,
      ),
    ),
  );
}

async function renderLibrary(view) {
  setCrumbs("Library");
  const search = h("input", { type: "text", class: "search", placeholder: "Search map, player, team, file…" });
  const me = await loadMe();
  const share = me?.team
    ? h("input", {
        type: "checkbox",
        checked: state.config.shareUploads !== false,
        onchange: async (event) => {
          try {
            state.config = await invoke("save_config", { update: { ...state.config, shareUploads: event.target.checked } });
          } catch (error) {
            fail(error);
          }
        },
      })
    : null;
  setActions(
    share
      ? h("label", { class: "share-toggle", title: "Unticked, new uploads are private: only you (and admins) can see them" }, share, `Share uploads with ${me.team}`)
      : null,
    h("button", { class: "btn", onclick: () => { state.matches = null; render(); } }, "Refresh"),
    h("button", { class: "btn primary", onclick: async () => uploadFiles(await invoke("pick_demos")) }, "Upload demos"),
  );

  const filters = state.libraryFilters;
  const filterLabel = h("span", { class: "filter-name" });
  const filterMenu = h("div", { class: "filter-menu hidden", role: "group", "aria-label": "Library filters" });
  const filterButton = h(
    "button",
    {
      type: "button",
      class: "btn filter-button",
      title: "Filter demos by visibility and whether they are already on this PC",
      "aria-haspopup": "true",
      "aria-expanded": "false",
    },
    h("span", { class: "filter-prefix" }, "Filter:"),
    filterLabel,
    h("span", { class: "filter-chevron", "aria-hidden": "true" }, "▾"),
  );
  const filterWrap = h("div", { class: "filter-wrap" }, filterButton, filterMenu);
  const filterSummary = () =>
    filters.size
      ? ["private", "team", "local"].filter((key) => filters.has(key)).map((key) => LIBRARY_FILTER_LABELS[key]).join(" + ")
      : "All demos";

  const syncFilters = () => {
    filterLabel.textContent = filterSummary();
    for (const input of filterMenu.querySelectorAll("input[data-filter]")) {
      input.checked = filters.has(input.dataset.filter);
    }
    const all = filterMenu.querySelector(".filter-all");
    if (all) {
      all.classList.toggle("selected", !filters.size);
      all.setAttribute("aria-pressed", String(!filters.size));
      all.querySelector(".filter-check").textContent = filters.size ? "" : "✓";
    }
    draw();
  };

  const buildFilterMenu = () => {
    const matches = state.matches || [];
    const counts = { all: matches.length, private: 0, team: 0, local: 0 };
    for (const m of matches) {
      if (isPrivateDemo(m)) counts.private++;
      if (isTeamDemo(m)) counts.team++;
      if (m.cached) counts.local++;
    }
    const option = (key, label) =>
      h(
        "label",
        { class: "filter-option" },
        h("input", {
          type: "checkbox",
          "data-filter": key,
          checked: filters.has(key),
          onchange: (event) => {
            if (event.target.checked) filters.add(key);
            else filters.delete(key);
            syncFilters();
          },
        }),
        h("span", {}, label),
        h("span", { class: "filter-count" }, String(counts[key])),
      );
    filterMenu.replaceChildren(
      h(
        "button",
        {
          type: "button",
          class: `filter-all${filters.size ? "" : " selected"}`,
          "aria-pressed": filters.size ? "false" : "true",
          onclick: () => {
            filters.clear();
            syncFilters();
          },
        },
        h("span", { class: "filter-check" }, filters.size ? "" : "✓"),
        h("span", {}, "All demos"),
        h("span", { class: "filter-count" }, String(counts.all)),
      ),
      h("div", { class: "filter-sep" }),
      h("div", { class: "filter-section" }, "Visibility"),
      option("private", "Private"),
      option("team", "Team"),
      h("div", { class: "filter-section" }, "On this PC"),
      option("local", "Local"),
    );
    filterLabel.textContent = filterSummary();
  };

  const closeMenu = () => {
    filterMenu.classList.add("hidden");
    filterButton.setAttribute("aria-expanded", "false");
    document.removeEventListener("click", onDocumentClick);
    document.removeEventListener("keydown", onKeydown);
  };
  const onDocumentClick = (event) => {
    if (!filterWrap.contains(event.target)) closeMenu();
  };
  const onKeydown = (event) => {
    if (event.key === "Escape") {
      closeMenu();
      filterButton.focus();
    }
  };
  const openMenu = () => {
    buildFilterMenu();
    filterMenu.classList.remove("hidden");
    filterButton.setAttribute("aria-expanded", "true");
    document.addEventListener("click", onDocumentClick);
    document.addEventListener("keydown", onKeydown);
  };
  filterButton.addEventListener("click", () => {
    if (filterMenu.classList.contains("hidden")) openMenu();
    else closeMenu();
  });

  const list = h("div", { class: "cards" });
  const teams = me?.teams?.length ? me.teams : me?.team ? [me.team] : [];
  const sub = teams.length
    ? `Your own demos and the libraries of ${teams.length > 1 ? `your teams (${teams.join(", ")})` : teams[0]}.`
    : "Demos you uploaded to Garam.";
  filterLabel.textContent = filterSummary();
  view.append(h("h2", {}, "Your demos"), h("div", { class: "sub" }, sub), faceitBanner(), h("div", { class: "toolbar" }, filterWrap, h("div", { class: "grow" }), search), list);

  if (!state.matches) {
    list.replaceChildren(h("div", { class: "muted" }, "Loading…"));
    try {
      state.matches = await invoke("list_matches");
    } catch (error) {
      list.replaceChildren(h("div", { class: "empty" }, errorText(error)));
      if (errorText(error).startsWith("signed out")) {
        state.config = await invoke("get_config");
        renderAccount();
      }
      return;
    }
    if (!filterMenu.classList.contains("hidden")) buildFilterMenu();
  }

  function draw() {
    if (!state.matches) return;
    const q = search.value.trim().toLowerCase();
    const items = state.matches.filter(
      (m) =>
        matchesLibraryFilters(m) &&
        (!q ||
          [m.map, m.sourceName, m.title, m.owner, m.team, m.library?.name, ...(m.ctPlayers || []), ...(m.tPlayers || [])]
            .join(" ")
            .toLowerCase()
            .includes(q)),
    );
    const emptyText = q
      ? "No demo matches the search."
      : !state.matches.length
        ? "No demos yet. Upload one, or open “On this PC”."
        : filters.size
          ? "No demos match these filters."
          : "No demos.";
    list.replaceChildren(
      ...(items.length ? items.map(matchCard) : [h("div", { class: "empty" }, emptyText)]),
    );
  }
  search.addEventListener("input", draw);
  draw();
}

// ------------------------------------------------------------ local demos

async function renderLocal(view) {
  setCrumbs("On this PC");
  setActions(
    h(
      "button",
      {
        class: "btn",
        onclick: async () => {
          const folder = await invoke("pick_folder");
          if (!folder) return;
          const update = { ...state.config, localFolders: [...state.config.localFolders, folder] };
          state.config = await invoke("save_config", { update });
          render();
        },
      },
      "Add folder",
    ),
    h("button", { class: "btn", onclick: () => render() }, "Refresh"),
  );
  view.append(
    h("h2", {}, "Demos on this PC"),
    h("div", { class: "sub" }, "From CS2's replays folder and the folders you added. Upload them to Garam to get highlights, keystrokes and voice."),
    faceitBanner(),
  );
  const body = h("div", {}, h("div", { class: "muted" }, "Scanning…"));
  view.append(body);
  let demos;
  try {
    demos = await invoke("list_local_demos");
  } catch (error) {
    body.replaceChildren(h("div", { class: "empty" }, errorText(error)));
    return;
  }
  if (!demos.length) {
    body.replaceChildren(h("div", { class: "empty" }, "No .dem files found. Add a folder, or set the CS2 folder in Settings."));
    return;
  }
  const onServer = new Set((state.matches || []).map((m) => m.sourceName));
  const rows = demos.map((demo) => {
    const bar = h("div", { class: "progress hidden" }, h("div"));
    const upload = h(
      "button",
      {
        class: "btn small",
        disabled: !state.config?.signedIn,
        title: state.config?.signedIn ? "" : "Sign in first",
        onclick: async () => {
          upload.disabled = true;
          bar.classList.remove("hidden");
          state.transfers.set(demo.path, { bar });
          await uploadFiles([demo.path]);
        },
      },
      "Upload",
    );
    return h(
      "tr",
      {},
      h("td", {}, h("div", { class: "player-name" }, demo.name), h("div", { class: "dim", style: "font-size:11px" }, demo.folder), bar),
      h("td", {}, onServer.has(demo.name) ? h("span", { class: "badge good" }, "on Garam") : null),
      h("td", { class: "num" }, fmtSize(demo.size)),
      h("td", {}, fmtDate(demo.modifiedMs)),
      h(
        "td",
        { class: "actions" },
        h("button", { class: "btn small primary", onclick: () => watch({ kind: "local", path: demo.path }, { kind: "demo" }, demo.name) }, "Watch in CS2"),
        upload,
      ),
    );
  });
  body.replaceChildren(
    h(
      "table",
      { class: "list" },
      h("thead", {}, h("tr", {}, h("th", {}, "Demo"), h("th", {}, ""), h("th", { style: "text-align:right" }, "Size"), h("th", {}, "Modified"), h("th", {}, ""))),
      h("tbody", {}, rows),
    ),
  );
}

// ------------------------------------------------------------------ match

let activeRound = null;

async function renderMatch(view, id) {
  const back = h("a", { onclick: () => navigate("library") }, "Library");
  setCrumbs(back, "Loading…");
  let meta;
  let highlights = null;
  try {
    [meta, highlights] = await Promise.all([
      invoke("get_match", { id }),
      invoke("get_highlights", { id }).catch(() => null),
    ]);
  } catch (error) {
    view.append(h("div", { class: "empty" }, errorText(error)));
    return;
  }
  setCrumbs(back, mapLabel(meta.map), meta.sourceName || id);
  const server = { kind: "server", id };
  const canWatch = !!meta.hasDemo;
  await loadMe();
  setActions(
    shareButton(meta, () => render()),
    h(
      "button",
      { class: "btn primary", disabled: !canWatch, onclick: () => watch(server, { kind: "demo" }, mapLabel(meta.map)) },
      "Watch demo in CS2",
    ),
  );

  const rounds = highlights?.rounds || meta.rounds.map((r) => ({ ...r, liveTick: r.startTick }));
  const kills = highlights?.kills || [];
  const tickRate = highlights?.tickRate || meta.tickRate || 64;
  const hasSlots = meta.players.some((p) => p.slot != null);
  let ct = 0;
  let t = 0;
  for (const r of meta.rounds) {
    if (r.knifeRound) continue;
    if (r.winner === "CT") ct++;
    else if (r.winner === "T") t++;
  }

  view.append(
    ...[
    h(
      "div",
      { class: "match-head" },
      h("div", { class: "thumb", style: `background-image:url("${radarUrl(meta.map)}")` }),
      h(
        "div",
        {},
        h("h2", {}, mapLabel(meta.map), " ", meta.platform ? h("span", { class: "badge accent" }, meta.platform) : null, " ", localBadge(meta), " ", privateBadge(meta), " ", teamBadge(meta)),
        h("div", { class: "muted" }, `${fmtDate(meta.createdAtMs)} · ${meta.roundCount} rounds · ${meta.sourceName || ""}`),
      ),
      h("div", { class: "match-score" }, h("span", { class: "ct" }, ct), h("span", { class: "dim" }, " : "), h("span", { class: "t" }, t)),
    ),
    faceitBanner(),
    !canWatch
      ? h("div", { class: "banner" }, "The server does not have this match's .dem file (it was parsed before Garam kept demo files, or the server does not keep them), so it cannot be opened in CS2. Upload the .dem again to watch it in-game.")
      : null,
    !hasSlots
      ? h("div", { class: "banner" }, "This match was parsed before player slots were recorded. Highlights and following a player in CS2 need a re-upload; the whole demo still plays.")
      : null,
    ].filter(Boolean),
  );

  // Players and highlights.
  const killCount = (index) => kills.filter((k) => k.killer === index && k.victim !== index).length;
  const deathCount = (index) => kills.filter((k) => k.victim === index).length;
  const hl = (player, deaths, perspective, label) =>
    watch(server, { kind: "highlights", player, deaths, perspective, rounds: [] }, label);
  const playerRounds = (p, fromRound) =>
    watch(
      server,
      { kind: "playerRounds", player: p.index, fromRound },
      fromRound ? `${p.name}'s rounds from round ${fromRound}` : `${p.name}'s rounds`,
    );

  const voiceToggle = (p) => {
    const button = h("button", { class: "btn small voice-toggle" });
    const show = () => {
      const muted = mutedVoices(id).has(p.index);
      button.textContent = muted ? "🔇" : "🔊";
      button.classList.toggle("off", muted);
      button.title = muted
        ? `${p.name}'s voice is off. Click to hear them again.`
        : `Turn off ${p.name}'s voice when watching in CS2 and in the round player`;
    };
    button.addEventListener("click", () => {
      setVoiceMuted(id, p.index, !mutedVoices(id).has(p.index));
      show();
    });
    show();
    return button;
  };

  let selectedPlayer = meta.players[0]?.index ?? 0;
  const playerRows = (team) =>
    meta.players
      .filter((p) => p.team === team)
      // Most kills first; ties go to fewer deaths, then higher ADR.
      .map((p) => ({
        p,
        kills: p.stats?.kills ?? killCount(p.index),
        deaths: p.stats?.deaths ?? deathCount(p.index),
        adr: p.stats?.adr ?? 0,
      }))
      .sort((a, b) => b.kills - a.kills || a.deaths - b.deaths || b.adr - a.adr)
      .map(({ p }) => {
        const k = killCount(p.index);
        const d = deathCount(p.index);
        const disabled = !canWatch || p.slot == null;
        return h(
          "tr",
          {},
          h("td", {}, voiceToggle(p), h("span", { class: "player-name" }, p.name)),
          h("td", { class: "num" }, p.stats?.kills ?? k),
          h("td", { class: "num" }, p.stats?.deaths ?? d),
          h("td", { class: "num" }, p.stats?.assists ?? ""),
          h("td", { class: "num" }, p.stats ? p.stats.adr.toFixed(0) : ""),
          h(
            "td",
            { class: "actions" },
            h(
              "button",
              {
                class: "btn small",
                disabled,
                title: "Every round from their view, each until they die or the round ends",
                onclick: () => playerRounds(p, null),
              },
              "Their rounds",
            ),
            h("span", { class: "dim", style: "margin:0 6px 0 12px" }, `Kills (${k})`),
            h(
              "span",
              { class: "btn-group" },
              h("button", { class: "btn small", disabled: disabled || !k, title: "Their kills, from their own view", onclick: () => hl(p.index, false, "player", `${p.name}'s kills`) }, "Their POV"),
              h("button", { class: "btn small", disabled: disabled || !k, title: "Their kills, from the victim's view", onclick: () => hl(p.index, false, "enemy", `${p.name}'s kills (victim POV)`) }, "Enemy POV"),
            ),
            h("span", { class: "dim", style: "margin:0 6px 0 12px" }, `Deaths (${d})`),
            h(
              "span",
              { class: "btn-group" },
              h("button", { class: "btn small", disabled: disabled || !d, title: "Their deaths, from their own view", onclick: () => hl(p.index, true, "player", `${p.name}'s deaths`) }, "Their POV"),
              h("button", { class: "btn small", disabled: disabled || !d, title: "Their deaths, from the killer's view", onclick: () => hl(p.index, true, "enemy", `${p.name}'s deaths (killer POV)`) }, "Killer POV"),
            ),
          ),
        );
      });
  const table = (team, label) =>
    h(
      "table",
      { class: "list" },
      h(
        "thead",
        {},
        h(
          "tr",
          {},
          h("th", {}, h("span", { class: `team-label ${team === "CT" ? "ct" : "t"}` }, label)),
          h("th", { style: "text-align:right" }, "K"),
          h("th", { style: "text-align:right" }, "D"),
          h("th", { style: "text-align:right" }, "A"),
          h("th", { style: "text-align:right" }, "ADR"),
          h("th", { style: "text-align:right" }, "Watch in CS2"),
        ),
      ),
      h("tbody", {}, playerRows(team)),
    );
  view.append(h("h3", {}, "Players"), h("div", { class: "teams" }, table("CT", "Started CT"), table("T", "Started T")));

  // Rounds: keystrokes and voice.
  const roundPanel = h("div");
  view.append(h("h3", {}, "Rounds · keystrokes & voice"), roundPanel);

  let voicePackets = null;
  if (meta.hasVoice) {
    if (state.voiceOk == null) state.voiceOk = await voiceSupported();
    if (state.voiceOk) {
      try {
        voicePackets = parseVoice(await invoke("get_voice", { id }));
      } catch (error) {
        toast(`Voice not loaded: ${errorText(error)}`, "error");
      }
    }
  }
  const voicePlayer = voicePackets ? new VoicePlayer(voicePackets, tickRate) : null;
  const inputsCache = new Map();
  const ctx = { id, meta, rounds, tickRate, voicePackets, voicePlayer, inputsCache, server, canWatch };
  let selectedRound = rounds.find((r) => !r.knifeRound)?.number ?? 1;

  const drawRoundPanel = async () => {
    if (activeRound) activeRound.dispose();
    activeRound = await roundView(roundPanel, ctx, selectedRound, selectedPlayer, (round, player) => {
      selectedRound = round;
      selectedPlayer = player;
      drawRoundPanel();
    });
  };
  drawRoundPanel();
}

function voiceSegments(packets, from, to, gap = 32) {
  const open = new Map();
  const done = [];
  for (const p of packets) {
    if (p.tick < from || p.tick > to || p.player === 255) continue;
    const seg = open.get(p.player);
    if (seg && p.tick - seg.endTick <= gap) seg.endTick = p.tick;
    else {
      if (seg) done.push(seg);
      open.set(p.player, { player: p.player, startTick: p.tick, endTick: p.tick });
    }
  }
  done.push(...open.values());
  return done.sort((a, b) => a.startTick - b.startTick);
}

async function roundView(root, ctx, roundNumber, playerIndex, reselect) {
  const { meta, rounds, tickRate, voicePackets, voicePlayer } = ctx;
  const round = rounds.find((r) => r.number === roundNumber) || rounds[0];
  const player = meta.players.find((p) => p.index === playerIndex) || meta.players[0];
  const info = meta.rounds.find((r) => r.number === round.number);

  const chips = h(
    "div",
    { class: "rounds" },
    rounds.map((r) => {
      const w = meta.rounds.find((x) => x.number === r.number)?.winner;
      return h(
        "button",
        {
          class: `round-chip ${w === "CT" ? "ct-win" : w === "T" ? "t-win" : ""} ${r.knifeRound ? "knife" : ""} ${r.number === round.number ? "active" : ""}`,
          title: r.knifeRound ? "Knife round" : `Round ${r.number}`,
          onclick: () => reselect(r.number, player.index),
        },
        r.number,
      );
    }),
  );
  const playerSelect = h(
    "select",
    { onchange: (e) => reselect(round.number, Number(e.target.value)) },
    meta.players.map((p) => h("option", { value: p.index, selected: p.index === player.index }, `${p.name} (${p.team})`)),
  );
  const watchRound = h(
    "button",
    {
      class: "btn primary",
      disabled: !ctx.canWatch || player.slot == null,
      onclick: () =>
        watch(ctx.server, { kind: "tick", tick: round.liveTick, player: player.index }, `Round ${round.number} as ${player.name}`),
    },
    "Watch round in CS2 as this player",
  );
  const watchFromHere = h(
    "button",
    {
      class: "btn",
      disabled: !ctx.canWatch || player.slot == null || round.knifeRound,
      title: "This player's rounds from here to the end of the match, each until they die or the round ends",
      onclick: () =>
        watch(
          ctx.server,
          { kind: "playerRounds", player: player.index, fromRound: round.number },
          `${player.name}'s rounds from round ${round.number}`,
        ),
    },
    "From this round on",
  );

  const keyboard = createKeyboard();
  const canvas = h("canvas", { class: "timeline" });
  const slider = h("input", { type: "range", min: round.startTick, max: round.endTick, value: round.liveTick, step: 1 });
  const clock = h("span", { class: "clock" }, "0:00");
  const playBtn = h("button", { class: "btn" }, "▶ Play");
  const onlyPlayer = h("input", { type: "checkbox" });
  const comms = h("div", { class: "comms" });
  const status = h("div", { class: "dim", style: "font-size:11px;margin-top:6px" });

  root.replaceChildren(
    h("div", { class: "toolbar" }, chips),
    h(
      "div",
      { class: "split" },
      h(
        "div",
        { class: "panel" },
        h("div", { class: "toolbar" }, h("span", { class: "muted" }, "Player"), playerSelect, h("span", { class: "grow" }), watchFromHere, watchRound),
        h(
          "div",
          { class: "keys-row" },
          keyboard.element,
          h("div", { style: "flex:1;min-width:0" }, canvas, h("div", { class: "transport" }, playBtn, clock, slider), status),
        ),
      ),
      h(
        "div",
        { class: "panel" },
        h("div", { class: "toolbar" }, h("b", {}, "Voice comms"), h("span", { class: "grow" }), h("label", { class: "muted" }, onlyPlayer, " only this player")),
        comms,
      ),
    ),
  );

  // Keystrokes for this player (all rounds, cached).
  let inputs = ctx.inputsCache.get(player.index);
  if (!inputs) {
    try {
      inputs = await invoke("get_inputs", { id: ctx.id, player: player.index, round: null });
      ctx.inputsCache.set(player.index, inputs);
    } catch (error) {
      status.textContent = `Keystrokes unavailable: ${errorText(error)}`;
      inputs = { hasButtons: false, rounds: [] };
    }
  }
  const roundInputs = inputs.rounds.find((r) => r.number === round.number) || { changes: [], alive: [] };
  if (!inputs.hasButtons) status.textContent = "No keystrokes recorded for this match (parsed before round format v7). Re-upload the demo to get them.";

  const segments = voicePackets ? voiceSegments(voicePackets, round.startTick, round.endTick) : [];
  const playerSegments = segments.filter((s) => s.player === player.index);
  if (!voicePackets) {
    comms.replaceChildren(
      h(
        "div",
        { class: "muted", style: "padding:8px 0;line-height:1.5" },
        !meta.hasVoice
          ? "No voice for this match: none was recorded, or it was parsed before voice support (re-upload to extract it)."
          : state.voiceOk === false
            ? "This system's WebView cannot decode Opus audio."
            : "Voice could not be loaded.",
      ),
    );
  } else if (!segments.length) {
    comms.replaceChildren(h("div", { class: "muted", style: "padding:8px 0" }, "Nobody talked this round."));
  }

  let cursor = round.liveTick;
  let playing = false;
  let lastFrame = 0;
  let raf = 0;
  let seekFromCanvas = null;

  const redraw = () => {
    keyboard.set(valueAt(roundInputs.changes, cursor));
    seekFromCanvas = drawTimeline(canvas, {
      changes: roundInputs.changes,
      alive: roundInputs.alive,
      fromTick: round.startTick,
      toTick: round.endTick,
      cursorTick: cursor,
      voice: playerSegments,
    });
    slider.value = String(cursor);
    clock.textContent = (cursor < round.liveTick ? "-" : "") + fmtClock(Math.abs(cursor - round.liveTick) / tickRate);
    for (const el of comms.querySelectorAll(".comm")) {
      const s = Number(el.dataset.start);
      const e = Number(el.dataset.end);
      el.classList.toggle("speaking", playing && cursor >= s && cursor <= e + 16);
    }
  };

  const startVoice = () => {
    if (!voicePlayer) return;
    const muted = mutedVoices(ctx.id);
    const wanted = onlyPlayer.checked ? [player.index] : meta.players.map((p) => p.index);
    voicePlayer.play(cursor, round.endTick, muted.size || onlyPlayer.checked ? wanted.filter((i) => !muted.has(i)) : null).catch(() => {});
  };
  const stop = () => {
    playing = false;
    cancelAnimationFrame(raf);
    voicePlayer?.stop();
    playBtn.textContent = "▶ Play";
  };
  const frame = (now) => {
    if (!playing) return;
    const dt = lastFrame ? (now - lastFrame) / 1000 : 0;
    lastFrame = now;
    cursor = Math.min(round.endTick, cursor + dt * tickRate);
    redraw();
    if (cursor >= round.endTick) stop();
    else raf = requestAnimationFrame(frame);
  };
  const play = () => {
    if (cursor >= round.endTick) cursor = round.liveTick;
    playing = true;
    lastFrame = 0;
    playBtn.textContent = "❚❚ Pause";
    startVoice();
    raf = requestAnimationFrame(frame);
  };
  const seek = (tick) => {
    cursor = Math.max(round.startTick, Math.min(round.endTick, tick));
    if (playing) {
      voicePlayer?.stop();
      startVoice();
    }
    redraw();
  };

  playBtn.addEventListener("click", () => (playing ? stop() : play()));
  slider.addEventListener("input", () => seek(Number(slider.value)));
  canvas.addEventListener("click", (e) => seekFromCanvas && seek(seekFromCanvas(e.clientX)));
  onlyPlayer.addEventListener("change", () => playing && (voicePlayer.stop(), startVoice()));

  if (segments.length) {
    comms.replaceChildren(
      ...segments.map((s) => {
        const p = meta.players.find((x) => x.index === s.player);
        return h(
          "div",
          { class: "comm", "data-start": s.startTick, "data-end": s.endTick },
          h("span", { class: "when" }, (s.startTick < round.liveTick ? "-" : "") + fmtClock(Math.abs(s.startTick - round.liveTick) / tickRate)),
          h("span", { class: `who ${p?.team === "CT" ? "ct" : "t"}` }, p?.name || `player ${s.player}`),
          h(
            "button",
            {
              class: "btn small",
              title: "Play this message",
              onclick: () => {
                stop();
                cursor = s.startTick;
                redraw();
                voicePlayer.play(s.startTick, s.endTick + 16, [s.player]).catch(fail);
              },
            },
            "▶",
          ),
          h("button", { class: "btn small", title: "Jump the timeline here", onclick: () => seek(s.startTick) }, "⇥"),
        );
      }),
    );
  }

  const onResize = () => redraw();
  window.addEventListener("resize", onResize);
  redraw();
  if (info?.knifeRound) status.textContent = "Knife round.";

  return {
    dispose() {
      stop();
      window.removeEventListener("resize", onResize);
    },
  };
}

// --------------------------------------------------------------- settings

async function renderSettings(view) {
  setCrumbs("Settings");
  const c = state.config;
  const field = (type, key, attrs = {}) => h("input", { type, value: c[key] ?? "", ...attrs });
  const serverUrl = field("text", "serverUrl", { placeholder: "https://example.com/garam" });
  const serverConnect = field("text", "serverConnect", { placeholder: "100.89.76.55:4000 (optional)" });
  const cs2Folder = field("text", "cs2Folder", { placeholder: "Auto-detected from Steam" });
  const displayMode = h(
    "select",
    {},
    [
      ["game", "Use CS2's video settings"],
      ["fullscreen", "Fullscreen"],
      ["windowed", "Windowed"],
    ].map(([v, l]) => h("option", { value: v, selected: c.displayMode === v }, l)),
  );
  const width = field("number", "width", { style: "width:90px" });
  const height = field("number", "height", { style: "width:90px" });
  const launch = field("text", "launchOptions", { placeholder: "e.g. -high" });
  const before = field("number", "beforeSeconds", { min: 1, max: 30, style: "width:70px" });
  const after = field("number", "afterSeconds", { min: 1, max: 30, style: "width:70px" });
  const voices = h(
    "select",
    {},
    [
      ["all", "Everyone"],
      ["player", "Only the watched player"],
      ["off", "Nobody"],
    ].map(([v, l]) => h("option", { value: v, selected: c.voices === v }, l)),
  );
  const overlay = h("input", { type: "checkbox", checked: c.buttonsOverlay });
  const speedOverlay = h("input", { type: "checkbox", checked: c.speedOverlay });
  const overlayWindow = h("input", { type: "checkbox", checked: c.overlayWindow });
  let folders = [...c.localFolders];
  const folderList = h("div", { class: "folders" });
  const drawFolders = () =>
    folderList.replaceChildren(
      ...folders.map((f, i) =>
        h("div", { class: "folder" }, h("span", { title: f }, f), h("button", { class: "btn small", onclick: () => { folders.splice(i, 1); drawFolders(); } }, "Remove")),
      ),
      h("div", {}, h("button", { class: "btn small", onclick: async () => { const f = await invoke("pick_folder"); if (f) { folders.push(f); drawFolders(); } } }, "Add folder")),
    );
  drawFolders();

  const save = async () => {
    try {
      const serverChanged = serverUrl.value.trim().replace(/\/+$/, "") !== c.serverUrl;
      if (serverChanged && c.signedIn) {
        const ok = await confirmModal("Change server?", "Changing the server signs you out of the current one.", "Change server");
        if (!ok) return;
      }
      state.config = await invoke("save_config", {
        update: {
          ...c,
          serverUrl: serverUrl.value,
          serverConnect: serverConnect.value,
          cs2Folder: cs2Folder.value,
          displayMode: displayMode.value,
          width: Number(width.value) || 1920,
          height: Number(height.value) || 1080,
          launchOptions: launch.value,
          beforeSeconds: Number(before.value) || 4,
          afterSeconds: Number(after.value) || 2,
          voices: voices.value,
          buttonsOverlay: overlay.checked,
          speedOverlay: speedOverlay.checked,
          overlayWindow: overlayWindow.checked,
          localFolders: folders,
        },
      });
      if (serverChanged) state.matches = null;
      renderAccount();
      toast("Settings saved", "ok");
      refreshEnv().then(render);
    } catch (error) {
      fail(error);
    }
  };
  setActions(h("button", { class: "btn primary", onclick: save }, "Save"));

  const account = c.signedIn
    ? h(
        "div",
        { class: "row" },
        h("span", {}, "Signed in as ", h("b", {}, c.username)),
        h("button", { class: "btn small", onclick: async () => { state.config = await invoke("sign_out"); state.matches = null; state.me = undefined; renderAccount(); render(); } }, "Sign out"),
      )
    : h("div", { class: "row" }, h("span", { class: "muted" }, "Not signed in"), h("button", { class: "btn small", onclick: () => navigate("library") }, "Sign in"));

  const env = state.env;
  view.append(
    h("h2", {}, "Settings"),
    h("div", { class: "sub" }, "Server, CS2 and playback options."),
    faceitBanner(),
    h("h3", {}, "Garam server"),
    h(
      "div",
      { class: "form" },
      h("label", {}, "Server URL"),
      serverUrl,
      h("label", {}, "Direct server address (optional)"),
      serverConnect,
      h("div", { class: "hint" }, "IP:port to connect to instead of the URL's DNS. Use it when the public URL goes through a slow tunnel; the server URL's host name is still sent."),
      h("label", {}, "Account"),
      account,
    ),
    h("h3", {}, "Counter-Strike 2"),
    h(
      "div",
      { class: "form" },
      h("label", {}, "CS2 folder"),
      cs2Folder,
      h("div", { class: "hint" }, env?.cs2Folder ? `Detected: ${env.cs2Folder}` : "Not detected. Enter the folder that contains \"game\"."),
      h("label", {}, "Display"),
      displayMode,
      h("label", {}, "Resolution"),
      h("div", { class: "row" }, width, h("span", { class: "dim" }, "×"), height),
      h("div", { class: "hint" }, "Used for Fullscreen and Windowed."),
      h("label", {}, "Extra launch options"),
      launch,
      h("div", { class: "hint" }, "CS2 always starts with -insecure and -novid, so VAC is off and the playback plugin can load."),
    ),
    h("h3", {}, "Highlights and playback"),
    h(
      "div",
      { class: "form" },
      h("label", {}, "Seconds before each kill"),
      before,
      h("label", {}, "Seconds after each kill"),
      after,
      h("label", {}, "In-game voice"),
      voices,
      h("label", {}, "Keystroke (WASD) overlay"),
      h("label", { class: "row" }, overlay, h("span", { class: "muted" }, "Show the watched player's keys in CS2")),
      h("label", {}, "Speed graph"),
      h("label", { class: "row" }, speedOverlay, h("span", { class: "muted" }, "Velocity, accuracy limit, shots and tagging along the bottom of the screen")),
      h("label", {}, "Overlay window"),
      h(
        "div",
        { class: "row" },
        h("label", { class: "row" }, overlayWindow, h("span", { class: "muted" }, "Show the keystrokes, speed graph and voice in a separate Garam window instead of in CS2")),
        h("button", { class: "btn small", onclick: () => invoke("open_overlay_window").catch(fail) }, "Open window"),
      ),
      h("div", { class: "hint" }, "The window opens when you watch a demo. The playback controls stay in CS2."),
    ),
    h("h3", {}, "Demo folders"),
    h("div", { class: "sub" }, "Scanned in “On this PC”, besides CS2's replays folder."),
    folderList,
    h("h3", {}, "Playback plugin"),
    h(
      "div",
      { class: "sub", style: "line-height:1.6" },
      "Garam plays demos through CS Demo Manager's open-source (MIT) CS2 plugin. It is copied into CS2 only while the game runs from Garam, and removed when CS2 closes. ",
      env?.pluginInstalled && !env?.cs2Running ? "It is currently installed although CS2 is closed." : "",
    ),
    h(
      "div",
      { class: "row" },
      h(
        "button",
        {
          class: "btn",
          onclick: async () => {
            try {
              await invoke("remove_plugin");
              toast("Plugin removed and gameinfo.gi restored", "ok");
              refreshEnv();
            } catch (error) {
              fail(error);
            }
          },
        },
        "Remove plugin from CS2 now",
      ),
      h("span", { class: "dim", style: "margin-left:10px" }, env?.pluginBundled ? "" : "Plugin file missing from this build!"),
    ),
    h("h3", {}, "Updates"),
    h(
      "div",
      { class: "form" },
      h("label", {}, "Version"),
      h(
        "div",
        { class: "row" },
        h("span", { class: "mono" }, state.appVersion ? `Garam ${state.appVersion}` : "Garam"),
        h("button", { class: "btn small", onclick: () => checkForUpdates({ manual: true }) }, "Check for updates"),
      ),
      h(
        "div",
        { class: "hint" },
        "Garam checks github.com/dontlookgit/garam-client for a new release when it starts, then asks before installing it. After the restart it shows the commits in the update.",
      ),
    ),
  );
}

// ------------------------------------------------------------------- boot

async function boot() {
  for (const item of document.querySelectorAll(".rail-item")) {
    item.addEventListener("click", () => navigate(item.dataset.view));
  }
  state.config = await invoke("get_config");
  state.appVersion = (await invoke("app_info").catch(() => null))?.version || null;
  renderAccount();
  renderEnv();
  await refreshEnv();
  render();
  setInterval(refreshEnv, 5000);

  const progressToasts = new Map();
  const onProgress = (prefix) => ({ key, done, total }) => {
    const pct = total ? Math.round((done / total) * 100) : 0;
    const transfer = state.transfers.get(key);
    if (transfer?.bar) transfer.bar.firstChild.style.width = `${pct}%`;
    let el = progressToasts.get(key);
    if (!el) {
      el = toast("", "", 0);
      progressToasts.set(key, el);
    }
    el.textContent = `${prefix} ${pct}% (${fmtSize(done)} of ${fmtSize(total)})${prefix === "Uploading" && pct === 100 ? ", parsing on the server…" : ""}`;
    if (done >= total) {
      setTimeout(() => {
        el.remove();
        progressToasts.delete(key);
      }, prefix === "Uploading" ? 4000 : 800);
    }
  };
  listen("upload-progress", onProgress("Uploading"));
  listen("download-progress", onProgress("Downloading demo"));
  listen("game-exited", () => {
    toast("CS2 closed. The playback plugin was removed.", "ok");
    refreshEnv();
  });

  // Show the changelog of an update that just installed, then check whether
  // another release appeared (or check right away on a normal start).
  showInstalledChangelog()
    .catch(() => {})
    .then(() => checkForUpdates());
}

boot().catch(fail);
