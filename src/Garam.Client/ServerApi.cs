// HTTP client for the Garam site (/api/client/v1 plus the shared /matches endpoints). Runs in
// the host process so the token never reaches the webview and large uploads/downloads stream
// from disk.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Garam.Client;

/// <summary>Progress callback: (bytes done, total bytes).</summary>
public delegate void Progress(long done, long total);

public sealed class ServerApi
{
    // One HttpClient per (address, direct route), reused across commands.
    private static readonly ConcurrentDictionary<string, HttpClient> Clients = new();

    private readonly HttpClient client;
    private readonly string baseUrl;
    private readonly string? token;

    public ServerApi(string serverUrl, string? token, string? connect)
    {
        var url = Config.NormalizeServerUrl(serverUrl);
        if (!(url.StartsWith("http://", StringComparison.Ordinal) || url.StartsWith("https://", StringComparison.Ordinal)))
            throw new AppException("the server URL must start with http:// or https://");

        IPEndPoint? direct = null;
        connect = connect?.Trim();
        if (!string.IsNullOrEmpty(connect))
        {
            // Connect to the direct address but keep the URL's host name: it is part of the
            // HTTP Host header (and TLS SNI), and servers behind a proxy often route on it.
            // The port has to match the direct service.
            if (!Config.TryParseSocketAddress(connect, out direct))
                throw new AppException($"the direct address \"{connect}\" must be an IP and port, e.g. 100.89.76.55:4000");
            var builder = new UriBuilder(url) { Port = direct.Port };
            if (string.IsNullOrEmpty(builder.Host)) throw new AppException("the server URL has no host name");
            url = builder.Uri.AbsoluteUri.TrimEnd('/');
        }

        baseUrl = url;
        this.token = token;
        client = Clients.GetOrAdd($"{url}|{direct}", _ => CreateClient(direct));
    }

