# Garam client

Desktop client for the Garam demo site. It runs on your PC, lists the demos
you and your team uploaded to Garam, uploads new ones (the site parses them),
and plays demos inside CS2, including player highlights from your own or the
enemy's view, in-game voice and a WASD/keystroke overlay.

Built with C# / .NET and WPF: the window is a WebView2 page (`ui/`, plain
HTML/CSS/JS with the site's colours and layout), and everything that touches
the network, the disk or CS2 is in C# (`src/Garam.Client`). The pages call it
through `window.garam.invoke(command, args)` and `window.garam.listen(event, fn)`.

## What it does

| Area | Details |
|---|---|
| **Sign in** | Exchanges your Garam username/password for a device token (`POST /api/client/v1/token`). The password is not stored; the token is kept in `%APPDATA%\Garam\config.json`. Sign out revokes it on the server. |
| **Library** | Your own library and the libraries of every team you belong to (garam-web 0.8 keeps a library per account and per team), with lineups, score and whether the demo can be opened in CS2 and has voice. The filter menu can show **All demos**, **Private**, **Team**, or demos already **Local** on this PC; visibility filters combine, and Local narrows the result. Private demos show a **private** badge, team demos a badge with the team's name (`+N` when a personal demo is shared with more than one team). On a personal demo you uploaded, **Share with team** / **Make private** changes who can see it (needs garam-web 0.7.0); demos uploaded straight into a team library are managed on the website. |
| **Upload** | “Upload demos” (file picker) or **On this PC → Upload**. Streams the `.dem` to `POST /matches`; the site parses it and stores it in your library. **Share uploads with &lt;team&gt;** in the library toolbar picks whether new uploads go to your team or stay private. A file that is already on Garam is not stored twice: the client links to the existing match (garam-web 0.7.0). |
| **On this PC** | `.dem` files in CS2's `game\csgo\replays` folder and any folders you add. Watch them directly in CS2 or upload them. |
| **Watch in CS2** | Downloads the demo from the site (cached in `%LOCALAPPDATA%\Garam Demos`), then starts `cs2.exe -insecure -novid +playdemo …`. |
| **Highlights** | Per player: their kills or their deaths, seen from **their POV** or the **enemy's POV** (the victim for kills, the killer for deaths). Same pacing as CS Demo Manager: jump a few seconds before each kill, skip long gaps, stop after the last one. |
| **Their rounds** | Plays a player's match round after round from their POV: each round from just before freeze time ends until a couple of seconds after they die (or after the round ends if they survive), then straight on to the next. Knife rounds are skipped. "From this round on" in a round's panel starts at that round. |
| **Round as a player** | Jumps to a round's freeze-time end and locks the camera to the chosen player. |
| **In-game voice** | Sets `tv_listen_voice_indices[_h]` so you hear everyone, only the watched player, or nobody (Settings). |
| **WASD in-game** | Turns on the plugin's keystroke overlay (`csdm_buttons_overlay`), which shows the spectated player's recorded keys. |
| **Speed graph in-game** | A panel above the playback controls (`csdm_speed_overlay`): the spectated player's speed over the last 4 seconds, a dotted line at their weapon's accuracy limit (34% of its max speed, scoped speeds for snipers and the AUG/SG 553), a dot per shot (green accurate, red moving) and a red TAGGED tag with how much a hit slowed them. Turn it off in Settings. |
| **Overlay window** | With "Overlay window" on in Settings, the keystrokes, speed graph and voice indicator are drawn in a separate Garam window instead of over the game (`csdm_overlay_window`): the plugin sends their state to the client about 30 times a second. The playback controls stay in CS2. |
| **Keystrokes & voice in the client** | Match page → Rounds: a timeline of the player's W/A/S/D, jump, crouch, walk and fire presses parsed by the site, a live keyboard, and the round's voice comms (decoded with WebCodecs), played in sync. |
| **FACEIT guard** | Refuses to start CS2, or send a demo to a running CS2, while any `FACEIT*.exe` process (FACEIT client / anti-cheat service) is running, and shows a red banner. |
| **Updates** | At startup, asks the GitHub releases API for a newer version, shows the commits since the running version and offers to install the NSIS setup. The installer runs passively, restarts Garam, and the new build shows the update's changelog once. A manual check is in Settings → Updates. |

## How CS2 playback works

