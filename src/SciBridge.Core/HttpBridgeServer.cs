using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SciBridge;

/// <summary>
/// A deliberately small HTTP/1.1 server bound to 127.0.0.1 only.
/// GET serves reads and job status; PUT /upload and POST write operations exist
/// only when the user explicitly enabled those capabilities for this session.
/// HttpListener is avoided on purpose: it needs an http.sys URL reservation
/// (administrator rights) on Windows, which would wreck one-click deployment.
/// </summary>
public sealed class HttpBridgeServer : IDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;
    /// <summary>Streaming upload cap; bodies are never buffered in memory.</summary>
    public const long MaxUploadBytes = BridgeLimits.MaxUploadBytes;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly TcpListener _listener;
    private readonly BridgeService _service;
    private readonly byte[] _tokenBytes;
    private readonly CancellationTokenSource _cts = new();

    public HttpBridgeServer(BridgeService service, string token)
    {
        _service = service;
        _tokenBytes = Encoding.UTF8.GetBytes(token);

        // Loopback only. Never IPAddress.Any: that would expose the data to the LAN
        // and would trigger a Windows Firewall prompt.
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    public int Port { get; }

    public void Start() => _ = Task.Run(() => AcceptLoopAsync(_cts.Token));

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            _ = Task.Run(() => HandleAsync(client), CancellationToken.None);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                using var stream = client.GetStream();
                // Uploads are capped at 50 GiB and streamed to SFTP; keep the
                // request alive long enough for a slow but legitimate link.
                using var timeout = new CancellationTokenSource(TimeSpan.FromHours(4));
                var ct = timeout.Token;

                var head = await ReadHeadAsync(stream, ct).ConfigureAwait(false);
                if (head is null) return;

                var lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) return;

                var requestLine = lines[0].Split(' ');
                if (requestLine.Length < 2)
                {
                    await WriteAsync(stream, 400, "text/plain; charset=utf-8",
                        Encoding.UTF8.GetBytes("error: 请求格式无效。\n"), ct).ConfigureAwait(false);
                    return;
                }

                var method = requestLine[0];
                var target = requestLine[1];

                if (method is not ("GET" or "PUT" or "POST"))
                {
                    await WriteAsync(stream, 405, "text/plain; charset=utf-8",
                        Encoding.UTF8.GetBytes("error: 只支持 GET、PUT、POST。\n"), ct).ConfigureAwait(false);
                    return;
                }

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 1; i < lines.Length; i++)
                {
                    var idx = lines[i].IndexOf(':');
                    if (idx <= 0) continue;
                    headers[lines[i][..idx].Trim()] = lines[i][(idx + 1)..].Trim();
                }

                // Reject anything a web page could have triggered, so a malicious site
                // cannot use the user's browser to probe or write through the bridge.
                if (headers.ContainsKey("Origin") || headers.ContainsKey("Referer") ||
                    headers.ContainsKey("Sec-Fetch-Mode") || headers.ContainsKey("Sec-Fetch-Site"))
                {
                    await WriteAsync(stream, 403, "text/plain; charset=utf-8",
                        Encoding.UTF8.GetBytes("error: 已拒绝来自浏览器上下文的请求。\n"), ct).ConfigureAwait(false);
                    return;
                }

                var queryIndex = target.IndexOf('?');
                var pathPart = queryIndex < 0 ? target : target[..queryIndex];
                var queryPart = queryIndex < 0 ? "" : target[(queryIndex + 1)..];

                var segments = pathPart.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length < 2 || segments[0].Length == 0)
                {
                    await WriteAsync(stream, 404, "text/plain; charset=utf-8",
                        Encoding.UTF8.GetBytes("error: 路径应为 /<token>/<operation>。\n"), ct).ConfigureAwait(false);
                    return;
                }

                var supplied = Encoding.UTF8.GetBytes(segments[0]);
                if (!CryptographicOperations.FixedTimeEquals(supplied, _tokenBytes))
                {
                    await WriteAsync(stream, 401, "text/plain; charset=utf-8",
                        Encoding.UTF8.GetBytes("error: 令牌无效。请使用本机 SciBridge 窗口显示的当前连接信息。\n"), ct)
                        .ConfigureAwait(false);
                    return;
                }

                var query = ParseQuery(queryPart);
                var operation = segments[1].ToLowerInvariant();
                var path = query.GetValueOrDefault("path", ".");
                var format = query.GetValueOrDefault("format", operation == "read" ? "raw" : "text");

                // Long-running bulk operations and job control.
                if (operation == "job")
                {
                    var jobId = segments.Length >= 3 ? segments[2] : "";
                    if (method == "GET")
                    {
                        var jobResult = _service.GetJob(jobId);
                        await RespondAsync(stream, jobResult,
                            new BridgeRequest("job", Format: "json"), ct).ConfigureAwait(false);
                        return;
                    }
                    if (method == "POST" && segments.Length >= 4)
                    {
                        var action = segments[3].ToLowerInvariant();
                        var actionResult = action switch
                        {
                            "cancel" => _service.CancelJob(jobId),
                            "cleanup" => _service.CleanupJob(jobId),
                            _ => new BridgeResult.Failure("job 只支持 cancel 或 cleanup。"),
                        };
                        await RespondAsync(stream, actionResult,
                            new BridgeRequest("job", Format: "json"), ct).ConfigureAwait(false);
                        return;
                    }
                    await WriteAsync(stream, 405, "text/plain; charset=utf-8",
                        Encoding.UTF8.GetBytes("error: job 使用 GET，cancel/cleanup 使用 POST。\n"), ct)
                        .ConfigureAwait(false);
                    return;
                }

                if (operation == "jobs" && method == "GET")
                {
                    await RespondAsync(stream, _service.ListJobs(),
                        new BridgeRequest("jobs", Format: "json"), ct).ConfigureAwait(false);
                    return;
                }

                if (method == "POST" && operation is "copy-file" or "copy-dir" or "extract" or "symlink")
                {
                    if (headers.TryGetValue("Content-Length", out var postLength) &&
                        long.TryParse(postLength, out var postBytes) && postBytes > 0)
                    {
                        await WriteAsync(stream, 400, "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("error: 该操作不接受请求体，参数放在查询字符串中。\n"), ct)
                            .ConfigureAwait(false);
                        return;
                    }

                    BridgeResult bulkResult;
                    if (operation == "copy-file")
                    {
                        bulkResult = _service.StartCopyFile(
                            query.GetValueOrDefault("from", ""),
                            query.GetValueOrDefault("to", ""));
                    }
                    else if (operation == "copy-dir")
                    {
                        bulkResult = _service.StartCopyDirectory(
                            query.GetValueOrDefault("from", ""),
                            query.GetValueOrDefault("to", ""));
                    }
                    else if (operation == "extract")
                    {
                        bulkResult = _service.StartExtract(
                            query.GetValueOrDefault("path", ""),
                            query.GetValueOrDefault("dest", ""));
                    }
                    else
                    {
                        bulkResult = _service.CreateSymlink(
                            query.GetValueOrDefault("path", ""),
                            query.GetValueOrDefault("target", ""));
                    }

                    await RespondAsync(stream, bulkResult,
                        new BridgeRequest(operation, Format: "json"), ct).ConfigureAwait(false);
                    return;
                }

                if (method == "PUT")
                {
                    if (operation != "upload")
                    {
                        await WriteAsync(stream, 400, "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("error: PUT 只用于 /upload。\n"), ct).ConfigureAwait(false);
                        return;
                    }
                    if (!_service.CanUpload)
                    {
                        await WriteAsync(stream, 403, "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("error: 写入未开启。请让用户勾选“允许写入 → 上传新文件”后重连。\n"), ct)
                            .ConfigureAwait(false);
                        return;
                    }

                    if (!headers.TryGetValue("Content-Length", out var lengthText) ||
                        !long.TryParse(lengthText, out var contentLength))
                    {
                        await WriteAsync(stream, 411, "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("error: 上传必须提供 Content-Length。\n"), ct).ConfigureAwait(false);
                        return;
                    }
                    if (contentLength < 0 || contentLength > MaxUploadBytes)
                    {
                        await WriteAsync(stream, 413, "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes($"error: 上传大小超过上限（{MaxUploadBytes} 字节）。\n"), ct)
                            .ConfigureAwait(false);
                        return;
                    }

                    if (headers.TryGetValue("Expect", out var expect) &&
                        expect.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
                    {
                        var interim = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                        await stream.WriteAsync(interim, ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                    }

                    // Stream directly from the socket to SFTP; never buffer a
                    // multi-gigabyte upload in memory.
                    using var body = new BoundedReadStream(stream, contentLength);
                    var uploadResult = _service.Upload(path, body, contentLength);
                    await RespondAsync(stream, uploadResult,
                        new BridgeRequest("upload", path, Format: format), ct).ConfigureAwait(false);
                    return;
                }

                if (method == "POST")
                {
                    if (operation != "mkdir")
                    {
                        await WriteAsync(stream, 400, "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("error: POST 只用于 /mkdir。\n"), ct).ConfigureAwait(false);
                        return;
                    }
                    if (!_service.CanMkdir)
                    {
                        await WriteAsync(stream, 403, "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("error: 写入未开启。请让用户勾选“允许写入 → 创建目录”后重连。\n"), ct)
                            .ConfigureAwait(false);
                        return;
                    }
                    if (headers.TryGetValue("Content-Length", out var mkdirLength) &&
                        long.TryParse(mkdirLength, out var mkdirBytes) && mkdirBytes > 0)
                    {
                        await WriteAsync(stream, 400, "text/plain; charset=utf-8",
                            Encoding.UTF8.GetBytes("error: /mkdir 不接受请求体。\n"), ct).ConfigureAwait(false);
                        return;
                    }

                    var mkdirResult = _service.Mkdir(path);
                    await RespondAsync(stream, mkdirResult,
                        new BridgeRequest("mkdir", path, Format: format), ct).ConfigureAwait(false);
                    return;
                }

                if (operation is "upload" or "mkdir")
                {
                    await WriteAsync(stream, 405, "text/plain; charset=utf-8",
                        Encoding.UTF8.GetBytes("error: /upload 使用 PUT，/mkdir 使用 POST。\n"), ct).ConfigureAwait(false);
                    return;
                }

                var request = new BridgeRequest(
                    Op: operation,
                    Path: path,
                    Offset: ParseLong(query.GetValueOrDefault("offset"), 0),
                    Length: ParseInt(query.GetValueOrDefault("length"), 0),
                    Glob: query.GetValueOrDefault("glob"),
                    Max: ParseInt(query.GetValueOrDefault("max"), 0),
                    Depth: ParseInt(query.GetValueOrDefault("depth"), 0),
                    // A raw read must never be text-decoded by default: that would corrupt binary data.
                    Format: format);

                var result = _service.Execute(request);
                await RespondAsync(stream, result, request, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Write("http handler failed: " + ex.Message);
            }
        }
    }

    private static async Task RespondAsync(
        NetworkStream stream, BridgeResult result, BridgeRequest request, CancellationToken ct)
    {
        switch (result)
        {
            case BridgeResult.Failure failure:
                await WriteAsync(stream, 400, "text/plain; charset=utf-8",
                    Encoding.UTF8.GetBytes("error: " + failure.Message + "\n"), ct).ConfigureAwait(false);
                return;

            case BridgeResult.Raw raw:
                if (raw.AsText)
                {
                    var text = Encoding.UTF8.GetString(raw.Data.Data);
                    await WriteAsync(stream, 200, "text/plain; charset=utf-8",
                        Encoding.UTF8.GetBytes(text), ct, ReadHeaders(raw.Data)).ConfigureAwait(false);
                }
                else if (raw.AsBase64)
                {
                    var dto = new ReadDto
                    {
                        Path = raw.Data.Path,
                        Offset = raw.Data.Offset,
                        Size = raw.Data.Size,
                        Bytes = raw.Data.Data.Length,
                        Eof = raw.Data.Offset + raw.Data.Data.Length >= raw.Data.Size,
                        Encoding = "base64",
                        Data = Convert.ToBase64String(raw.Data.Data),
                    };
                    await WriteAsync(stream, 200, "application/json; charset=utf-8",
                        JsonSerializer.SerializeToUtf8Bytes(dto, JsonOptions), ct, ReadHeaders(raw.Data))
                        .ConfigureAwait(false);
                }
                else
                {
                    await WriteAsync(stream, 200, "application/octet-stream",
                        raw.Data.Data, ct, ReadHeaders(raw.Data)).ConfigureAwait(false);
                }
                return;

            case BridgeResult.Accepted accepted:
                await WriteAsync(stream, 202, "application/json; charset=utf-8",
                    JsonSerializer.SerializeToUtf8Bytes(accepted.Dto, JsonOptions), ct)
                    .ConfigureAwait(false);
                return;

            case BridgeResult.Payload payload:
                if (payload.Dto is HealthDto health) health.Transport = "http-loopback";

                var wantsJson = string.Equals(request.Format, "json", StringComparison.OrdinalIgnoreCase);
                var body = wantsJson
                    ? JsonSerializer.SerializeToUtf8Bytes(payload.Dto, JsonOptions)
                    : Encoding.UTF8.GetBytes(TextRenderer.Render(result));
                var contentType = wantsJson
                    ? "application/json; charset=utf-8"
                    : "text/plain; charset=utf-8";

                await WriteAsync(stream, 200, contentType, body, ct).ConfigureAwait(false);
                return;
        }
    }

    private static Dictionary<string, string> ReadHeaders(ReadResult data) => new()
    {
        ["X-SciBridge-Path"] = Uri.EscapeDataString(data.Path),
        ["X-SciBridge-Offset"] = data.Offset.ToString(),
        ["X-SciBridge-Size"] = data.Size.ToString(),
        ["X-SciBridge-Bytes"] = data.Data.Length.ToString(),
        ["X-SciBridge-Eof"] = (data.Offset + data.Data.Length >= data.Size ? "true" : "false"),
    };

    private static async Task WriteAsync(
        NetworkStream stream, int status, string contentType, byte[] body,
        CancellationToken ct, Dictionary<string, string>? extra = null)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(ReasonPhrase(status)).Append("\r\n");
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        sb.Append("X-SciBridge-ReadOnly: true\r\n");
        sb.Append("Connection: close\r\n");
        if (extra is not null)
        {
            foreach (var (key, value) in extra) sb.Append(key).Append(": ").Append(value).Append("\r\n");
        }
        sb.Append("\r\n");

        var head = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(head, ct).ConfigureAwait(false);
        if (body.Length > 0) await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        202 => "Accepted",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        411 => "Length Required",
        413 => "Payload Too Large",
        _ => "Error",
    };

    private static async Task<string?> ReadHeadAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxHeaderBytes];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, 1), ct).ConfigureAwait(false);
            if (read == 0) return total == 0 ? null : Encoding.ASCII.GetString(buffer, 0, total);
            total += read;
            if (total >= 4 && buffer[total - 4] == (byte)'\r' && buffer[total - 3] == (byte)'\n' &&
                buffer[total - 2] == (byte)'\r' && buffer[total - 1] == (byte)'\n')
            {
                return Encoding.ASCII.GetString(buffer, 0, total);
            }
        }
        return null;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query)) return result;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            var key = idx < 0 ? pair : pair[..idx];
            var value = idx < 0 ? "" : pair[(idx + 1)..];
            // '+' stays literal because filenames may contain it. Percent-encode spaces as %20.
            result[Uri.UnescapeDataString(key)] = Uri.UnescapeDataString(value);
        }
        return result;
    }

    private static long ParseLong(string? value, long fallback)
        => long.TryParse(value, out var parsed) ? parsed : fallback;

    private static int ParseInt(string? value, int fallback)
        => int.TryParse(value, out var parsed) ? parsed : fallback;

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { /* already stopped */ }
        _cts.Dispose();
    }
}
