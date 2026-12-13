// Finding, guarding and launching CS2, and installing the playback plugin.
//
// The playback plugin is CS Demo Manager's CS2 server plugin (MIT, see
// resources/cs2/LICENSE-cs-demo-manager.txt). Like CS Demo Manager, the client copies it into
// game\csgo\csdm\bin\server.dll, adds csgo/csdm to gameinfo.gi (keeping a .backup), starts
// cs2.exe -insecure and undoes both when the game exits. The plugin reads <demo>.dem.json
// action files and connects back to the client's WebSocket server (CSDM_WS_PORT).

using System.Diagnostics;
using Microsoft.Win32;

namespace Garam.Client;

public sealed record Cs2Environment(
    bool SteamRunning,
    string? Cs2Folder,
    bool Cs2Running,
    IReadOnlyList<string> FaceitProcesses,
    bool PluginInstalled,
    bool PluginConnected,
    bool PluginBundled,
    bool GameRunningFromClient);

public static class Cs2
{
    private const string Cs2AppId = "730";
    private const string Cs2DirName = "Counter-Strike Global Offensive";
    private const string PluginDirName = "csdm";
    internal const string GameinfoPluginLine = "Game\tcsgo/csdm";

    // ---- Processes ----------------------------------------------------------

    private static List<string> ProcessNames()
    {
        var processes = Process.GetProcesses();
        try
        {
            return processes.Select(p => p.ProcessName + ".exe").ToList();
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    /// <summary>
    /// Running FACEIT anti-cheat/client processes (FACEIT.exe, FACEITService.exe, …). CS2 must
    /// not be started with -insecure next to them: FACEIT's anti-cheat treats a
    /// modified/insecure game as a violation.
    /// </summary>
    public static List<string> FaceitProcesses() =>
        ProcessNames()
            .Where(name => name.StartsWith("faceit", StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();

    public static void EnsureNoFaceit()
    {
        var running = FaceitProcesses();
        if (running.Count > 0)
            throw new AppException(
                $"FACEIT is running ({string.Join(", ", running)}). Close the FACEIT client and anti-cheat completely before " +
                "watching demos: starting CS2 with -insecure while FACEIT's anti-cheat is running can get your account flagged.");
    }

    public static bool SteamRunning() => ProcessNames().Any(n => n.Equals("steam.exe", StringComparison.OrdinalIgnoreCase));

    public static bool Cs2Running() => ProcessNames().Any(n => n.Equals("cs2.exe", StringComparison.OrdinalIgnoreCase));

    /// <summary>Ends every cs2.exe. Only called after the user confirmed it in the UI.</summary>
    public static int KillCs2()
    {
        var killed = 0;
        foreach (var process in Process.GetProcessesByName("cs2"))
        {
            using (process)
            {
                try
                {
                    process.Kill();
                    killed++;
                }
                catch { }
            }
        }
        return killed;
    }

    // ---- Install location ---------------------------------------------------

    private static string? SteamDir()
    {
        var path = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
                   ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string;
        if (path is null) return null;
        path = path.Replace('/', '\\');
        return Directory.Exists(path) ? path : null;
    }

    /// <summary>Library folders from libraryfolders.vdf, the one holding app 730 first.</summary>
    internal static List<string> SteamLibraries(string steam)
    {
        string vdf;
        try { vdf = File.ReadAllText(Path.Combine(steam, "steamapps", "libraryfolders.vdf")); }
        catch { vdf = ""; }
        var libraries = new List<string>();
        var withCs2 = new List<string>();
        string? current = null;
        foreach (var line in vdf.Split('\n'))
        {
            var parts = line.Split('"');
            // "path"   "D:\\SteamLibrary" splits into ["\t\t", "path", "\t\t", "D:\\\\SteamLibrary", ""].
            if (parts.Length >= 4 && parts[1] == "path")
            {
                current = parts[3].Replace(@"\\", @"\");
                libraries.Add(current);
            }
            else if (parts.Length >= 2 && parts[1] == Cs2AppId && current is not null)
            {
                withCs2.Add(current);
            }
        }
        libraries.Insert(0, steam);
        withCs2.AddRange(libraries);
        return withCs2.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The CS2 folder (containing game\), from the override or Steam.</summary>
    public static string? Cs2Dir(Config config)
    {
        if (config.Cs2Folder.Length > 0)
            return File.Exists(Cs2Exe(config.Cs2Folder)) ? config.Cs2Folder : null;
        var steam = SteamDir();
        if (steam is null) return null;
        return SteamLibraries(steam)
            .Select(library => Path.Combine(library, "steamapps", "common", Cs2DirName))
            .FirstOrDefault(dir => File.Exists(Cs2Exe(dir)));
    }

    public static string Cs2Exe(string cs2) => Path.Combine(cs2, "game", "bin", "win64", "cs2.exe");

    /// <summary>CS2's own replay folder, where matchmaking demos are downloaded.</summary>
    public static string ReplaysDir(string cs2) => Path.Combine(cs2, "game", "csgo", "replays");

    private static string GameinfoPath(string cs2) => Path.Combine(cs2, "game", "csgo", "gameinfo.gi");

    private static string PluginDir(string cs2) => Path.Combine(cs2, "game", "csgo", PluginDirName);

    // ---- Plugin -------------------------------------------------------------

    public static void InstallPlugin(string cs2, string pluginDll)
    {
        if (!File.Exists(pluginDll)) throw new AppException($"the playback plugin is missing at {pluginDll}");
        var bin = Path.Combine(PluginDir(cs2), "bin");
        Try("create plugin folder", () => Directory.CreateDirectory(bin));
        Try("copy the playback plugin (is CS2 still running from an earlier launch?)",
            () => File.Copy(pluginDll, Path.Combine(bin, "server.dll"), overwrite: true));

        var gameinfo = GameinfoPath(cs2);
        var content = Try("read gameinfo.gi", () => File.ReadAllText(gameinfo));
        if (!content.Contains(GameinfoPluginLine, StringComparison.Ordinal))
        {
            Try("back up gameinfo.gi", () => File.Copy(gameinfo, gameinfo + ".backup", overwrite: true));
            var at = content.IndexOf("Game\tcsgo", StringComparison.Ordinal);
            if (at < 0) throw new AppException("gameinfo.gi has an unexpected layout; not modifying it");
            var patched = content[..at] + GameinfoPluginLine + "\n\t\t\t" + content[at..];
            Try("write gameinfo.gi", () => File.WriteAllText(gameinfo, patched));
        }
    }

    /// <summary>Restores gameinfo.gi and removes the plugin, so normal (secure) CS2 sessions run unmodified.</summary>
    public static void UninstallPlugin(string cs2)
    {
        var gameinfo = GameinfoPath(cs2);
        var backup = gameinfo + ".backup";
        if (File.Exists(backup))
        {
            Try("restore gameinfo.gi", () => File.Copy(backup, gameinfo, overwrite: true));
            ServerApi.TryDelete(backup);
        }
        else
        {
            try
            {
                var content = File.ReadAllText(gameinfo);
                var line = GameinfoPluginLine + "\n\t\t\t";
                var at = content.IndexOf(line, StringComparison.Ordinal);
                if (at >= 0) File.WriteAllText(gameinfo, content.Remove(at, line.Length));
            }
            catch { }
        }
        var dir = PluginDir(cs2);
        if (Directory.Exists(dir)) Try("remove plugin folder", () => Directory.Delete(dir, recursive: true));
    }

    public static bool PluginInstalled(string cs2) => File.Exists(Path.Combine(PluginDir(cs2), "bin", "server.dll"));

    // ---- Launch -------------------------------------------------------------

    public static List<string> LaunchArgs(Config config, string demo)
    {
        var args = new List<string> { "-insecure", "-novid" };
        switch (config.DisplayMode)
        {
            case "fullscreen":
                args.AddRange(["-width", config.Width.ToString(), "-height", config.Height.ToString(), "-fullscreen"]);
                break;
            case "windowed":
                args.AddRange(["-width", config.Width.ToString(), "-height", config.Height.ToString(), "-sw"]);
                break;
            // "game": keep the resolution and mode from CS2's own video settings.
        }
        args.Add("+playdemo");
        args.Add(demo.Replace('\\', '/'));
        args.AddRange(config.LaunchOptions.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return args;
    }

    public static Process Spawn(string cs2, IEnumerable<string> args, int wsPort)
    {
        if (!SteamRunning()) throw new AppException("Steam is not running. Start Steam and try again.");
        EnsureNoFaceit();
        var exe = Cs2Exe(cs2);
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["CSDM_WS_PORT"] = wsPort.ToString();
        try
        {
            return Process.Start(start) ?? throw new AppException($"start {exe}: the process did not start");
        }
        catch (Exception error) when (error is not AppException)
        {
            throw new AppException($"start {exe}: {error.Message}", error);
        }
    }

    private static void Try(string context, Action action) => Try(context, () => { action(); return 0; });

    private static T Try<T>(string context, Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new AppException($"{context}: {error.Message}", error);
        }
    }
}
