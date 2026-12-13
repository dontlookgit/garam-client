// A window showing one page of ui\ in WebView2, and the bridge between that page and C#.
//
// The page calls window.garam.invoke(command, args), which posts {id, cmd, args}; the reply
// is {id, ok, value} or {id, ok: false, error}. Events go to the page as {event, payload}.
// The token and all file and network access stay on this side.

using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Garam.Client;

public sealed class WebWindow : Window
{
    /// <summary>The pages are served from this made-up origin, mapped to the ui folder.</summary>
    private const string Host = "garam-ui.example";
    private const string Origin = "https://" + Host + "/";

    private const string BridgeScript = """
        (() => {
          const webview = window.chrome && window.chrome.webview;
          if (!webview) return;
          let nextId = 1;
          const pending = new Map();
          const listeners = new Map();
          const toBuffer = (base64) => {
            const text = atob(base64);
            const bytes = new Uint8Array(text.length);
            for (let i = 0; i < text.length; i++) bytes[i] = text.charCodeAt(i);
            return bytes.buffer;
          };
          webview.addEventListener("message", (e) => {
            const message = e.data;
            if (message && typeof message.event === "string") {
              for (const fn of [...(listeners.get(message.event) || [])]) {
                try { fn(message.payload); } catch (error) { console.error(error); }
              }
              return;
            }
            const call = message && pending.get(message.id);
            if (!call) return;
            pending.delete(message.id);
            if (message.ok) call.resolve(message.binary ? toBuffer(message.value) : message.value);
            else call.reject(message.error);
          });
          Object.defineProperty(window, "garam", {
            value: Object.freeze({
              /** Runs a C# command; resolves with its result, rejects with the error text. */
              invoke(cmd, args = {}) {
                return new Promise((resolve, reject) => {
                  const id = nextId++;
                  pending.set(id, { resolve, reject });
                  webview.postMessage({ id, cmd, args });
                });
              },
              /** Calls fn(payload) for each event; resolves with a function that stops it. */
              listen(event, fn) {
                if (!listeners.has(event)) listeners.set(event, new Set());
                listeners.get(event).add(fn);
                return Promise.resolve(() => listeners.get(event).delete(fn));
              },
            }),
          });
        })();
        """;

    private readonly App app;
    private readonly string page;
    private readonly WebView2 view = new();

    public string Label { get; }

    public WebWindow(App app, string label, string page)
    {
        this.app = app;
        this.page = page;
        Label = label;
        Background = new SolidColorBrush(Color.FromRgb(0x1f, 0x1f, 0x1f));
        view.DefaultBackgroundColor = System.Drawing.Color.FromArgb(0x1f, 0x1f, 0x1f);
        Content = view;
        try
        {
            Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/icon.ico"));
        }
        catch { }
        Loaded += async (_, _) => await Start();
        Closed += (_, _) => app.Forget(this);
    }

    private async Task Start()
    {
        try
        {
            await view.EnsureCoreWebView2Async(await app.WebEnvironment);
        }
        catch (Exception error)
        {
            MessageBox.Show(this,
                $"Garam needs the Microsoft Edge WebView2 runtime.\n\n{error.Message}",
                "Garam", MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
            return;
        }
        var web = view.CoreWebView2;
#if !DEBUG
        web.Settings.AreDevToolsEnabled = false;
        web.Settings.AreBrowserAcceleratorKeysEnabled = false;
#endif
        web.Settings.IsStatusBarEnabled = false;
        web.Settings.IsZoomControlEnabled = false;
        web.SetVirtualHostNameToFolderMapping(Host, UiFolder(), CoreWebView2HostResourceAccessKind.DenyCors);
        await web.AddScriptToExecuteOnDocumentCreatedAsync(BridgeScript);
        web.WebMessageReceived += OnMessage;
        web.DocumentTitleChanged += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(web.DocumentTitle) && !web.DocumentTitle.StartsWith(Host, StringComparison.Ordinal))
                Title = web.DocumentTitle;
        };
        // The pages never navigate away; links to the web open in the default browser.
        web.NavigationStarting += (_, e) =>
        {
            if (e.Uri.StartsWith(Origin, StringComparison.OrdinalIgnoreCase)) return;
            e.Cancel = true;
            OpenExternal(e.Uri);
        };
        web.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            OpenExternal(e.Uri);
        };
        web.Navigate(Origin + page);
    }

    /// <summary>ui\ next to the exe; in a debug build, the repository's ui\ so edits show on reload.</summary>
    private static string UiFolder()
    {
#if DEBUG
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var source = Path.Combine(dir.FullName, "ui");
            if (File.Exists(Path.Combine(source, "index.html")) && Directory.Exists(Path.Combine(dir.FullName, "src", "Garam.Client")))
                return source;
        }
#endif
        return Path.Combine(AppContext.BaseDirectory, "ui");
    }

    private static void OpenExternal(string uri)
    {
        if (!uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose();
        }
        catch { }
    }

    private async void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!e.Source.StartsWith(Origin, StringComparison.OrdinalIgnoreCase)) return;
        JsonNode? id = null;
        JsonObject reply;
        try
        {
            var message = JsonNode.Parse(e.WebMessageAsJson) as JsonObject ?? throw new AppException("bad message");
            id = message["id"]?.DeepClone();
            var command = J.Str(message, "cmd") ?? throw new AppException("bad message");
            var args = message["args"] as JsonObject ?? [];
            var result = await app.Commands.Invoke(command, args);
            reply = result is byte[] bytes
                ? new JsonObject { ["ok"] = true, ["binary"] = true, ["value"] = Convert.ToBase64String(bytes) }
                : new JsonObject { ["ok"] = true, ["value"] = JsonSerializer.SerializeToNode(result, Json.Web) };
        }
        catch (Exception error)
        {
            if (error is not AppException) Debug.WriteLine(error);
            reply = new JsonObject { ["ok"] = false, ["error"] = error.Message };
        }
        reply["id"] = id;
        Post(reply.ToJsonString());
    }

    public void Emit(string name, object? payload)
    {
        var message = new JsonObject { ["event"] = name, ["payload"] = JsonSerializer.SerializeToNode(payload, Json.Web) };
        Post(message.ToJsonString());
    }

    private void Post(string json)
    {
        try
        {
            view.CoreWebView2?.PostWebMessageAsJson(json);
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // The window is closing.
        }
    }
}
