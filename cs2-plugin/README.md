# CS2 plugin changes

`src-tauri/resources/cs2/server.dll` is CS Demo Manager's CS2 server plugin
with two additions: the in-game speed graph (`csdm_speed_overlay`,
`csdm_speed_overlay_pos`) and the overlay window mode (`csdm_overlay_window`),
which sends the keystroke, speed and voice overlays to the client instead of
drawing them over the game. `garam-plugin.patch` is that change against
<https://github.com/akiver/cs-demo-manager> commit
`51c92eca5ced16ac802821ab53f442d3c1814d14`.

To rebuild the DLL (Windows, Visual Studio 2026 or its Build Tools with the
C++ workload):

```powershell
git clone https://github.com/akiver/cs-demo-manager cs2-plugin
cd cs2-plugin
git checkout <commit above>
git submodule update --init --recursive cs2-server-plugin
git apply ..\garam-plugin.patch
powershell -ExecutionPolicy Bypass -File cs2-server-plugin\build.ps1
# static\cs2\server.dll -> client src-tauri\resources\cs2\server.dll
```

`build.ps1` only finds a full Visual Studio; with the Build Tools alone, run
the MSBuild that `vswhere -products * -latest` reports on
`cs2-server-plugin\cs2-server-plugin.sln` with
`-p:Configuration=Release -p:Platform=x64`.
