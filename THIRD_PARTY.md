# Third-party components

## CS Demo Manager CS2 server plugin

`src-tauri/resources/cs2/server.dll` is the prebuilt CS2 server plugin from
CS Demo Manager (<https://github.com/akiver/cs-demo-manager>,
`static/cs2/server.dll`), used unmodified to drive demo playback in CS2. Its
source is in `cs2-server-plugin/` of that repository.

Licence: MIT, copyright (c) 2014-present AkiVer. The full licence text ships
with the app as `resources/cs2/LICENSE-cs-demo-manager.txt`.

The client's `<demo>.dem.json` action format, highlight pacing and plugin
install steps follow CS Demo Manager's
`src/node/counter-strike/` code.

When CS2 updates break the plugin, replace `server.dll` with the newer one
from a CS Demo Manager release (it keeps versioned copies such as
`server_14196.dll` for older game builds).
