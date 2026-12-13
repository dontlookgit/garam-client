// Garam desktop client: a WPF shell around the WebView2 pages in ui\. Everything that
// touches the network, the disk or CS2 runs here, in C#; the pages call it through the
// bridge in WebWindow.

using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Garam.Client;

public static class AppInfo
{
    /// <summary>The app version (from the project's Version), e.g. 0.1.0.</summary>
    public static readonly string Version =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? "0.0.0";

    public static SemVer SemVer => SemVer.TryParse(Version, out var v) ? v : new SemVer(0, 0, 0);
}

public sealed class App : Application
{
    private const string MainLabel = "main";
    private const string OverlayLabel = "overlay";

    private readonly Dictionary<string, WebWindow> windows = [];
    private Task<CoreWebView2Environment>? webEnvironment;
    private PluginLink? link;

    public Commands Commands { get; private set; } = null!;

    [STAThread]
    public static void Main()
    {
        var app = new App { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.Run();
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            System.Diagnostics.Debug.WriteLine(args.Exception);
            args.Handled = true;
        };

        try
        {
            link = PluginLink.Start();
        }
        catch (AppException error)
        {
            MessageBox.Show(error.Message, "Garam", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        Commands = new Commands(this, link);
        Task.Run(Commands.CleanUpAfterCrash);
        // Forwards the plugin's overlay state to the overlay window, if open.
        link.OverlayChanged += state => Emit("overlay-state", state, OverlayLabel);

        // Same profile folder as the Tauri builds used, so WebView2 data carries over.
        var dataFolder = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "gg.garam.client", "EBWebView");
        webEnvironment = CoreWebView2Environment.CreateAsync(null, dataFolder);

        var main = new WebWindow(this, MainLabel, "index.html")
        {
            Title = "Garam",
            Width = 1280,
            Height = 800,
            MinWidth = 960,
            MinHeight = 600,
        };
        windows[MainLabel] = main;
        MainWindow = main;
        main.Show();
    }

    internal Task<CoreWebView2Environment> WebEnvironment => webEnvironment!;

    internal void Forget(WebWindow window)
    {
        if (windows.TryGetValue(window.Label, out var known) && known == window) windows.Remove(window.Label);
    }

    /// <summary>Sends an event to the pages' listen() handlers, in every window or only <paramref name="label"/>.</summary>
    public void Emit(string name, object? payload, string? label = null)
    {
        Dispatcher.BeginInvoke(() =>
        {
            foreach (var window in windows.Values)
                if (label is null || window.Label == label) window.Emit(name, payload);
        });
    }

    /// <summary>
    /// Opens the window the overlays are drawn in when they are not drawn over the game, or
    /// brings it forward when <paramref name="focus"/> is set.
    /// </summary>
    public void ShowOverlayWindow(bool focus)
    {
        Dispatcher.Invoke(() =>
        {
            if (windows.TryGetValue(OverlayLabel, out var existing))
            {
                if (focus)
                {
                    if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
                    existing.Activate();
                }
                return;
            }
            var overlay = new WebWindow(this, OverlayLabel, "overlay.html")
            {
                Title = "Garam overlays",
                Width = 640,
                Height = 460,
                MinWidth = 380,
                MinHeight = 280,
                ShowActivated = focus,
            };
            windows[OverlayLabel] = overlay;
            overlay.Show();
        });
    }

    public void Quit() => Dispatcher.BeginInvoke(() => Shutdown(0));
}
