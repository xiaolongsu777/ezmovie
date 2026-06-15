using System.Net;
using System.Net.Sockets;
using System.Buffers;
using System.Text.Json;
using System.Threading.Channels;
using ezmovie.Core.Enums;
using ezmovie.Core.Models;
using ezmovie.Core.Services;
using ezmovie.Infrastructure.Networking;

namespace ezmovie.Infrastructure.Streaming;

public sealed class TcpHttpStreamingService(
    LanAddressResolver lanAddressResolver,
    IStreamCodeService streamCodeService) : IStreamingService
{
    private const int AdditionalPortProbeCount = 12;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly byte[] NotFoundBody = System.Text.Encoding.UTF8.GetBytes("ezmovie: 未找到请求的资源。");
    private static readonly byte[] MethodNotAllowedBody = System.Text.Encoding.UTF8.GetBytes("ezmovie: 仅支持 GET 请求。");
    private static readonly byte[] ServiceUnavailableBody = System.Text.Encoding.UTF8.GetBytes("ezmovie: 当前没有正在推流的会话。");
    private static readonly byte[] InvalidRequestBody = System.Text.Encoding.UTF8.GetBytes("ezmovie: 无效请求。");
    private static readonly byte[] ChunkTerminator = "\r\n"u8.ToArray();
    private static readonly byte[] FinalChunk = "0\r\n\r\n"u8.ToArray();
    private static readonly Lazy<byte[]?> LocalMpegTsScript = new(LoadLocalMpegTsScript);

    private readonly object _publisherGate = new();

    private TcpListener? _httpListener;
    private CancellationTokenSource? _listenerCts;
    private Task? _httpLoopTask;
    private StreamSessionInfo? _session;
    private DelayAwareStreamBroadcaster? _broadcaster;
    private bool _publisherConnected;
    private long _publishedBytes;

    public Task<StreamSessionInfo> StartAsync(StreamingOptions options, CancellationToken cancellationToken = default)
    {
        if (_session is not null)
        {
            return Task.FromResult(_session);
        }

        var ip = lanAddressResolver.ResolvePreferredIpv4();
        var port = options.PreferredPort;
        var roomId = Guid.NewGuid().ToString("N")[..6];
        var delaySeconds = GetDelaySeconds(options.DelayMode);

        _httpListener = CreateListenerWithPortFallback(options.PreferredPort);
        port = ((IPEndPoint)_httpListener.LocalEndpoint).Port;

        var url = $"http://{ip}:{port}/live/{roomId}.flv";
        var streamCode = streamCodeService.Encode(new StreamCodePayload(ip, port, roomId));

        _broadcaster = new DelayAwareStreamBroadcaster(options.DelayMode);
        _listenerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _httpLoopTask = Task.Run(() => AcceptHttpLoopAsync(_listenerCts.Token), _listenerCts.Token);

        _publishedBytes = 0;
        _session = new StreamSessionInfo(ip, port, roomId, url, streamCode, options.DelayMode, delaySeconds);
        return Task.FromResult(_session);
    }

    public ValueTask<Stream> OpenPublishStreamAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_session is null || _broadcaster is null)
        {
            throw new InvalidOperationException("推流服务尚未启动。");
        }

        lock (_publisherGate)
        {
            if (_publisherConnected)
            {
                throw new InvalidOperationException("当前已有推流发布端连接。");
            }

            _publisherConnected = true;
            _publishedBytes = 0;
            return ValueTask.FromResult<Stream>(new PublisherWriteStream(this));
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_listenerCts is not null)
        {
            await _listenerCts.CancelAsync();
        }

        if (_broadcaster is not null)
        {
            await _broadcaster.DisposeAsync();
        }

        _httpListener?.Stop();

        if (_httpLoopTask is not null)
        {
            await AwaitBackgroundTaskAsync(_httpLoopTask, cancellationToken);
        }

        _httpLoopTask = null;
        _listenerCts?.Dispose();
        _listenerCts = null;
        _httpListener = null;
        _broadcaster = null;
        _session = null;
        _publishedBytes = 0;

        lock (_publisherGate)
        {
            _publisherConnected = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    private async Task AcceptHttpLoopAsync(CancellationToken cancellationToken)
    {
        if (_httpListener is null)
        {
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient? client = null;

            try
            {
                client = await _httpListener.AcceptTcpClientAsync(cancellationToken);
                _ = Task.Run(() => HandleHttpClientAsync(client, cancellationToken), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                client?.Dispose();
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                client?.Dispose();
                break;
            }
        }
    }

    private async Task HandleHttpClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using var _ = client;
        client.NoDelay = true;
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);

        var requestLine = await reader.ReadLineAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(requestLine))
        {
            return;
        }

        string acceptHeader = string.Empty;
        string userAgent = string.Empty;

        while (!cancellationToken.IsCancellationRequested)
        {
            var headerLine = await reader.ReadLineAsync(cancellationToken);
            if (string.IsNullOrEmpty(headerLine))
            {
                break;
            }

            if (headerLine.StartsWith("Accept:", StringComparison.OrdinalIgnoreCase))
            {
                acceptHeader = headerLine["Accept:".Length..].Trim();
            }
            else if (headerLine.StartsWith("User-Agent:", StringComparison.OrdinalIgnoreCase))
            {
                userAgent = headerLine["User-Agent:".Length..].Trim();
            }
        }

        var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            await WriteResponseAsync(stream, "400 Bad Request", "text/plain; charset=utf-8", InvalidRequestBody, cancellationToken);
            return;
        }

        var method = parts[0];
        var path = parts[1];

        if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            await WriteResponseAsync(stream, "405 Method Not Allowed", "text/plain; charset=utf-8", MethodNotAllowedBody, cancellationToken);
            return;
        }

        if (path == "/")
        {
            if (_session is not null && !ShouldServePreviewPage(acceptHeader, userAgent))
            {
                await HandleFlvClientAsync(stream, cancellationToken);
                return;
            }

            await WriteResponseAsync(
                stream,
                "200 OK",
                "text/html; charset=utf-8",
                System.Text.Encoding.UTF8.GetBytes(BuildPreviewPage()),
                cancellationToken);
            return;
        }

        if (path == "/session")
        {
            var payload = BuildSessionPayload();
            await WriteResponseAsync(
                stream,
                "200 OK",
                "application/json; charset=utf-8",
                JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions),
                cancellationToken);
            return;
        }

        if (path == "/mpegts.min.js")
        {
            await WriteResponseAsync(
                stream,
                "200 OK",
                "application/javascript; charset=utf-8",
                LocalMpegTsScript.Value ?? "window.__EZMOVIE_MPEGTS_MISSING__ = true;"u8.ToArray(),
                cancellationToken);
            return;
        }

        if (_session is not null && string.Equals(path, $"/live/{_session.RoomId}.flv", StringComparison.OrdinalIgnoreCase))
        {
            await HandleFlvClientAsync(stream, cancellationToken);
            return;
        }

        await WriteResponseAsync(stream, "404 Not Found", "text/plain; charset=utf-8", NotFoundBody, cancellationToken);
    }

    private async Task HandleFlvClientAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        if (_session is null || _broadcaster is null)
        {
            await WriteResponseAsync(stream, "503 Service Unavailable", "text/plain; charset=utf-8", ServiceUnavailableBody, cancellationToken);
            return;
        }

        var header =
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: video/x-flv\r\n" +
            "Cache-Control: no-cache\r\n" +
            "Pragma: no-cache\r\n" +
            "Transfer-Encoding: chunked\r\n" +
            "Connection: close\r\n\r\n";

        var headerBytes = System.Text.Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);

        using var subscription = _broadcaster.CreateSubscription();

        foreach (var chunk in subscription.InitialChunks)
        {
            await WriteChunkAsync(stream, chunk, cancellationToken);
        }

        await stream.FlushAsync(cancellationToken);

        try
        {
            await foreach (var chunk in subscription.Reader.ReadAllAsync(cancellationToken))
            {
                await WriteChunkAsync(stream, chunk, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        finally
        {
            try
            {
                await stream.WriteAsync(FinalChunk, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            catch
            {
            }
        }
    }

    private object BuildSessionPayload()
    {
        if (_session is null)
        {
            return new
            {
                active = false,
                previewUrl = "http://127.0.0.1:18333/",
                lanPreviewUrl = string.Empty,
                quickLanImportUrl = string.Empty
            };
        }

        return new
        {
            active = true,
            roomId = _session.RoomId,
            url = _session.Url,
            streamCode = _session.StreamCode,
            previewUrl = $"http://127.0.0.1:{_session.Port}/",
            lanPreviewUrl = $"http://{_session.LocalIp}:{_session.Port}/",
            quickLanImportUrl = $"http://{_session.LocalIp}:{_session.Port}/",
            playUrl = $"/live/{_session.RoomId}.flv",
            publisherConnected = _publisherConnected,
            publishedBytes = Interlocked.Read(ref _publishedBytes),
            delayMode = _session.DelayMode.ToString(),
            delaySeconds = _session.DelaySeconds
        };
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        string status,
        string contentType,
        byte[] body,
        CancellationToken cancellationToken)
    {
        var header =
            $"HTTP/1.1 {status}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";

        var headerBytes = System.Text.Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static bool ShouldServePreviewPage(string acceptHeader, string userAgent)
    {
        if (!string.IsNullOrWhiteSpace(acceptHeader) &&
            acceptHeader.Contains("text/html", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(userAgent))
        {
            return false;
        }

        return userAgent.Contains("Mozilla", StringComparison.OrdinalIgnoreCase) ||
               userAgent.Contains("Chrome", StringComparison.OrdinalIgnoreCase) ||
               userAgent.Contains("Safari", StringComparison.OrdinalIgnoreCase) ||
               userAgent.Contains("Firefox", StringComparison.OrdinalIgnoreCase) ||
               userAgent.Contains("Edge", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task WriteChunkAsync(NetworkStream stream, byte[] chunk, CancellationToken cancellationToken)
    {
        var prefix = System.Text.Encoding.ASCII.GetBytes($"{chunk.Length:X}\r\n");
        await stream.WriteAsync(prefix, cancellationToken);
        await stream.WriteAsync(chunk, cancellationToken);
        await stream.WriteAsync(ChunkTerminator, cancellationToken);
    }

    private static async Task AwaitBackgroundTaskAsync(Task task, CancellationToken cancellationToken)
    {
        try
        {
            await task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void PublishChunk(byte[] chunk)
    {
        if (_broadcaster is null)
        {
            return;
        }

        Interlocked.Add(ref _publishedBytes, chunk.Length);
        _broadcaster.Publish(chunk);
    }

    private void ReleasePublisher()
    {
        lock (_publisherGate)
        {
            _publisherConnected = false;
        }
    }

    private static int GetDelaySeconds(StreamDelayMode delayMode) => delayMode switch
    {
        StreamDelayMode.Delay5Seconds => 5,
        StreamDelayMode.Delay10Seconds => 10,
        _ => 0
    };

    private static TcpListener CreateListenerWithPortFallback(int preferredPort)
    {
        Exception? lastError = null;

        foreach (var port in EnumerateCandidatePorts(preferredPort))
        {
            try
            {
                var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                return listener;
            }
            catch (SocketException ex)
            {
                lastError = ex;
            }
        }

        throw new InvalidOperationException(
            $"Unable to open a local streaming port near {preferredPort}.",
            lastError);
    }

    private static IEnumerable<int> EnumerateCandidatePorts(int preferredPort)
    {
        yield return preferredPort;

        for (var port = preferredPort + 1; port <= preferredPort + AdditionalPortProbeCount; port++)
        {
            yield return port;
        }
    }

    private static byte[]? LoadLocalMpegTsScript()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "mpegts.min.js"),
            Path.Combine(AppContext.BaseDirectory, "Assets", "mpegts.min.js"),
            Path.Combine(AppContext.BaseDirectory, "mpegts.js"),
            Path.Combine(AppContext.BaseDirectory, "Assets", "mpegts.js")
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                return File.ReadAllBytes(path);
            }
        }

        return null;
    }

    private static string BuildPreviewPage() =>
        """
        <!DOCTYPE html>
        <html lang="zh-CN">
        <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1" />
            <title>ezmovie 本地预览</title>
            <style>
                :root {
                    color-scheme: dark;
                    --bg: #08111f;
                    --panel: rgba(15, 23, 42, 0.92);
                    --muted: #9fb0c8;
                    --text: #eff6ff;
                    --accent: #22c55e;
                    --accent-soft: rgba(34, 197, 94, 0.15);
                    --line: rgba(148, 163, 184, 0.22);
                    --warn: #f59e0b;
                }

                * { box-sizing: border-box; }
                body {
                    margin: 0;
                    min-height: 100vh;
                    font-family: "Microsoft YaHei UI", "Segoe UI", sans-serif;
                    background:
                        radial-gradient(circle at top left, rgba(59, 130, 246, 0.22), transparent 36%),
                        radial-gradient(circle at top right, rgba(34, 197, 94, 0.18), transparent 30%),
                        linear-gradient(180deg, #0b1220 0%, #050913 100%);
                    color: var(--text);
                }

                .shell {
                    width: min(1120px, calc(100vw - 32px));
                    margin: 24px auto;
                    padding: 24px;
                    border-radius: 28px;
                    background: var(--panel);
                    backdrop-filter: blur(18px);
                    border: 1px solid var(--line);
                    box-shadow: 0 24px 60px rgba(0, 0, 0, 0.35);
                }

                .title {
                    display: flex;
                    justify-content: space-between;
                    gap: 16px;
                    align-items: center;
                    margin-bottom: 18px;
                }

                .title h1 {
                    margin: 0;
                    font-size: 28px;
                    font-weight: 700;
                }

                .title p {
                    margin: 6px 0 0;
                    color: var(--muted);
                }

                .badge {
                    padding: 10px 14px;
                    border-radius: 999px;
                    background: var(--accent-soft);
                    color: #bbf7d0;
                    font-weight: 600;
                    font-size: 14px;
                }

                .grid {
                    display: grid;
                    grid-template-columns: 340px 1fr;
                    gap: 20px;
                }

                .card {
                    padding: 18px;
                    border-radius: 22px;
                    background: rgba(8, 15, 29, 0.76);
                    border: 1px solid var(--line);
                }

                .info-row {
                    margin-bottom: 14px;
                }

                .info-row:last-child {
                    margin-bottom: 0;
                }

                .label {
                    display: block;
                    margin-bottom: 6px;
                    color: var(--muted);
                    font-size: 13px;
                }

                .value {
                    word-break: break-all;
                    line-height: 1.5;
                }

                button {
                    width: 100%;
                    margin-top: 12px;
                    padding: 12px 14px;
                    border: 0;
                    border-radius: 14px;
                    background: linear-gradient(135deg, #22c55e 0%, #16a34a 100%);
                    color: white;
                    font-weight: 700;
                    cursor: pointer;
                }

                button:disabled {
                    cursor: not-allowed;
                    opacity: 0.45;
                }

                .player-wrap {
                    display: flex;
                    flex-direction: column;
                    gap: 14px;
                }

                .empty {
                    display: grid;
                    place-items: center;
                    min-height: 420px;
                    border-radius: 22px;
                    border: 1px dashed rgba(148, 163, 184, 0.28);
                    color: var(--muted);
                    text-align: center;
                    padding: 24px;
                }

                video {
                    width: 100%;
                    aspect-ratio: 16 / 9;
                    border-radius: 22px;
                    background: #000;
                    display: none;
                }

                .hint {
                    color: var(--warn);
                    min-height: 22px;
                }

                @media (max-width: 900px) {
                    .grid {
                        grid-template-columns: 1fr;
                    }
                }
            </style>
        </head>
        <body>
            <main class="shell">
                <section class="title">
                    <div>
                        <h1>ezmovie 本地直播预览</h1>
                        <p>用于验证当前推流会话是否正常输出 HTTP-FLV。</p>
                    </div>
                    <div id="stateBadge" class="badge">正在检查会话状态</div>
                </section>

                <section class="grid">
                    <aside class="card">
                        <div class="info-row">
                            <span class="label">直播地址</span>
                            <div id="streamUrl" class="value">当前没有正在推流的会话</div>
                        </div>
                        <div class="info-row">
                            <span class="label">QuickLAN 导入地址</span>
                            <div id="quickLanUrl" class="value">-</div>
                        </div>
                        <div class="info-row">
                            <span class="label">直播码</span>
                            <div id="streamCode" class="value">-</div>
                        </div>
                        <div class="info-row">
                            <span class="label">房间 ID</span>
                            <div id="roomId" class="value">-</div>
                        </div>
                        <div class="info-row">
                            <span class="label">延迟档位</span>
                            <div id="delayMode" class="value">-</div>
                        </div>
                        <div class="info-row">
                            <span class="label">已接收字节</span>
                            <div id="publishedBytes" class="value">0</div>
                        </div>
                        <button id="copyButton" disabled>复制直播地址</button>
                        <button id="copyQuickLanButton" disabled>复制 QuickLAN 导入地址</button>
                    </aside>

                    <section class="card player-wrap">
                        <video id="player" controls autoplay muted playsinline></video>
                        <div id="emptyState" class="empty">当前没有正在推流的会话。<br />回到 ezmovie 点击“开始推流”后，这里会自动刷新。</div>
                        <div id="hint" class="hint"></div>
                    </section>
                </section>
            </main>

            <script src="/mpegts.min.js"></script>
            <script>
                const badge = document.getElementById("stateBadge");
                const streamUrl = document.getElementById("streamUrl");
                const quickLanUrl = document.getElementById("quickLanUrl");
                const streamCode = document.getElementById("streamCode");
                const roomId = document.getElementById("roomId");
                const delayMode = document.getElementById("delayMode");
                const publishedBytes = document.getElementById("publishedBytes");
                const copyButton = document.getElementById("copyButton");
                const copyQuickLanButton = document.getElementById("copyQuickLanButton");
                const hint = document.getElementById("hint");
                const video = document.getElementById("player");
                const emptyState = document.getElementById("emptyState");

                let player = null;
                let currentPlayerKey = null;
                let lastSession = null;

                function setEmptyState(active) {
                    emptyState.style.display = active ? "none" : "grid";
                    video.style.display = active ? "block" : "none";
                    copyButton.disabled = !active;
                    copyQuickLanButton.disabled = !active;
                }

                function destroyPlayer() {
                    if (!player) {
                        return;
                    }

                    try {
                        player.pause();
                        player.unload();
                        player.detachMediaElement();
                        player.destroy();
                    } catch (_) {
                    }

                    player = null;
                    currentPlayerKey = null;
                }

                function handlePageHidden() {
                    if (!lastSession || !lastSession.active) {
                        return;
                    }

                    destroyPlayer();
                    hint.textContent = "预览页已隐藏，已主动丢弃旧缓冲，恢复显示后会重新追最新画面。";
                }

                function handlePageVisible() {
                    if (!lastSession || !lastSession.active) {
                        return;
                    }

                    hint.textContent = "预览页已恢复显示，正在重新连接最新直播画面...";
                    refreshSession(true);
                }

                async function copyAddress() {
                    if (!streamUrl.dataset.url) {
                        return;
                    }

                    try {
                        await navigator.clipboard.writeText(streamUrl.dataset.url);
                        hint.textContent = "直播地址已复制。";
                    } catch (_) {
                        hint.textContent = "复制失败，请手动复制。";
                    }
                }

                async function copyQuickLanAddress() {
                    if (!quickLanUrl.dataset.url) {
                        return;
                    }

                    try {
                        await navigator.clipboard.writeText(quickLanUrl.dataset.url);
                        hint.textContent = "QuickLAN 导入地址已复制。";
                    } catch (_) {
                        hint.textContent = "复制 QuickLAN 导入地址失败，请手动复制。";
                    }
                }

                function createPlayer(playUrl, delaySeconds) {
                    destroyPlayer();

                    const zeroLatency = delaySeconds === 0;
                    player = mpegts.createPlayer({
                        type: "flv",
                        isLive: true,
                        cors: false,
                        withCredentials: false,
                        hasAudio: true,
                        hasVideo: true,
                        lazyLoad: false,
                        deferLoadAfterSourceOpen: false,
                        enableWorker: false,
                        enableStashBuffer: !zeroLatency,
                        stashInitialSize: zeroLatency ? 32 : 256,
                        autoCleanupSourceBuffer: true,
                        liveBufferLatencyChasing: true,
                        liveBufferLatencyMaxLatency: zeroLatency ? 0.8 : delaySeconds + 1.5,
                        liveBufferLatencyMinRemain: zeroLatency ? 0.1 : Math.max(0.5, delaySeconds * 0.3),
                        url: playUrl
                    });

                    player.on(mpegts.Events.ERROR, (_, detail) => {
                        hint.textContent = `播放出错：${detail ?? "未知错误"}`;
                    });

                    player.attachMediaElement(video);
                    player.load();
                    player.play().catch(() => {
                        hint.textContent = "浏览器暂未开始播放，可以手动点击视频区域后再试。";
                    });
                    currentPlayerKey = `${playUrl}|${delaySeconds}`;
                }

                async function refreshSession(forceReconnect = false) {
                    try {
                        const response = await fetch("/session", { cache: "no-store" });
                        const session = await response.json();
                        lastSession = session;

                        if (!session.active) {
                            badge.textContent = "当前空闲";
                            streamUrl.textContent = "当前没有正在推流的会话";
                            streamUrl.dataset.url = "";
                            quickLanUrl.textContent = "-";
                            quickLanUrl.dataset.url = "";
                            streamCode.textContent = "-";
                            roomId.textContent = "-";
                            delayMode.textContent = "-";
                            publishedBytes.textContent = "0";
                            hint.textContent = "";
                            setEmptyState(false);
                            destroyPlayer();
                            return;
                        }

                        badge.textContent = "推流进行中";
                        streamUrl.textContent = session.url;
                        streamUrl.dataset.url = session.url;
                        quickLanUrl.textContent = session.quickLanImportUrl ?? "-";
                        quickLanUrl.dataset.url = session.quickLanImportUrl ?? "";
                        streamCode.textContent = session.streamCode;
                        roomId.textContent = session.roomId;
                        delayMode.textContent = session.delaySeconds === 0 ? "无延迟" : `${session.delaySeconds} 秒`;
                        publishedBytes.textContent = String(session.publishedBytes ?? 0);
                        setEmptyState(true);

                        if (!session.publisherConnected || session.publishedBytes === 0) {
                            hint.textContent = "播放器已连接，正在等待 FFmpeg 输出首帧...";
                        } else if (!hint.textContent.startsWith("播放出错")) {
                            hint.textContent = session.delaySeconds === 0
                                ? "正在以尽量低延迟预览直播。"
                                : `正在以约 ${session.delaySeconds} 秒延迟预览直播。`;
                        }

                        if (typeof mpegts === "undefined" || !mpegts.getFeatureList().mseLivePlayback) {
                            hint.textContent = "无法加载 mpegts.js，请确认本机可访问外网后刷新页面。";
                            destroyPlayer();
                            return;
                        }

                        const playerKey = `${session.playUrl}|${session.delaySeconds}`;
                        if (forceReconnect || currentPlayerKey !== playerKey) {
                            createPlayer(session.playUrl, session.delaySeconds);
                        }
                    } catch (_) {
                        badge.textContent = "连接失败";
                        hint.textContent = "无法连接到 ezmovie 本地服务，请稍后重试。";
                        setEmptyState(false);
                        destroyPlayer();
                    }
                }

                copyButton.addEventListener("click", copyAddress);
                copyQuickLanButton.addEventListener("click", copyQuickLanAddress);
                document.addEventListener("visibilitychange", () => {
                    if (document.hidden) {
                        handlePageHidden();
                        return;
                    }

                    handlePageVisible();
                });
                refreshSession();
                setInterval(refreshSession, 2000);
            </script>
        </body>
        </html>
        """;

    private sealed class DelayAwareStreamBroadcaster : IAsyncDisposable
    {
        private static readonly TimeSpan JoinWindow = TimeSpan.FromMilliseconds(1500);

        private readonly object _gate = new();
        private readonly TimeSpan _targetDelay;
        private readonly Queue<TimedStreamChunk> _pendingChunks = [];
        private readonly Queue<ReleasedTimedChunk> _recentReleasedChunks = [];
        private readonly List<Channel<byte[]>> _subscribers = [];
        private readonly List<byte> _parseBuffer = [];
        private readonly CancellationTokenSource _dispatchCts = new();
        private readonly Task? _dispatchTask;

        private bool _completed;
        private bool _headerParsed;
        private byte[]? _flvHeader;
        private byte[]? _latestScriptTag;
        private byte[]? _latestAudioSequenceHeader;
        private byte[]? _latestVideoSequenceHeader;
        private List<byte[]> _latestKeyframeSegment = [];

        public DelayAwareStreamBroadcaster(StreamDelayMode delayMode)
        {
            _targetDelay = TimeSpan.FromSeconds(GetDelaySeconds(delayMode));

            if (_targetDelay > TimeSpan.Zero)
            {
                _dispatchTask = Task.Run(() => DispatchLoopAsync(_dispatchCts.Token), _dispatchCts.Token);
            }
        }

        public void Publish(byte[] chunk)
        {
            List<byte[]> readyUnits;
            lock (_gate)
            {
                if (_completed)
                {
                    return;
                }

                AppendToParseBuffer(chunk);
                readyUnits = ExtractReadyUnits();
            }

            foreach (var unit in readyUnits)
            {
                PublishParsedUnit(unit);
            }
        }

        private void PublishParsedUnit(byte[] unit)
        {
            List<Channel<byte[]>> subscribers = [];
            var now = DateTimeOffset.UtcNow;

            lock (_gate)
            {
                if (_completed)
                {
                    return;
                }

                if (_targetDelay == TimeSpan.Zero)
                {
                    subscribers = [.. _subscribers];
                }
                else
                {
                    _pendingChunks.Enqueue(new TimedStreamChunk(unit, now, false));
                    TrimReleasedHistory(now);
                }
            }

            if (_targetDelay == TimeSpan.Zero)
            {
                foreach (var subscriber in subscribers)
                {
                    subscriber.Writer.TryWrite(unit);
                }
            }
        }

        public StreamSubscription CreateSubscription()
        {
            var channel = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });

            IReadOnlyList<byte[]> initialChunks;

            lock (_gate)
            {
                initialChunks = BuildInitialChunks(DateTimeOffset.UtcNow);

                if (_completed)
                {
                    channel.Writer.TryComplete();
                }
                else
                {
                    _subscribers.Add(channel);
                }
            }

            return new StreamSubscription(initialChunks, channel.Reader, () => RemoveSubscriber(channel));
        }

        public async ValueTask DisposeAsync()
        {
            List<Channel<byte[]>> subscribers;

            lock (_gate)
            {
                if (_completed)
                {
                    return;
                }

                _completed = true;
                subscribers = [.. _subscribers];
                _subscribers.Clear();
                _pendingChunks.Clear();
                _recentReleasedChunks.Clear();
            }

            _dispatchCts.Cancel();

            if (_dispatchTask is not null)
            {
                try
                {
                    await _dispatchTask;
                }
                catch (OperationCanceledException)
                {
                }
            }

            foreach (var subscriber in subscribers)
            {
                subscriber.Writer.TryComplete();
            }

            _dispatchCts.Dispose();
        }

        private async Task DispatchLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                ReleaseDueChunks();

                try
                {
                    await Task.Delay(40, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private void ReleaseDueChunks()
        {
            if (_targetDelay == TimeSpan.Zero)
            {
                return;
            }

            List<byte[]> dueChunks = [];
            List<Channel<byte[]>> subscribers = [];
            var now = DateTimeOffset.UtcNow;

            lock (_gate)
            {
                if (_completed)
                {
                    return;
                }

                while (_pendingChunks.Count > 0)
                {
                    var nextChunk = _pendingChunks.Peek();
                    if (now - nextChunk.PublishedAt < _targetDelay)
                    {
                        break;
                    }

                    _pendingChunks.Dequeue();
                    dueChunks.Add(nextChunk.Data);
                    _recentReleasedChunks.Enqueue(new ReleasedTimedChunk(nextChunk.Data, now));
                }

                if (dueChunks.Count == 0)
                {
                    TrimReleasedHistory(now);
                    return;
                }

                TrimReleasedHistory(now);
                subscribers = [.. _subscribers];
            }

            foreach (var chunk in dueChunks)
            {
                foreach (var subscriber in subscribers)
                {
                    subscriber.Writer.TryWrite(chunk);
                }
            }
        }

        private IReadOnlyList<byte[]> BuildInitialChunks(DateTimeOffset now)
        {
            var initialChunks = new List<byte[]>(8);

            if (_flvHeader is not null)
            {
                initialChunks.Add(_flvHeader);
            }

            if (_latestScriptTag is not null)
            {
                initialChunks.Add(_latestScriptTag);
            }

            if (_latestAudioSequenceHeader is not null)
            {
                initialChunks.Add(_latestAudioSequenceHeader);
            }

            if (_latestVideoSequenceHeader is not null)
            {
                initialChunks.Add(_latestVideoSequenceHeader);
            }

            if (_targetDelay == TimeSpan.Zero)
            {
                initialChunks.AddRange(_latestKeyframeSegment);
                return initialChunks;
            }

            foreach (var releasedChunk in _recentReleasedChunks)
            {
                if (now - releasedChunk.ReleasedAt <= JoinWindow)
                {
                    initialChunks.Add(releasedChunk.Data);
                }
            }

            return initialChunks;
        }

        private void TrimReleasedHistory(DateTimeOffset now)
        {
            while (_recentReleasedChunks.Count > 0 && now - _recentReleasedChunks.Peek().ReleasedAt > JoinWindow)
            {
                _recentReleasedChunks.Dequeue();
            }
        }

        private void AppendToParseBuffer(byte[] chunk)
        {
            _parseBuffer.AddRange(chunk);
        }

        private List<byte[]> ExtractReadyUnits()
        {
            var units = new List<byte[]>();
            var consumed = 0;

            if (!_headerParsed)
            {
                if (_parseBuffer.Count < 13)
                {
                    return units;
                }

                _flvHeader = _parseBuffer.GetRange(0, 13).ToArray();
                units.Add(_flvHeader);
                _headerParsed = true;
                consumed = 13;
            }

            while (_parseBuffer.Count - consumed >= 15)
            {
                var tagOffset = consumed;
                var dataSize =
                    (_parseBuffer[tagOffset + 1] << 16) |
                    (_parseBuffer[tagOffset + 2] << 8) |
                    _parseBuffer[tagOffset + 3];
                var fullTagLength = 11 + dataSize + 4;

                if (_parseBuffer.Count - tagOffset < fullTagLength)
                {
                    break;
                }

                var tagBytes = _parseBuffer.GetRange(tagOffset, fullTagLength).ToArray();
                TrackTag(tagBytes);
                units.Add(tagBytes);
                consumed += fullTagLength;
            }

            if (consumed > 0)
            {
                _parseBuffer.RemoveRange(0, consumed);
            }

            return units;
        }

        private void TrackTag(byte[] tagBytes)
        {
            if (tagBytes.Length < 16)
            {
                return;
            }

            var tagType = tagBytes[0];
            switch (tagType)
            {
                case 18:
                    _latestScriptTag = tagBytes;
                    break;
                case 8:
                    if (IsAacSequenceHeader(tagBytes))
                    {
                        _latestAudioSequenceHeader = tagBytes;
                    }
                    break;
                case 9:
                    if (IsAvcSequenceHeader(tagBytes))
                    {
                        _latestVideoSequenceHeader = tagBytes;
                    }

                    if (IsAvcKeyframe(tagBytes))
                    {
                        _latestKeyframeSegment = [tagBytes];
                        return;
                    }
                    break;
            }

            if (_latestKeyframeSegment.Count > 0)
            {
                _latestKeyframeSegment.Add(tagBytes);
            }
        }

        private static bool IsAacSequenceHeader(byte[] tagBytes)
        {
            if (tagBytes.Length < 18)
            {
                return false;
            }

            var soundFormat = (tagBytes[11] >> 4) & 0x0F;
            return soundFormat == 10 && tagBytes[12] == 0;
        }

        private static bool IsAvcSequenceHeader(byte[] tagBytes)
        {
            if (tagBytes.Length < 18)
            {
                return false;
            }

            var codecId = tagBytes[11] & 0x0F;
            return codecId == 7 && tagBytes[12] == 0;
        }

        private static bool IsAvcKeyframe(byte[] tagBytes)
        {
            if (tagBytes.Length < 18)
            {
                return false;
            }

            var frameType = (tagBytes[11] >> 4) & 0x0F;
            var codecId = tagBytes[11] & 0x0F;
            var avcPacketType = tagBytes[12];
            return codecId == 7 && frameType == 1 && avcPacketType == 1;
        }

        private void RemoveSubscriber(Channel<byte[]> channel)
        {
            lock (_gate)
            {
                _subscribers.Remove(channel);
            }

            channel.Writer.TryComplete();
        }

        private sealed record ReleasedTimedChunk(byte[] Data, DateTimeOffset ReleasedAt);
    }

    private sealed class StreamSubscription(
        IReadOnlyList<byte[]> initialChunks,
        ChannelReader<byte[]> reader,
        Action onDispose) : IDisposable
    {
        private int _disposed;

        public IReadOnlyList<byte[]> InitialChunks { get; } = initialChunks;

        public ChannelReader<byte[]> Reader { get; } = reader;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                onDispose();
            }
        }
    }

    private sealed class PublisherWriteStream(TcpHttpStreamingService owner) : Stream
    {
        private bool _disposed;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !_disposed;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (count <= 0)
            {
                return;
            }

            var chunk = new byte[count];
            Buffer.BlockCopy(buffer, offset, chunk, 0, count);
            owner.PublishChunk(chunk);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (buffer.Length == 0)
            {
                return;
            }

            owner.PublishChunk(buffer.ToArray());
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            owner.ReleasePublisher();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            Dispose(true);
            await base.DisposeAsync();
        }
    }
}