    private static HttpClient CreateClient(IPEndPoint? direct)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        if (direct is not null)
        {
            handler.ConnectCallback = async (_, cancel) =>
            {
                var socket = new Socket(direct.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(direct, cancel);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"garam-client/{AppInfo.Version}");
        return http;
    }

    private HttpRequestMessage Request(HttpMethod method, string path, bool auth = true)
    {
        var request = new HttpRequestMessage(method, baseUrl + path);
        if (auth && token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    /// <summary>
    /// Sends a request. The timeout covers the whole exchange, including reading the body
    /// through the returned token.
    /// </summary>
    private async Task<(HttpResponseMessage Response, CancellationTokenSource Timeout)> Send(
        HttpRequestMessage request, TimeSpan timeout, string context,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        var cts = new CancellationTokenSource(timeout);
        try
        {
            return (await client.SendAsync(request, completion, cts.Token), cts);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            cts.Dispose();
            throw new AppException($"{context}: the request timed out");
        }
        catch (HttpRequestException error)
        {
            cts.Dispose();
            throw new AppException($"{context}: {Describe(error)}", error);
        }
    }

    private static string Describe(Exception error)
    {
        var parts = new List<string>();
        for (var e = error; e is not null; e = e.InnerException)
            if (!parts.Any(p => p.Contains(e.Message, StringComparison.Ordinal))) parts.Add(e.Message);
        return string.Join(": ", parts);
    }

    private static async Task<HttpResponseMessage> Check(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return response;
        string body;
        try { body = await response.Content.ReadAsStringAsync(); } catch { body = ""; }
        string message;
        try { message = JsonNode.Parse(body)?["error"]?.GetValue<string>() ?? Truncate(body, 200); }
        catch { message = Truncate(body, 200); }
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new AppException($"signed out: {message}");
        throw new AppException($"server returned {(int)response.StatusCode} {response.ReasonPhrase}: {message}");
    }

    internal static string Truncate(string text, int chars) => text.Length <= chars ? text : text[..chars];

    private async Task<JsonNode?> SendJson(HttpRequestMessage request, TimeSpan timeout, string context)
    {
        var (response, cts) = await Send(request, timeout, context);
        using (cts)
        using (response)
        {
            await Check(response);
            return await response.Content.ReadFromJsonAsync<JsonNode>(cts.Token);
        }
    }

    public Task<JsonNode?> GetJson(string path) =>
        SendJson(Request(HttpMethod.Get, path), TimeSpan.FromSeconds(60), $"GET {path}");

    public async Task<byte[]> GetBytes(string path)
    {
        var (response, cts) = await Send(Request(HttpMethod.Get, path), TimeSpan.FromSeconds(120), $"GET {path}");
        using (cts)
        using (response)
        {
            await Check(response);
            return await response.Content.ReadAsByteArrayAsync(cts.Token);
        }
    }

    public Task<JsonNode?> Info() => GetJson("/api/client/v1/info");

    /// <summary>Exchanges a username/password for a long-lived client token.</summary>
    public Task<JsonNode?> SignIn(string username, string password, string label)
    {
        var request = Request(HttpMethod.Post, "/api/client/v1/token", auth: false);
        request.Content = JsonContent.Create(new { username, password, label });
        return SendJson(request, TimeSpan.FromSeconds(30), "connect to the server");
    }

    public async Task SignOut()
    {
        var (response, cts) = await Send(Request(HttpMethod.Delete, "/api/client/v1/token"), TimeSpan.FromSeconds(15), "sign out");
        using (cts)
        using (response)
            await Check(response);
    }

    /// <summary>
    /// Streams a demo to POST /matches. The server parses it before answering, so the
    /// response arrives some seconds after the last byte. <paramref name="share"/> shares the
    /// match with the uploader's team. A demo already in the library comes back as
    /// {"duplicateOf": id, "message": ...}.
    /// </summary>
    public async Task<JsonNode?> Upload(string path, bool share, Progress progress)
    {
        FileStream file;
        try { file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous); }
        catch (Exception error) { throw new AppException($"open {path}: {error.Message}", error); }

        await using (file)
        {
            var part = new ProgressFileContent(file, progress);
            part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            var form = new MultipartFormDataContent { { part, "file", Path.GetFileName(path) is { Length: > 0 } name ? name : "demo.dem" } };
            var request = Request(HttpMethod.Post, $"/matches?share={(share ? "team" : "private")}");
            request.Content = form;

            var (response, cts) = await Send(request, TimeSpan.FromMinutes(30), "upload demo");
            using (cts)
            using (response)
            {
                if (response.StatusCode == HttpStatusCode.Conflict)
                {
                    JsonNode? body = null;
                    try { body = await response.Content.ReadFromJsonAsync<JsonNode>(cts.Token); } catch { }
                    var message = Str(body, "error") ?? "this demo is already being uploaded";
                    return Str(body, "matchId") is { } id
                        ? new JsonObject { ["duplicateOf"] = id, ["message"] = message }
                        : throw new AppException(message);
                }
                await Check(response);
                return await response.Content.ReadFromJsonAsync<JsonNode>(cts.Token);
            }
        }
    }

    /// <summary>PATCH /matches/{id}: shares a match with its uploader's team or makes it private.</summary>
    public Task<JsonNode?> SetMatchShared(string id, bool shared)
    {
        var request = Request(HttpMethod.Patch, $"/matches/{id}");
        request.Content = JsonContent.Create(new { shared });
        return SendJson(request, TimeSpan.FromSeconds(30), "change sharing");
    }

    /// <summary>Downloads a match's original demo to <paramref name="target"/> (via a .part file).</summary>
    public async Task DownloadDemo(string id, string target, Progress progress)
    {
        var (response, cts) = await Send(Request(HttpMethod.Get, $"/api/client/v1/matches/{id}/demo"),
            TimeSpan.FromMinutes(30), "download demo", HttpCompletionOption.ResponseHeadersRead);
        using (cts)
        using (response)
        {
            await Check(response);
            var total = response.Content.Headers.ContentLength ?? 0;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var part = target + ".part";
            long done = 0;
            try
            {
                await using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
                await using (var body = await response.Content.ReadAsStreamAsync(cts.Token))
                {
                    var buffer = new byte[256 * 1024];
                    int read;
                    while ((read = await body.ReadAsync(buffer, cts.Token)) > 0)
                    {
                        await file.WriteAsync(buffer.AsMemory(0, read), cts.Token);
                        done += read;
                        progress(done, total);
                    }
                }
            }
            catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException)
            {
                TryDelete(part);
                throw new AppException($"download interrupted: {(cts.IsCancellationRequested ? "timed out" : error.Message)}", error);
            }
            if (total != 0 && done != total)
            {
                TryDelete(part);
                throw new AppException($"download incomplete ({done} of {total} bytes)");
            }
            File.Move(part, target, overwrite: true);
        }
    }

    internal static string? Str(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    /// <summary>A file request body that reports its progress and has a known length.</summary>
    private sealed class ProgressFileContent(FileStream file, Progress progress) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            await SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancel)
        {
            var total = file.Length;
            file.Position = 0;
            var buffer = new byte[256 * 1024];
            long sent = 0;
            int read;
            while ((read = await file.ReadAsync(buffer, cancel)) > 0)
            {
                await stream.WriteAsync(buffer.AsMemory(0, read), cancel);
                sent += read;
                progress(sent, total);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = file.Length;
            return true;
        }
    }
}
