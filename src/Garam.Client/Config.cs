// Client settings, stored as JSON in %APPDATA%\Garam\config.json.

using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Garam.Client;

/// <summary>An error whose message is shown to the user as it is.</summary>
public sealed class AppException(string message, Exception? inner = null) : Exception(message, inner);

internal static class Json
{
    /// <summary>camelCase, as the UI and the config file use.</summary>
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static readonly JsonSerializerOptions Pretty = new(JsonSerializerDefaults.Web) { WriteIndented = true };
}

public sealed class Config
{
    /// <summary>Base URL of the Garam site, e.g. https://garam.example.com.</summary>
    public string ServerUrl { get; set; } = "http://127.0.0.1:3000";

    /// <summary>
    /// Optional ip:port to connect to instead of resolving the server URL's host. The URL
    /// (host name and path) still decides the Host header and paths, so a server behind a
    /// tunnel can be reached directly on a LAN/VPN.
    /// </summary>
    public string ServerConnect { get; set; } = "";

    /// <summary>Bearer token from POST /api/client/v1/token. Never sent to the UI.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Token { get; set; }

    public string? Username { get; set; }

    /// <summary>CS2 install folder override (the one containing game\). Auto-detected from Steam when empty.</summary>
    public string Cs2Folder { get; set; } = "";

    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;

    /// <summary>game (CS2's own video settings), windowed or fullscreen.</summary>
    public string DisplayMode { get; set; } = "game";

    /// <summary>Extra CS2 launch options appended after the client's own.</summary>
    public string LaunchOptions { get; set; } = "";

    /// <summary>Seconds shown before each highlight action.</summary>
    public int BeforeSeconds { get; set; } = 4;

    /// <summary>Seconds shown after each highlight action.</summary>
    public int AfterSeconds { get; set; } = 2;

    /// <summary>all, player (only the watched player) or off.</summary>
    public string Voices { get; set; } = "all";

    /// <summary>Show the in-game keystroke (WASD) overlay.</summary>
    public bool ButtonsOverlay { get; set; } = true;

    /// <summary>Show the in-game speed graph (velocity, accuracy limit, shots, tagging).</summary>
    public bool SpeedOverlay { get; set; } = true;

    /// <summary>Show the overlays in a Garam window instead of over the game.</summary>
    public bool OverlayWindow { get; set; }

    /// <summary>Share uploads with the account's team (otherwise only the uploader sees them).</summary>
    public bool ShareUploads { get; set; } = true;

    /// <summary>Extra folders scanned for local .dem files.</summary>
    public List<string> LocalFolders { get; set; } = [];

    /// <summary>Changelog of an update started by this build; the updated build shows it once and clears it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PendingUpdate? PendingUpdate { get; set; }

    public Config Clone()
    {
        var copy = (Config)MemberwiseClone();
        copy.LocalFolders = [.. LocalFolders];
        return copy;
    }

    public PublicConfig Public() => new()
    {
        ServerUrl = ServerUrl,
        ServerConnect = ServerConnect,
        Username = Username,
        SignedIn = Token is not null,
        Cs2Folder = Cs2Folder,
        Width = Width,
        Height = Height,
        DisplayMode = DisplayMode,
        LaunchOptions = LaunchOptions,
        BeforeSeconds = BeforeSeconds,
        AfterSeconds = AfterSeconds,
        Voices = Voices,
        ButtonsOverlay = ButtonsOverlay,
        SpeedOverlay = SpeedOverlay,
        OverlayWindow = OverlayWindow,
        ShareUploads = ShareUploads,
        LocalFolders = [.. LocalFolders],
    };

