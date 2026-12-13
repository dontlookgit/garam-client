// WebSocket server the CS2 playback plugin connects to (ws://localhost:<CSDM_WS_PORT>?process=game).
//
// When CS2 is already running with the plugin, a new demo is started by sending
// {"name":"playdemo","payload":"<path>"} and waiting for the plugin's
// {"name":"status","payload":"ok"} instead of restarting the game.

using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Garam.Client;

public sealed class PluginLink
{
    /// <summary>CS Demo Manager uses 4574; a different range avoids clashing with it.</summary>
    private const int FirstPort = 4581, LastPort = 4599;

    private readonly TcpListener listener;
    private readonly object gate = new();
    private Connection? current;
    private JsonNode? overlay;

    public int Port { get; }

    /// <summary>Messages from the plugin other than overlay state.</summary>
    private event Action<JsonNode>? Incoming;

    /// <summary>
    /// Raised with the latest overlay state the plugin sent ({"name":"overlay"}), null when
    /// there is nothing to show. It comes ~30 times a second and only the newest one matters.
    /// </summary>
    public event Action<JsonNode?>? OverlayChanged;

    public JsonNode? Overlay
    {
        get { lock (gate) return overlay; }
    }

    private PluginLink(TcpListener listener, int port)
    {
        this.listener = listener;
        Port = port;
    }

    public static PluginLink Start()
    {
        for (var port = FirstPort; port <= LastPort; port++)
        {
            var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
            try
            {
                listener.Start();
            }
            catch (SocketException)
            {
                continue;
            }
            var link = new PluginLink(listener, port);
            _ = link.AcceptLoop();
            return link;
        }
        throw new AppException("no free local port for the CS2 plugin link");
    }

    private async Task AcceptLoop()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync();
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await Serve(client);
                }
                catch (Exception error)
                {
                    System.Diagnostics.Debug.WriteLine($"plugin link: {error.Message}");
                }
            });
        }
    }

    private async Task Serve(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        using var handshakeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var key = await ReadHandshake(stream, handshakeTimeout.Token);
        if (key is null)
        {
            await stream.WriteAsync("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n"u8.ToArray());
            return;
        }
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {accept}\r\n\r\n"));

        using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
        {
            IsServer = true,
            KeepAliveInterval = TimeSpan.FromSeconds(30),
        });
        var connection = new Connection(socket);
        lock (gate) current = connection;
        var writer = connection.RunWriter();

        try
        {
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                var isText = result.MessageType == WebSocketMessageType.Text;
                var bytes = message.ToArray();
                message.SetLength(0);
                if (isText) Receive(bytes);
            }
        }
        catch (Exception error) when (error is WebSocketException or IOException)
        {
            // The game closed or crashed.
        }
        finally
        {
            connection.Complete();
            await writer;
            bool changed;
            lock (gate)
            {
                changed = overlay is not null;
                overlay = null;
                // Only forget the connection if a newer one did not replace it.
                if (current == connection) current = null;
            }
            if (changed) OverlayChanged?.Invoke(null);
        }
    }

    private void Receive(byte[] bytes)
    {
        JsonNode? value;
        try
        {
            value = JsonNode.Parse(bytes);
        }
        catch
        {
            return;
        }
        if (value is null) return;
        if (J.Str(value, "name") == "overlay")
        {
            var payload = value["payload"];
            payload?.Parent?.AsObject().Remove("payload");
            if (payload is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Null) payload = null;
            lock (gate) overlay = payload;
            OverlayChanged?.Invoke(payload);
        }
        else
        {
            Incoming?.Invoke(value);
        }
    }

    /// <summary>Reads the HTTP upgrade request and returns its Sec-WebSocket-Key.</summary>
    private static async Task<string?> ReadHandshake(NetworkStream stream, CancellationToken cancel)
    {
        var header = new List<byte>(1024);
        var one = new byte[1];
        while (header.Count < 16 * 1024)
        {
            if (await stream.ReadAsync(one, cancel) == 0) return null;
            header.Add(one[0]);
            var n = header.Count;
            if (n >= 4 && header[n - 4] == '\r' && header[n - 3] == '\n' && header[n - 2] == '\r' && header[n - 1] == '\n')
            {
                foreach (var line in Encoding.ASCII.GetString(header.ToArray()).Split("\r\n"))
                {
                    var colon = line.IndexOf(':');
                    if (colon > 0 && line[..colon].Trim().Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
                        return line[(colon + 1)..].Trim();
                }
                return null;
            }
        }
        return null;
    }

    public bool Connected
    {
        get
        {
            lock (gate) return current is { Open: true };
        }
    }

    /// <summary>Asks a running CS2 to play <paramref name="demoPath"/> (its .json actions are read by the plugin before it answers).</summary>
    public async Task PlayDemo(string demoPath)
    {
        Connection connection;
        lock (gate) connection = current ?? throw new AppException("CS2 plugin not connected");

        var reply = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnMessage(JsonNode value)
        {
            if (J.Str(value, "name") == "status") reply.TrySetResult(value);
        }
        Incoming += OnMessage;
        try
        {
            var request = new JsonObject { ["name"] = "playdemo", ["payload"] = demoPath }.ToJsonString();
            if (!connection.Send(request)) throw new AppException("CS2 plugin disconnected");
            var finished = await Task.WhenAny(reply.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            if (finished != reply.Task) throw new AppException("CS2 plugin did not answer");
            var status = reply.Task.Result;
            if (J.Str(status, "payload") != "ok")
                throw new AppException($"CS2 plugin refused the demo: {status.ToJsonString()}");
        }
        finally
        {
            Incoming -= OnMessage;
        }
    }

    private sealed class Connection(WebSocket socket)
    {
        private readonly Channel<string> outgoing = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });

        public bool Open => socket.State == WebSocketState.Open;

        public bool Send(string text) => Open && outgoing.Writer.TryWrite(text);

        public void Complete() => outgoing.Writer.TryComplete();

        public async Task RunWriter()
        {
            try
            {
                await foreach (var text in outgoing.Reader.ReadAllAsync())
                    await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);
            }
            catch
            {
                // The connection is gone; the reader loop ends too.
            }
        }
    }
}
