# Third-party components

## CS Demo Manager CS2 server plugin

`src-tauri/resources/cs2/server.dll` is the prebuilt CS2 server plugin from
CS Demo Manager (<https://github.com/akiver/cs-demo-manager>,
`static/cs2/server.dll`), used to drive demo playback in CS2. Its source is
in `cs2-server-plugin/` of that repository. The bundled DLL is built from
that source with two additions, the in-game speed graph and the overlay
window mode; the change and how to rebuild it are in `cs2-plugin/` of this
repository.

Licence: MIT, copyright (c) 2014-present AkiVer. The full licence text ships
with the app as `resources/cs2/LICENSE-cs-demo-manager.txt`.

The client's `<demo>.dem.json` action format, highlight pacing and plugin
install steps follow CS Demo Manager's
`src/node/counter-strike/` code.

When CS2 updates break the plugin, apply `cs2-plugin/garam-plugin.patch` to
a newer CS Demo Manager checkout and rebuild, or use the DLL from a CS Demo
Manager release (it keeps versioned copies such as `server_14196.dll` for
older game builds), which plays demos the same way without the speed graph
and the overlay window.