    /// <summary>Applies UI settings. Changing the server signs out, since the token belongs to the old server.</summary>
    public void Apply(PublicConfig update)
    {
        var serverUrl = NormalizeServerUrl(update.ServerUrl);
        if (serverUrl != ServerUrl)
        {
            Token = null;
            Username = null;
            // The direct route belongs to the old server.
            ServerConnect = "";
        }
        else
        {
            ServerConnect = update.ServerConnect.Trim();
        }
        ServerUrl = serverUrl;
        Cs2Folder = update.Cs2Folder.Trim();
        Width = Math.Clamp(update.Width, 640, 7680);
        Height = Math.Clamp(update.Height, 480, 4320);
        DisplayMode = update.DisplayMode is "windowed" or "fullscreen" or "game" ? update.DisplayMode : "game";
        LaunchOptions = update.LaunchOptions.Trim();
        BeforeSeconds = Math.Clamp(update.BeforeSeconds, 1, 30);
        AfterSeconds = Math.Clamp(update.AfterSeconds, 1, 30);
        Voices = update.Voices is "all" or "player" or "off" ? update.Voices : "all";
        ButtonsOverlay = update.ButtonsOverlay;
        SpeedOverlay = update.SpeedOverlay;
        OverlayWindow = update.OverlayWindow;
        ShareUploads = update.ShareUploads;
        LocalFolders = update.LocalFolders.Select(f => f.Trim()).Where(f => f.Length > 0).ToList();
    }

    /// <summary>
    /// Cleans up a server address typed or pasted by the user. The site may sit under a path
    /// behind a reverse proxy (https://example.com/garam), so the path is kept; only a page
    /// link's #…/?… part and trailing slashes go. Without a scheme, local addresses get
    /// http:// and others https://.
    /// </summary>
    public static string NormalizeServerUrl(string? input)
    {
        var url = (input ?? "").Trim();
        var cut = url.IndexOfAny(['#', '?']);
        if (cut >= 0) url = url[..cut];
        url = url.TrimEnd('/');
        if (url.Length == 0 || url.Contains("://")) return url;
        var host = url.Split('/', ':')[0];
        var local = host == "localhost" || host.StartsWith("127.", StringComparison.Ordinal) || host == "[::1]";
        return $"{(local ? "http" : "https")}://{url}";
    }

    /// <summary>Parses an "ip:port" (or "[ipv6]:port") direct address; the port is required.</summary>
    public static bool TryParseSocketAddress(string? value, out IPEndPoint endpoint)
    {
        endpoint = null!;
        var text = value?.Trim() ?? "";
        var hasPort = text.StartsWith('[') ? text.Contains("]:") : text.Count(c => c == ':') == 1;
        if (!hasPort || !IPEndPoint.TryParse(text, out var parsed)) return false;
        endpoint = parsed;
        return true;
    }

    public static string AppDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Garam");

    /// <summary>Downloaded server demos. Not %LOCALAPPDATA%\Garam: that is the installer's program folder.</summary>
    public static string DemoCacheDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Garam Demos");

    private static string ConfigPath => Path.Combine(AppDir, "config.json");

    public static Config Load()
    {
        try
        {
            return JsonSerializer.Deserialize<Config>(File.ReadAllBytes(ConfigPath), Json.Web) ?? new Config();
        }
        catch
        {
            return new Config();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(AppDir);
        var tmp = ConfigPath + ".tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(this, Json.Pretty));
        File.Move(tmp, ConfigPath, overwrite: true);
    }
}

/// <summary>The settings the UI may see and change (no token).</summary>
public sealed class PublicConfig
{
    public string ServerUrl { get; set; } = "";
    public string ServerConnect { get; set; } = "";
    public string? Username { get; set; }
    public bool SignedIn { get; set; }
    public string Cs2Folder { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public string DisplayMode { get; set; } = "";
    public string LaunchOptions { get; set; } = "";
    public int BeforeSeconds { get; set; }
    public int AfterSeconds { get; set; }
    public string Voices { get; set; } = "";
    public bool ButtonsOverlay { get; set; }
    public bool SpeedOverlay { get; set; }
    public bool OverlayWindow { get; set; }
    public bool ShareUploads { get; set; } = true;
    public List<string> LocalFolders { get; set; } = [];
}
