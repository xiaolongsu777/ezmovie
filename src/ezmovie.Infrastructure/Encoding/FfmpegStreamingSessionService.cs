using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using ezmovie.Core.Enums;
using ezmovie.Core.Models;
using ezmovie.Core.Services;
using ezmovie.Infrastructure.Capture;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ezmovie.Infrastructure.Encoding;

public sealed class FfmpegStreamingSessionService(
    FfmpegLocator ffmpegLocator,
    IStreamingService streamingService) : IStreamingSessionService
{
    private static readonly TimeSpan GracefulStopTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan StartupProbeDelay = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(15);

    private Process? _ffmpegProcess;
    private LiveAudioSession? _audioSession;
    private Stream? _publishStream;
    private Task? _stderrPumpTask;
    private Task? _stdoutPumpTask;
    private Task? _videoPumpTask;
    private CancellationTokenSource? _videoPumpCancellation;
    private bool _videoComesFromStandardInput;
    private long _publishedBytes;
    private long _publishedVideoTags;
    private long _capturedFrames;
    private string? _latestCaptureFailure;
    private readonly StringBuilder _stderrBuffer = new();

    public bool IsStreaming => _ffmpegProcess is { HasExited: false };

    public async Task StartAsync(
        CaptureTargetDefinition target,
        StreamingOptions options,
        StreamSessionInfo sessionInfo,
        CancellationToken cancellationToken = default)
    {
        if (IsStreaming)
        {
            return;
        }

        var ffmpegPath = ffmpegLocator.Resolve();
        _audioSession = await LiveAudioSession.StartAsync(options.AudioMode, cancellationToken);

        try
        {
            _publishStream = await streamingService.OpenPublishStreamAsync(cancellationToken);
            var arguments = BuildArguments(target, options, _audioSession, out var videoRect);

            var startInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = arguments,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                RedirectStandardInput = true
            };

            _stderrBuffer.Clear();
            Interlocked.Exchange(ref _publishedBytes, 0);
            Interlocked.Exchange(ref _publishedVideoTags, 0);
            Interlocked.Exchange(ref _capturedFrames, 0);
            _latestCaptureFailure = null;
            _ffmpegProcess = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Failed to start FFmpeg streaming process.");

            _stderrPumpTask = PumpStandardErrorAsync(_ffmpegProcess.StandardError, cancellationToken);
            _stdoutPumpTask = PumpStandardOutputAsync(
                _ffmpegProcess.StandardOutput.BaseStream,
                _publishStream,
                cancellationToken);

            _videoComesFromStandardInput = true;
            _videoPumpCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _videoPumpTask = PumpCaptureFramesAsync(
                _ffmpegProcess.StandardInput.BaseStream,
                target,
                videoRect,
                options,
                _videoPumpCancellation.Token);

            await Task.Delay(StartupProbeDelay, cancellationToken);
            if (_ffmpegProcess.HasExited)
            {
                throw new InvalidOperationException(GetStartupFailureMessage());
            }

            await EnsureFirstFramePublishedAsync(cancellationToken);
        }
        catch
        {
            await StopAsync(cancellationToken);
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_ffmpegProcess is not null)
        {
            if (!_ffmpegProcess.HasExited)
            {
                if (_videoComesFromStandardInput)
                {
                    if (_videoPumpCancellation is not null)
                    {
                        await _videoPumpCancellation.CancelAsync();
                    }

                    if (_videoPumpTask is not null)
                    {
                        try
                        {
                            await _videoPumpTask;
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                        }
                    }

                    try
                    {
                        _ffmpegProcess.StandardInput.Close();
                    }
                    catch
                    {
                    }
                }
                else
                {
                    try
                    {
                        await _ffmpegProcess.StandardInput.WriteLineAsync("q".AsMemory(), cancellationToken);
                    }
                    catch
                    {
                        _ffmpegProcess.Kill(entireProcessTree: true);
                    }
                }

                var exitedGracefully = await WaitForExitWithinAsync(_ffmpegProcess, GracefulStopTimeout, cancellationToken);
                if (!exitedGracefully && !_ffmpegProcess.HasExited)
                {
                    _ffmpegProcess.Kill(entireProcessTree: true);
                    await _ffmpegProcess.WaitForExitAsync(cancellationToken);
                }
            }

            _ffmpegProcess.Dispose();
            _ffmpegProcess = null;
        }

        _videoComesFromStandardInput = false;

        if (_videoPumpTask is not null)
        {
            try
            {
                await _videoPumpTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _videoPumpTask = null;
            }
        }

        _videoPumpCancellation?.Dispose();
        _videoPumpCancellation = null;

        if (_stderrPumpTask is not null)
        {
            try
            {
                await _stderrPumpTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _stderrPumpTask = null;
            }
        }

        if (_stdoutPumpTask is not null)
        {
            try
            {
                await _stdoutPumpTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _stdoutPumpTask = null;
            }
        }

        if (_publishStream is not null)
        {
            await _publishStream.DisposeAsync();
            _publishStream = null;
        }

        Interlocked.Exchange(ref _publishedBytes, 0);
        Interlocked.Exchange(ref _publishedVideoTags, 0);
        Interlocked.Exchange(ref _capturedFrames, 0);
        _latestCaptureFailure = null;

        if (_audioSession is not null)
        {
            await _audioSession.DisposeAsync();
            _audioSession = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    private async Task PumpStandardErrorAsync(StreamReader errorReader, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;

            try
            {
                line = await errorReader.ReadLineAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (line is null)
            {
                break;
            }

            lock (_stderrBuffer)
            {
                _stderrBuffer.AppendLine(line);

                if (_stderrBuffer.Length > 6000)
                {
                    _stderrBuffer.Remove(0, _stderrBuffer.Length - 6000);
                }
            }
        }
    }

    private async Task PumpStandardOutputAsync(Stream source, Stream destination, CancellationToken cancellationToken)
    {
        var buffer = new byte[81_920];
        var flvParseBuffer = new List<byte>();
        var headerParsed = false;

        while (true)
        {
            var bytesRead = await source.ReadAsync(buffer, cancellationToken);
            if (bytesRead <= 0)
            {
                break;
            }

            await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
            Interlocked.Add(ref _publishedBytes, bytesRead);
            TrackPublishedVideoTags(flvParseBuffer, buffer.AsSpan(0, bytesRead), ref headerParsed);
        }
    }

    private async Task EnsureFirstFramePublishedAsync(CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(FirstFrameTimeout);

        try
        {
            while (!timeoutCts.IsCancellationRequested)
            {
                if (_ffmpegProcess is { HasExited: true })
                {
                    throw new InvalidOperationException(GetStartupFailureMessage());
                }

                if (Interlocked.Read(ref _publishedVideoTags) > 0)
                {
                    return;
                }

                if (HasPublishedFrameFallback())
                {
                    return;
                }

                await Task.Delay(150, timeoutCts.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(GetNoFramesFailureMessage());
        }

        throw new InvalidOperationException(GetNoFramesFailureMessage());
    }

    private string GetStartupFailureMessage()
    {
        var message = GetStderrExcerpt();
        return string.IsNullOrWhiteSpace(message)
            ? "FFmpeg exited during stream startup."
            : $"FFmpeg stream startup failed:{Environment.NewLine}{message}";
    }

    private string GetNoFramesFailureMessage()
    {
        var message = GetStderrExcerpt();
        var captureFailure = _latestCaptureFailure;

        if (!string.IsNullOrWhiteSpace(captureFailure))
        {
            return string.IsNullOrWhiteSpace(message)
                ? $"No video frame was captured from the selected target during startup.{Environment.NewLine}Capture error: {captureFailure}"
                : $"FFmpeg did not publish a first video frame in time:{Environment.NewLine}{message}{Environment.NewLine}Capture error: {captureFailure}";
        }

        return string.IsNullOrWhiteSpace(message)
            ? "FFmpeg started, but no video frame was published within the startup window."
            : $"FFmpeg did not publish a first video frame in time:{Environment.NewLine}{message}";
    }

    private void TrackPublishedVideoTags(List<byte> parseBuffer, ReadOnlySpan<byte> chunk, ref bool headerParsed)
    {
        foreach (var value in chunk)
        {
            parseBuffer.Add(value);
        }

        var consumed = 0;

        if (!headerParsed)
        {
            if (parseBuffer.Count < 13)
            {
                return;
            }

            headerParsed = true;
            consumed = 13;
        }

        while (parseBuffer.Count - consumed >= 15)
        {
            var tagOffset = consumed;
            var dataSize =
                (parseBuffer[tagOffset + 1] << 16) |
                (parseBuffer[tagOffset + 2] << 8) |
                parseBuffer[tagOffset + 3];
            var fullTagLength = 11 + dataSize + 4;

            if (parseBuffer.Count - tagOffset < fullTagLength)
            {
                break;
            }

            if (parseBuffer[tagOffset] == 9)
            {
                Interlocked.Increment(ref _publishedVideoTags);
            }

            consumed += fullTagLength;
        }

        if (consumed > 0)
        {
            parseBuffer.RemoveRange(0, consumed);
        }
    }

    private bool HasPublishedFrameFallback()
    {
        var publishedBytes = Interlocked.Read(ref _publishedBytes);
        var capturedFrames = Interlocked.Read(ref _capturedFrames);
        return capturedFrames >= 2 && publishedBytes >= 8 * 1024;
    }

    private string GetStderrExcerpt()
    {
        string message;

        lock (_stderrBuffer)
        {
            message = _stderrBuffer.ToString().Trim();
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            return string.Empty;
        }

        var lines = message.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(Environment.NewLine, lines.TakeLast(6));
    }

    private static string BuildArguments(
        CaptureTargetDefinition target,
        StreamingOptions options,
        LiveAudioSession? audioSession,
        out RectInt32 videoRect)
    {
        var framerate = ResolveFramerate(options.FrameRateMode);
        var crf = options.VideoQuality switch
        {
            VideoQuality.Standard => 28,
            VideoQuality.High => 21,
            VideoQuality.NearLossless => 16,
            _ => 21
        };

        videoRect = ResolveVideoRect(target);
        var videoInput = BuildVideoInput(videoRect, framerate);
        var audioArguments = BuildAudioArguments(audioSession);
        var gop = Math.Max(framerate, 30);
        var x264Params = $"keyint={gop}:min-keyint={gop}:scenecut=0:force-cfr=1";

        return
            $"{videoInput}{audioArguments}" +
            $"-c:v libx264 -preset veryfast -tune zerolatency -crf {crf} -pix_fmt yuv420p " +
            $"-g {gop} -keyint_min {gop} -sc_threshold 0 -x264-params \"{x264Params}\" " +
            "-flush_packets 1 -muxdelay 0 -muxpreload 0 -flvflags no_duration_filesize -f flv pipe:1";
    }

    private static string BuildAudioArguments(LiveAudioSession? audioSession)
    {
        if (audioSession is null || audioSession.Inputs.Count == 0)
        {
            return "-an ";
        }

        var inputArguments = string.Join(" ", audioSession.Inputs.Select(input =>
            $"-thread_queue_size 512 -f {input.FormatToken} -ar {input.SampleRate} -ac {input.Channels} -i {input.InputUrl}"));

        return audioSession.Inputs.Count switch
        {
            1 => $"{inputArguments} -filter_complex \"[1:a]aformat=sample_rates=48000:channel_layouts=stereo[a]\" -map 0:v:0 -map \"[a]\" -c:a aac -ar 48000 -ac 2 -b:a 192k ",
            _ => $"{inputArguments} -filter_complex \"[1:a][2:a]amix=inputs=2:duration=longest:dropout_transition=0,aformat=sample_rates=48000:channel_layouts=stereo[a]\" -map 0:v:0 -map \"[a]\" -c:a aac -ar 48000 -ac 2 -b:a 192k "
        };
    }

    private static string BuildVideoInput(RectInt32 rect, int framerate) =>
        $"-y -f rawvideo -pix_fmt bgra -framerate {framerate} -video_size {rect.Width}x{rect.Height} -i - ";

    private static RectInt32 ResolveVideoRect(CaptureTargetDefinition target) =>
        target.Kind switch
        {
            CaptureTargetKind.Display => NormalizeVideoRect(target.Bounds ?? new RectInt32(0, 0, 1920, 1080)),
            CaptureTargetKind.Region => NormalizeVideoRect(target.Region ?? new RectInt32(100, 100, 1280, 720)),
            CaptureTargetKind.Window when target.WindowHandle != 0 => NormalizeVideoRect(WindowCaptureUtility.GetWindowCaptureRect(target)),
            CaptureTargetKind.Window => NormalizeVideoRect(target.Bounds ?? new RectInt32(0, 0, 1280, 720)),
            _ => NormalizeVideoRect(new RectInt32(0, 0, 1920, 1080))
        };

    private static RectInt32 NormalizeVideoRect(RectInt32 rect)
    {
        var width = Math.Max(2, rect.Width);
        var height = Math.Max(2, rect.Height);

        if ((width & 1) != 0)
        {
            width--;
        }

        if ((height & 1) != 0)
        {
            height--;
        }

        return new RectInt32(rect.X, rect.Y, width, height);
    }

    private static int ResolveFramerate(FrameRateMode mode) => mode switch
    {
        FrameRateMode.Fps30 => 30,
        FrameRateMode.Fps60 => 60,
        FrameRateMode.MatchDisplay => 60,
        _ => 60
    };

    private async Task PumpCaptureFramesAsync(
        Stream outputStream,
        CaptureTargetDefinition target,
        RectInt32 videoRect,
        StreamingOptions options,
        CancellationToken cancellationToken)
    {
        var framerate = ResolveFramerate(options.FrameRateMode);
        var frameIntervalTicks = Stopwatch.Frequency / (double)framerate;
        var frameBuffer = new byte[videoRect.Width * videoRect.Height * 4];
        var lastGoodFrame = new byte[frameBuffer.Length];
        var hasLastGoodFrame = false;
        var startedAt = Stopwatch.GetTimestamp();
        long emittedFrames = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            var frameStartedAt = Stopwatch.GetTimestamp();
            var frameToWrite = lastGoodFrame;

            try
            {
                var frameBytes = CaptureFrameBytes(target, videoRect, frameBuffer);
                Buffer.BlockCopy(frameBytes, 0, lastGoodFrame, 0, frameBytes.Length);
                hasLastGoodFrame = true;
                Interlocked.Increment(ref _capturedFrames);
                _latestCaptureFailure = null;
                frameToWrite = frameBytes;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _latestCaptureFailure = ex.Message;
            }

            if (hasLastGoodFrame)
            {
                var expectedFrames = Math.Max(
                    emittedFrames + 1,
                    (long)Math.Floor((frameStartedAt - startedAt) / frameIntervalTicks) + 1);

                while (emittedFrames < expectedFrames)
                {
                    await outputStream.WriteAsync(frameToWrite, cancellationToken);
                    emittedFrames++;
                }
            }

            var nextFrameDue = startedAt + (long)Math.Ceiling((emittedFrames + 1) * frameIntervalTicks);
            var delay = Stopwatch.GetElapsedTime(frameStartedAt, nextFrameDue);
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    private byte[] CaptureFrameBytes(CaptureTargetDefinition target, RectInt32 videoRect, byte[] reusableBuffer)
    {
        using var frame = CaptureFrameBitmap(target, videoRect);
        var bitmapData = frame.LockBits(
            new Rectangle(0, 0, frame.Width, frame.Height),
            ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb);

        try
        {
            Marshal.Copy(bitmapData.Scan0, reusableBuffer, 0, reusableBuffer.Length);
            return reusableBuffer;
        }
        finally
        {
            frame.UnlockBits(bitmapData);
        }
    }

    private Bitmap CaptureFrameBitmap(CaptureTargetDefinition target, RectInt32 videoRect) =>
        target.Kind == CaptureTargetKind.Window && target.WindowHandle != 0
            ? CaptureWindowFrameBitmap(target.WindowHandle, videoRect)
            : WindowCaptureUtility.CaptureScreenArea(videoRect);

    private Bitmap CaptureWindowFrameBitmap(nint hwnd, RectInt32 videoRect)
    {
        if (WindowCaptureUtility.IsWindowCurrentlyUnavailable(hwnd))
        {
            throw new InvalidOperationException("Window is currently unavailable for capture.");
        }

        using var source = WindowCaptureUtility.CaptureWindow(hwnd, videoRect, preferPrintWindow: false);
        if (source.Width == videoRect.Width && source.Height == videoRect.Height)
        {
            return (Bitmap)source.Clone();
        }

        var canvas = new Bitmap(videoRect.Width, videoRect.Height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(canvas);
        graphics.Clear(Color.Black);
        graphics.DrawImage(source, new Rectangle(0, 0, videoRect.Width, videoRect.Height));
        return canvas;
    }

    private static async Task<bool> WaitForExitWithinAsync(
        Process process,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return process.HasExited;
        }
    }

    private sealed class LiveAudioSession : IAsyncDisposable
    {
        private readonly List<AudioTcpCapture> _captures;

        private LiveAudioSession(List<AudioTcpCapture> captures)
        {
            _captures = captures;
        }

        public IReadOnlyList<AudioInputDescriptor> Inputs => _captures.Select(capture => capture.Descriptor).ToList();

        public static Task<LiveAudioSession?> StartAsync(AudioMode audioMode, CancellationToken cancellationToken)
        {
            if (audioMode == AudioMode.None)
            {
                return Task.FromResult<LiveAudioSession?>(null);
            }

            var captures = new List<AudioTcpCapture>();

            if (audioMode is AudioMode.Microphone or AudioMode.Mixed)
            {
                var microphoneCapture = AudioTcpCapture.CreateMicrophoneCapture();
                if (microphoneCapture is not null)
                {
                    captures.Add(microphoneCapture);
                }
            }

            if (audioMode is AudioMode.System or AudioMode.Mixed)
            {
                var loopbackCapture = AudioTcpCapture.CreateLoopbackCapture();
                if (loopbackCapture is not null)
                {
                    captures.Add(loopbackCapture);
                }
            }

            foreach (var capture in captures)
            {
                cancellationToken.ThrowIfCancellationRequested();
                capture.Start();
            }

            return Task.FromResult<LiveAudioSession?>(captures.Count == 0 ? null : new LiveAudioSession(captures));
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var capture in _captures)
            {
                await capture.DisposeAsync();
            }
        }
    }

    private sealed record AudioInputDescriptor(
        string InputUrl,
        string FormatToken,
        int SampleRate,
        int Channels);

    private sealed class AudioTcpCapture : IAsyncDisposable
    {
        private readonly IWaveIn _capture;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _acceptCts = new();
        private readonly TaskCompletionSource _stopCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _streamGate = new();

        private Task? _acceptLoopTask;
        private TcpClient? _client;
        private NetworkStream? _networkStream;
        private bool _stopped;

        private AudioTcpCapture(IWaveIn capture, int port)
        {
            _capture = capture;
            _listener = new TcpListener(IPAddress.Loopback, port);
            Descriptor = new AudioInputDescriptor(
                $"tcp://127.0.0.1:{port}",
                ResolveFormatToken(capture.WaveFormat),
                capture.WaveFormat.SampleRate,
                capture.WaveFormat.Channels);

            _capture.DataAvailable += OnDataAvailable;
            _capture.RecordingStopped += OnRecordingStopped;
        }

        public AudioInputDescriptor Descriptor { get; }

        public static AudioTcpCapture? CreateMicrophoneCapture()
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
                return device is null
                    ? null
                    : new AudioTcpCapture(new WasapiCapture(device), GetFreeLoopbackPort());
            }
            catch
            {
                return null;
            }
        }

        public static AudioTcpCapture? CreateLoopbackCapture()
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                return device is null
                    ? null
                    : new AudioTcpCapture(new WasapiLoopbackCapture(device), GetFreeLoopbackPort());
            }
            catch
            {
                return null;
            }
        }

        public void Start()
        {
            _listener.Start();
            _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_acceptCts.Token), _acceptCts.Token);
            _capture.StartRecording();
        }

        public async ValueTask DisposeAsync()
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;

            try
            {
                _acceptCts.Cancel();
                _listener.Stop();
            }
            catch
            {
            }

            try
            {
                _capture.StopRecording();
            }
            catch
            {
                lock (_streamGate)
                {
                    _networkStream?.Dispose();
                    _client?.Dispose();
                    _networkStream = null;
                    _client = null;
                }

                _capture.Dispose();
                _stopCompletion.TrySetResult();
            }

            if (_acceptLoopTask is not null)
            {
                try
                {
                    await _acceptLoopTask;
                }
                catch
                {
                }
            }

            await _stopCompletion.Task;
            _acceptCts.Dispose();
        }

        private async Task AcceptLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient? client = null;

                try
                {
                    client = await _listener.AcceptTcpClientAsync(cancellationToken);
                    client.NoDelay = true;

                    lock (_streamGate)
                    {
                        _networkStream?.Dispose();
                        _client?.Dispose();
                        _client = client;
                        _networkStream = client.GetStream();
                    }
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

        private void OnDataAvailable(object? sender, WaveInEventArgs e)
        {
            lock (_streamGate)
            {
                if (_networkStream is null)
                {
                    return;
                }

                try
                {
                    _networkStream.Write(e.Buffer, 0, e.BytesRecorded);
                    _networkStream.Flush();
                }
                catch
                {
                    _networkStream.Dispose();
                    _client?.Dispose();
                    _networkStream = null;
                    _client = null;
                }
            }
        }

        private void OnRecordingStopped(object? sender, StoppedEventArgs e)
        {
            lock (_streamGate)
            {
                _networkStream?.Dispose();
                _client?.Dispose();
                _networkStream = null;
                _client = null;
            }

            _capture.DataAvailable -= OnDataAvailable;
            _capture.RecordingStopped -= OnRecordingStopped;
            _capture.Dispose();
            _stopCompletion.TrySetResult();
        }

        private static string ResolveFormatToken(WaveFormat waveFormat) =>
            waveFormat.Encoding switch
            {
                WaveFormatEncoding.Pcm => waveFormat.BitsPerSample switch
                {
                    8 => "u8",
                    16 => "s16le",
                    24 => "s24le",
                    32 => "s32le",
                    _ => "s16le"
                },
                WaveFormatEncoding.IeeeFloat => waveFormat.BitsPerSample switch
                {
                    64 => "f64le",
                    _ => "f32le"
                },
                WaveFormatEncoding.Extensible => waveFormat.BitsPerSample switch
                {
                    64 => "f64le",
                    32 => "f32le",
                    24 => "s24le",
                    16 => "s16le",
                    _ => "s16le"
                },
                _ => "s16le"
            };

        private static int GetFreeLoopbackPort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }
    }
}
