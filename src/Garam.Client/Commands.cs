// The commands the UI in ../ui calls through window.garam.invoke(name, args).

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace Garam.Client;

public sealed record LocalDemo(string Path, string Name, string Folder, long Size, long ModifiedMs);

public sealed class Commands(App app, PluginLink link)
{
    private readonly object gate = new();
    private Config config = Config.Load();
    private string? gameCs2Dir; // set while a CS2 started by the client is running
    private AvailableUpdate? update;

    private Config Snapshot()
    {
        lock (gate) return config.Clone();
    }

    /// <summary>Changes the config under the lock and saves it.</summary>
    private T Update<T>(Func<Config, T> change)
    {
        lock (gate)
        {
            var result = change(config);
            config.Save();
            return result;
        }
    }

    private bool GameRunningFromClient
    {
        get { lock (gate) return gameCs2Dir is not null; }
    }

    private ServerApi Api()
    {
        var current = Snapshot();
        if (current.Token is null) throw new AppException("sign in to your Garam server first");
        return new ServerApi(current.ServerUrl, current.Token, current.ServerConnect);
    }

    private static string ValidId(string? id) =>
        id is { Length: > 0 and <= 64 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            ? id
            : throw new AppException("invalid match id");

    /// <summary>A previous run may have crashed while CS2 was open.</summary>
    public void CleanUpAfterCrash()
    {
        if (Cs2.Cs2Running()) return;
        if (Cs2.Cs2Dir(Snapshot()) is { } cs2 && Cs2.PluginInstalled(cs2))
        {
            try { Cs2.UninstallPlugin(cs2); } catch { }
        }
    }

    public Task<object?> Invoke(string command, JsonObject args) => command switch
    {
        "get_config" => Done(Snapshot().Public()),
        "save_config" => Done(SaveConfig(Arg<PublicConfig>(args, "update"))),
        "sign_in" => Boxed(SignIn(Str(args, "serverUrl"), Str(args, "username"), Str(args, "password"))),
        "sign_out" => Boxed(SignOut()),
        "me" => Boxed(Api().GetJson("/api/client/v1/me")),
        "list_matches" => Boxed(ListMatches()),
        "get_match" => Boxed(GetMatch(ValidId(J.Str(args, "id")))),
        "get_highlights" => Boxed(Api().GetJson($"/api/client/v1/matches/{ValidId(J.Str(args, "id"))}/highlights")),
        "get_inputs" => Boxed(GetInputs(ValidId(J.Str(args, "id")), J.Long(args, "player") ?? 0, J.Long(args, "round"))),
        // Raw voice file; the UI decodes the Opus frames with WebCodecs.
        "get_voice" => Boxed(Api().GetBytes($"/api/client/v1/matches/{ValidId(J.Str(args, "id"))}/voice")),
        "get_voice_segments" => Boxed(Api().GetJson($"/api/client/v1/matches/{ValidId(J.Str(args, "id"))}/voice/segments")),
        "list_local_demos" => Boxed(Task.Run(() => ListLocalDemos(Snapshot()))),
        "pick_folder" => Done(PickFolder()),
        "pick_demos" => Done(PickDemos()),
        "upload_demo" => Boxed(UploadDemo(Str(args, "path"), J.Bool(args, "share"))),
        "set_match_shared" => Boxed(Api().SetMatchShared(ValidId(J.Str(args, "id")), J.Bool(args, "shared") ?? false)),
        "environment" => Boxed(Environment()),
        // The UI asks the user before calling this.
        "close_cs2" => Done(Cs2.KillCs2()),
        "remove_plugin" => Done(RemovePlugin()),
        "watch" => Boxed(Watch(args["source"], WatchMode.Parse(args["mode"]), MutedPlayers(args["muted"]))),
        "open_cache_folder" => Done(OpenCacheFolder()),
        "open_overlay_window" => Run(() => app.ShowOverlayWindow(focus: true)),
        // The overlay state the plugin sent last, for a window that just opened.
        "overlay_state" => Done(link.Overlay),
        "app_info" => Done(new { version = AppInfo.Version }),
        "check_for_update" => Boxed(CheckForUpdate(J.Bool(args, "manual") ?? false)),
        "install_update" => Boxed(InstallUpdate()),
        "take_pending_changelog" => Done(TakePendingChangelog()),
        _ => throw new AppException($"unknown command {command}"),
    };

    private static Task<object?> Done(object? value) => Task.FromResult(value);

    private static Task<object?> Run(Action action)
    {
        action();
        return Task.FromResult<object?>(null);
    }

    private static async Task<object?> Boxed<T>(Task<T> task) => await task;

    private static async Task<object?> Boxed(Task task)
    {
        await task;
        return null;
    }

    private static string Str(JsonObject args, string key) => J.Str(args, key) ?? throw new AppException($"missing argument {key}");

    private static T Arg<T>(JsonObject args, string key) =>
        args[key].Deserialize<T>(Json.Web) ?? throw new AppException($"missing argument {key}");

    // ---- Settings and account -------------------------------------------------

    private PublicConfig SaveConfig(PublicConfig update)
    {
        var connect = update.ServerConnect.Trim();
        if (connect.Length > 0 && !Config.TryParseSocketAddress(connect, out _))
            throw new AppException("the direct address must be an IP and port, e.g. 100.89.76.55:4000");
        return Update(c =>
        {
            c.Apply(update);
            return c.Public();
        });
    }

    private async Task<PublicConfig> SignIn(string serverUrl, string username, string password)
    {
        serverUrl = Config.NormalizeServerUrl(serverUrl);
        // Signing in goes through the public address; the optional direct route only takes
        // effect once the URL is saved and matches the current server.
        var api = new ServerApi(serverUrl, null, null);
        JsonNode? info;
        try
        {
            info = await api.Info();
        }
        catch (AppException error)
        {
            throw new AppException($"could not reach a Garam server at {serverUrl}: {error.Message}", error);
        }
        if (J.Str(info, "server") != "garam") throw new AppException("that URL is not a Garam server with the client API");
        var label = System.Environment.GetEnvironmentVariable("COMPUTERNAME") ?? "Garam client";
        var response = await api.SignIn(username.Trim(), password, $"Garam client ({label})");
        var token = J.Str(response, "token") ?? throw new AppException("the server did not return a token");
        return Update(c =>
        {
            if (c.ServerUrl != serverUrl) c.ServerConnect = "";
            c.ServerUrl = serverUrl;
            c.Token = token;
            c.Username = J.Str(response, "username");
            return c.Public();
        });
    }

    private async Task<PublicConfig> SignOut()
    {
        try
        {
            // Best effort: a dead server should not keep the client signed in.
            await Api().SignOut();
        }
        catch (Exception) { }
        return Update(c =>
        {
            c.Token = null;
            c.Username = null;
            return c.Public();
        });
    }

    // ---- Server data ----------------------------------------------------------

    private async Task<JsonNode?> ListMatches()
    {
        var matches = await Api().GetJson("/api/client/v1/matches");
        if (matches is JsonArray list)
            foreach (var match in list) MarkCached(match);
        return matches;
    }

    private async Task<JsonNode?> GetMatch(string id)
    {
        var meta = await Api().GetJson($"/api/client/v1/matches/{id}");
        MarkCached(meta);
        return meta;
    }

    private static string CachedDemo(string id) => Path.Combine(Config.DemoCacheDir, $"{id}.dem");

    /// <summary>Sets cached on a match: whether its demo is already in the demo cache, so watching it needs no download.</summary>
    private static void MarkCached(JsonNode? meta)
    {
        if (meta is not JsonObject obj) return;
        var id = J.Str(obj, "id");
        obj["cached"] = id is not null && id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
                        && File.Exists(CachedDemo(id));
    }

    private Task<JsonNode?> GetInputs(string id, long player, long? round) =>
        Api().GetJson($"/api/client/v1/matches/{id}/inputs?player={(byte)player}{(round is { } r ? $"&round={r}" : "")}");

    // ---- Local demos and upload ---------------------------------------------

    private static void ScanFolder(string folder, List<LocalDemo> output)
    {
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(folder, "*.dem"); }
        catch { return; }
        try
        {
            foreach (var path in files)
            {
                if (!path.EndsWith(".dem", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var info = new FileInfo(path);
                    output.Add(new LocalDemo(path, info.Name, folder, info.Length,
                        new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds()));
                }
                catch { }
            }
        }
        catch { }
    }

    private static List<LocalDemo> ListLocalDemos(Config current)
    {
        var folders = new List<string>();
        if (Cs2.Cs2Dir(current) is { } cs2) folders.Add(Cs2.ReplaysDir(cs2));
        folders.AddRange(current.LocalFolders);
        var demos = new List<LocalDemo>();
        foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ScanFolder(folder, demos);
            // CS2 keeps demos in subfolders such as replays\personal and replays\pro, so look one level down too.
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(folder)) ScanFolder(sub, demos);
            }
            catch { }
        }
        return demos.OrderByDescending(d => d.ModifiedMs).ToList();
    }

    private string? PickFolder()
    {
        var dialog = new OpenFolderDialog { Title = "Add a demo folder" };
        return dialog.ShowDialog(app.MainWindow) == true ? dialog.FolderName : null;
    }

    private string[] PickDemos()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose demos to upload",
            Filter = "CS2 demo (*.dem)|*.dem",
            Multiselect = true,
        };
        return dialog.ShowDialog(app.MainWindow) == true ? dialog.FileNames : [];
    }

    private Progress ProgressEmitter(string eventName, string key)
    {
        var last = Stopwatch.StartNew();
        var progressGate = new object();
        return (done, total) =>
        {
            // At most ~10 updates a second, plus the final one.
            lock (progressGate)
            {
                if ((total == 0 || done < total) && last.ElapsedMilliseconds < 100) return;
                last.Restart();
            }
            app.Emit(eventName, new { key, done, total });
        };
    }

    private async Task<JsonNode?> UploadDemo(string path, bool? share)
    {
        if (!path.EndsWith(".dem", StringComparison.OrdinalIgnoreCase)) throw new AppException("only .dem files can be uploaded");
        var api = Api();
        var meta = await api.Upload(path, share ?? Snapshot().ShareUploads, ProgressEmitter("upload-progress", path));
        // The server keeps the uploaded bytes as they are, so the local file is the match's
        // demo: put it in the cache so watching it needs no download. A duplicate has the same
        // bytes as the existing match (same SHA-256).
        var id = J.Str(meta, "id") ?? J.Str(meta, "duplicateOf");
        if (id is not null)
        {
            try
            {
                await CacheUploadedDemo(path, ValidId(id));
            }
            catch (Exception error)
            {
                Debug.WriteLine($"uploaded demo not cached: {error.Message}");
            }
        }
        return meta;
    }

    /// <summary>
    /// Copies an uploaded demo into the cache as {id}.dem, via a .part file so an interrupted
    /// copy never looks like a complete demo.
    /// </summary>
    private static async Task CacheUploadedDemo(string file, string id)
    {
        var target = CachedDemo(id);
        if (File.Exists(target)) return;
        Directory.CreateDirectory(Config.DemoCacheDir);
        var part = target + ".part";
        try
        {
            await using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);
            await using var copy = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
            await source.CopyToAsync(copy);
        }
        catch
        {
            ServerApi.TryDelete(part);
            throw;
        }
        File.Move(part, target, overwrite: true);
    }

    // ---- CS2 --------------------------------------------------------------------

    private static string PluginDll => Path.Combine(AppContext.BaseDirectory, "cs2", "server.dll");

    private async Task<Cs2Environment> Environment()
    {
        var current = Snapshot();
        var connected = link.Connected;
        var ours = GameRunningFromClient;
        return await Task.Run(() =>
        {
            var cs2 = Cs2.Cs2Dir(current);
            return new Cs2Environment(
                SteamRunning: Cs2.SteamRunning(),
                Cs2Folder: cs2,
                Cs2Running: Cs2.Cs2Running(),
                FaceitProcesses: Cs2.FaceitProcesses(),
                PluginInstalled: cs2 is not null && Cs2.PluginInstalled(cs2),
                PluginConnected: connected,
                PluginBundled: File.Exists(PluginDll),
                GameRunningFromClient: ours);
        });
    }

    /// <summary>Removes the plugin and restores gameinfo.gi, e.g. after a crash left them.</summary>
    private object? RemovePlugin()
    {
        if (Cs2.Cs2Running()) throw new AppException("close CS2 first");
        var cs2 = Cs2.Cs2Dir(Snapshot()) ?? throw new AppException("CS2 not found");
        Cs2.UninstallPlugin(cs2);
        return null;
    }

    /// <summary>Player indexes (as in the match's player list) whose voice the user turned off.</summary>
    private static List<long> MutedPlayers(JsonNode? node) =>
        node is JsonArray list ? list.Select(J.Long).OfType<long>().ToList() : [];

    private async Task<string> Watch(JsonNode? source, WatchMode mode, List<long> muted)
    {
        // Checked before any download so the user learns about it right away; checked again
        // right before the game starts.
        Cs2.EnsureNoFaceit();
        var current = Snapshot();
        var cs2Dir = Cs2.Cs2Dir(current)
                     ?? throw new AppException("CS2 was not found. Set its folder in Settings (the folder that contains \"game\").");

        string demo;
        JsonNode? highlights = null;
        switch (J.Str(source, "kind"))
        {
            case "local":
                demo = J.Str(source, "path") ?? "";
                if (!File.Exists(demo)) throw new AppException("the demo file no longer exists");
                break;
            case "server":
                var id = ValidId(J.Str(source, "id"));
                var api = Api();
                if (mode is not WatchMode.Demo) highlights = await api.GetJson($"/api/client/v1/matches/{id}/highlights");
                // The whole demo needs the player slots only to mute someone; without them it still plays.
                else if (muted.Count > 0)
                {
                    try { highlights = await api.GetJson($"/api/client/v1/matches/{id}/highlights"); }
                    catch (Exception) { }
                }
                demo = CachedDemo(id);
                if (!File.Exists(demo)) await api.DownloadDemo(id, demo, ProgressEmitter("download-progress", id));
                break;
            default:
                throw new AppException("unknown demo source");
        }

        var options = new PlaybackOptions(
            TickRate: J.Long(highlights, "tickRate") ?? 64,
            BeforeSeconds: current.BeforeSeconds,
            AfterSeconds: current.AfterSeconds,
            Voices: PlaybackOptions.ParseVoices(current.Voices),
            ButtonsOverlay: current.ButtonsOverlay,
            SpeedOverlay: current.SpeedOverlay,
            OverlayWindow: current.OverlayWindow,
            MutedPlayers: muted);
        var actionsPath = Playback.Build(mode, highlights, options).Write(demo);
        if (current.OverlayWindow) app.ShowOverlayWindow(focus: false);
        var demoArg = demo.Replace('\\', '/');

        if (GameRunningFromClient && link.Connected)
        {
            try
            {
                Cs2.EnsureNoFaceit();
                await link.PlayDemo(demoArg);
            }
            finally
            {
                // The plugin has read the action file once it answered.
                ServerApi.TryDelete(actionsPath);
            }
            return "playing in the running CS2";
        }
        if (Cs2.Cs2Running())
        {
            ServerApi.TryDelete(actionsPath);
            throw new AppException("CS2_RUNNING");
        }

        var args = Cs2.LaunchArgs(current, demo);
        await Task.Run(() =>
        {
            Cs2.InstallPlugin(cs2Dir, PluginDll);
            Process game;
            try
            {
                game = Cs2.Spawn(cs2Dir, args, link.Port);
            }
            catch
            {
                try { Cs2.UninstallPlugin(cs2Dir); } catch { }
                ServerApi.TryDelete(actionsPath);
                throw;
            }
            lock (gate) gameCs2Dir = cs2Dir;
            _ = WatchGameExit(game, actionsPath);
        });
        return "CS2 is starting";
    }

    private async Task WatchGameExit(Process game, string actionsPath)
    {
        using (game) await game.WaitForExitAsync();
        // Give CS2 a moment to release the plugin DLL before removing it.
        await Task.Delay(1500);
        string? cs2;
        lock (gate)
        {
            cs2 = gameCs2Dir;
            gameCs2Dir = null;
        }
        if (cs2 is not null)
        {
            try
            {
                Cs2.UninstallPlugin(cs2);
            }
            catch (Exception error)
            {
                Debug.WriteLine($"plugin cleanup failed: {error.Message}");
            }
        }
        ServerApi.TryDelete(actionsPath);
        app.Emit("game-exited", null);
    }

    private static string OpenCacheFolder()
    {
        Directory.CreateDirectory(Config.DemoCacheDir);
        return Config.DemoCacheDir;
    }

    // ---- Updates ----------------------------------------------------------------

    /// <summary>Asks GitHub for the latest release and remembers it for install_update.</summary>
    private async Task<UpdateInfo?> CheckForUpdate(bool manual)
    {
#if DEBUG
        // A debug build should not offer to replace the installed app every time it starts;
        // the Settings button still checks on demand.
        if (!manual) return null;
#endif
        var found = await Updater.Check(AppInfo.SemVer);
        lock (gate) update = found;
        return found?.Info;
    }

    /// <summary>
    /// Downloads the checked update, remembers its changelog and starts the installer. The
    /// installer closes this process and starts the new version.
    /// </summary>
    private async Task InstallUpdate()
    {
        AvailableUpdate checkedUpdate;
        lock (gate) checkedUpdate = update ?? throw new AppException("no update has been checked yet");
        var installer = await Updater.Download(checkedUpdate, (done, total) => app.Emit("update-progress", new { done, total }));
        Update(c => c.PendingUpdate = checkedUpdate.Pending());
        Updater.LaunchInstaller(installer);
        // Let the UI show "Installing…" before the installer closes the window.
        _ = Task.Delay(900).ContinueWith(_ => app.Quit());
    }

    /// <summary>The changelog of the update that produced this build, if any.</summary>
    private PendingUpdate? TakePendingChangelog()
    {
        var pending = Update(c =>
        {
            var taken = c.PendingUpdate;
            c.PendingUpdate = null;
            return taken;
        });
        // Only show it when the install actually ran: an update that failed to replace the
        // old build should not show a changelog for a version the user is not running.
        return pending is not null && pending.Version == AppInfo.SemVer.ToString() ? pending : null;
    }
}