This follows CS Demo Manager's approach
(<https://github.com/akiver/cs-demo-manager>):

1. The client copies CS Demo Manager's CS2 server plugin
   (`resources/cs2/server.dll`, MIT licence; a build with the
   speed graph and the overlay window added, see `cs2-plugin/`) to
   `<CS2>\game\csgo\csdm\bin\server.dll` and adds `Game csgo/csdm` to
   `gameinfo.gi`, keeping `gameinfo.gi.backup`.
2. It writes `<demo>.dem.json`: a list of `{tick, cmd}` actions
   (`demo_gototick`, `spec_mode 1`, `spec_player <slot+1>`, voice and overlay
   convars, `disconnect` at the end) that the plugin runs as the demo reaches
   each tick.
3. It starts `cs2.exe -insecure` with `CSDM_WS_PORT` pointing at the client's
   local WebSocket server (ports 4581–4599, so it does not clash with CS Demo
   Manager on 4574). While that CS2 stays open, the next demo is sent to it
   over the socket instead of restarting the game.
4. The plugin itself restores `gameinfo.gi` from the backup as soon as it has
   loaded (a few seconds after launch), so a crash cannot leave it patched.
   When CS2 exits, the client removes the plugin folder (and restores
   `gameinfo.gi` if it is still patched), so normal (VAC-secured) CS2
   sessions run unmodified. The client also cleans up
   a leftover plugin at startup if it crashed while CS2 was open.

`-insecure` disables VAC for that CS2 session; you cannot join secured servers
from it, which is fine for watching demos. If CS2 is already open without the
plugin, the client asks before closing it.

The plugin's `spec_player` takes the player's controller entity index
(`slot + 1`), so highlights and following a player need the server to have
recorded player slots: re-upload matches parsed before this version.

## Requirements

- Windows 10/11 with the WebView2 runtime (included with Windows 11).
- Steam running and CS2 installed (found from Steam's registry and
  `libraryfolders.vdf`, or set the folder in Settings).
- A Garam server with the client API: garam-web 0.6.0 or newer
  (`/api/client/v1`); 0.8.0 (the Rails version with per-account and per-team
  libraries) is supported.

If the public server address goes through a slow tunnel, set
**Settings → Direct server address** to the server's `ip:port` on your LAN or
VPN. The client connects there while still sending the configured URL's host
name, which also keeps large demo uploads and downloads off the tunnel.

## Build and run

The .NET 11 SDK is enough; no Node is needed because the UI is plain files.

```powershell
dotnet run --project src\Garam.Client     # debug build, opens the window
dotnet test                                # unit tests (actions file, gameinfo patching, Steam libraries, updater)
dotnet publish src\Garam.Client -c Release -o publish
```

A debug build serves the pages straight from the repository's `ui\` folder, so
a UI change only needs a reload (F5, or right-click → Refresh; DevTools are on
in debug builds). `publish\` is a self-contained build that does not need .NET
installed:

```
publish\
  Garam.exe, *.dll           (the app and the .NET runtime)
  ui\                        (the pages)
  cs2\server.dll             (from resources\cs2)
  cs2\LICENSE-cs-demo-manager.txt
  THIRD_PARTY.md
```

Zip that folder for a portable build. For the installer, install
[NSIS 3](https://nsis.sourceforge.io) and run `makensis installer\garam.nsi`
after publishing; it writes `dist\Garam_<version>_x64-setup.exe`, a per-user
installer that installs into `%LOCALAPPDATA%\Garam` like the earlier Tauri
builds did, so it replaces them in place.

## Releases and updates

The client updates from
<https://github.com/dontlookgit/garam-client/releases>. On every start it calls
`/repos/dontlookgit/garam-client/releases/latest`, compares the tag with the
app version, and fetches `/compare/v<old>...v<new>` for the commit list. If the
user accepts, it downloads the release's `*-setup.exe`, checks GitHub's SHA-256
digest (or the release's `SHA256SUMS`), runs it as a passive NSIS installer
(`/P /R`), and exits so the installer can replace it and restart Garam.

The changelog is saved in `%APPDATA%\Garam\config.json` before the installer
starts; the restarted build shows it once and removes it. Unauthenticated
GitHub API calls are rate-limited, so a failed check is silent (the manual
check in Settings shows the error). Debug builds (`dotnet run`) only check when
you press **Check for updates**, so starting one does not offer to replace
your installed copy.

To publish a version, keep these in sync and upload the setup to a GitHub
release whose tag is `v<version>`:

- `src/Garam.Client/Garam.Client.csproj` → `<Version>`
- `installer/garam.nsi` → `VERSION`
- the release's `Garam_<version>_x64-setup.exe` (or any `*setup.exe`) and,
  optionally, `SHA256SUMS`; GitHub also records a SHA-256 digest for uploaded
  assets, which the client prefers.

Portable users are moved to the per-user installer the first time they accept
an update; that is the only build the updater runs.

## Files

| Path | What it is |
|---|---|
| `src/Garam.Client/App.cs` | Startup, windows, events to the pages |
| `src/Garam.Client/WebWindow.cs` | WebView2 window and the `window.garam` bridge |
| `src/Garam.Client/Commands.cs` | The commands the UI calls |
| `src/Garam.Client/ServerApi.cs` | Garam server client (token, upload/download streaming) |
| `src/Garam.Client/Cs2.cs` | CS2/Steam detection, FACEIT check, plugin install, launch |
| `src/Garam.Client/Playback.cs` | `<demo>.dem.json` actions, highlights logic |
| `src/Garam.Client/PluginLink.cs` | WebSocket server the CS2 plugin connects to |
| `src/Garam.Client/Config.cs` | Settings in `%APPDATA%\Garam\config.json` |
| `src/Garam.Client/Updater.cs` | GitHub release check, installer download/checksum and launch |
| `tests/Garam.Client.Tests` | Unit tests |
| `ui/` | The window: `app.js` (views), `keys.js` (keystrokes), `voice.js` (Opus voice) |
| `resources/cs2/` | The bundled CS2 plugin and its licence |
| `installer/garam.nsi` | NSIS installer script |
| `THIRD_PARTY.md` | Licence of the bundled CS Demo Manager plugin |
