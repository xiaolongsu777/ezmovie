using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ezmovie.Core.Enums;
using ezmovie.Core.Models;
using ezmovie.Core.Services;
using ezmovie.Infrastructure.Capture;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ezmovie.Infrastructure.Encoding;

public sealed class FfmpegRecordingSessionService(
    FfmpegLocator ffmpegLocator) : IRecordingSessionService
{
    private static readonly TimeSpan GracefulStopTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FileReadyTimeout = TimeSpan.FromSeconds(10);

    private Process? _ffmpegProcess;
    private CapturedAudioSession? _audioSession;
    private RecordingSessionInfo? _session;
    private string? _tempVideoPath;
    private string? _finalOutputPath;
    private Task? _videoPumpTask;
    private CancellationTokenSource? _videoPumpCancellation;
    private bool _videoComesFromStandardInput;

    public bool IsRecording => _ffmpegProcess is { HasExited: false };

    public async Task<RecordingSessionInfo> StartAsync(
        CaptureTargetDefinition target,
        RecordingOptions options,
        CancellationToken cancellationToken = default)
    {
        if (IsRecording && _session is not null)
        {
            return _session;
        }

        Directory.CreateDirectory(options.OutputDirectory);
        var ffmpegPath = ffmpegLocator.Resolve();
        var recordingName = $"ezmovie-recording-{DateTime.Now:yyyyMMdd-HHmmss}";
        var finalOutputPath = Path.Combine(options.OutputDirectory, $"{recordingName}.mp4");
        var tempVideoPath = Path.Combine(options.OutputDirectory, $"{recordingName}.video.mp4");

        _audioSession = await CapturedAudioSession.StartAsync(options.AudioMode, cancellationToken);
        _tempVideoPath = tempVideoPath;
        _finalOutputPath = finalOutputPath;

        var arguments = BuildArguments(target, options, tempVideoPath);

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = arguments,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true
        };

        _ffmpegProcess = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start ffmpeg process.");

        if (RequiresWindowFramePump(target))
        {
            var initialRect = WindowCaptureUtility.GetWindowCaptureRect(target);
            _videoComesFromStandardInput = true;
            _videoPumpCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _videoPumpTask = PumpWindowFramesAsync(
                _ffmpegProcess.StandardInput.BaseStream,
                target.WindowHandle,
                initialRect,
                options,
                _videoPumpCancellation.Token);
        }
        else
        {
            _videoComesFromStandardInput = false;
            _videoPumpCancellation = null;
            _videoPumpTask = null;
        }

        _session = new RecordingSessionInfo(
            finalOutputPath,
            _ffmpegProcess.Id,
            DateTimeOffset.Now,
            $"{Path.GetFileName(ffmpegPath)} {arguments}");

        return _session;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_ffmpegProcess is null)
        {
            return;
        }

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

        var ffmpegPath = ffmpegLocator.Resolve();
        var audioSession = _audioSession;
        var tempVideoPath = _tempVideoPath;
        var finalOutputPath = _finalOutputPath;

        if (audioSession is not null)
        {
            await audioSession.DisposeAsync();
        }

        _ffmpegProcess.Dispose();
        _ffmpegProcess = null;
        _audioSession = null;
        _tempVideoPath = null;
        _finalOutputPath = null;
        _videoPumpTask = null;
        _videoComesFromStandardInput = false;
        _videoPumpCancellation?.Dispose();
        _videoPumpCancellation = null;

        if (!string.IsNullOrWhiteSpace(tempVideoPath) && !string.IsNullOrWhiteSpace(finalOutputPath))
        {
            await FinalizeRecordingAsync(ffmpegPath, tempVideoPath, finalOutputPath, audioSession, cancellationToken);
        }

        _session = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    private static string BuildArguments(
        CaptureTargetDefinition target,
        RecordingOptions options,
        string outputPath)
    {
        var framerate = ResolveFramerate(options.FrameRateMode);

        var crf = options.VideoQuality switch
        {
            VideoQuality.Standard => 28,
            VideoQuality.High => 21,
            VideoQuality.NearLossless => 16,
            _ => 21
        };

        var input = BuildVideoInput(target, framerate, options.IncludeCursor);
        return $"{input}-an -c:v libx264 -preset veryfast -crf {crf} -pix_fmt yuv420p -movflags +faststart \"{outputPath}\"";
    }

    private static string BuildVideoInput(CaptureTargetDefinition target, int framerate, bool includeCursor)
    {
        var drawMouse = includeCursor ? 1 : 0;

        return target.Kind switch
        {
            CaptureTargetKind.Display => BuildAreaVideoInput(NormalizeVideoRect(target.Bounds ?? new RectInt32(0, 0, 1920, 1080)), framerate, drawMouse),
            CaptureTargetKind.Region => BuildAreaVideoInput(NormalizeVideoRect(target.Region ?? new RectInt32(100, 100, 1280, 720)), framerate, drawMouse),
            CaptureTargetKind.Window when target.WindowHandle != 0 => BuildWindowPipeVideoInput(NormalizeVideoRect(WindowCaptureUtility.GetWindowCaptureRect(target)), framerate),
            CaptureTargetKind.Window => BuildAreaVideoInput(NormalizeVideoRect(target.Bounds ?? new RectInt32(0, 0, 1280, 720)), framerate, drawMouse),
            _ => BuildAreaVideoInput(NormalizeVideoRect(new RectInt32(0, 0, 1920, 1080)), framerate, drawMouse)
        };
    }

    private async Task FinalizeRecordingAsync(
        string ffmpegPath,
        string tempVideoPath,
        string finalOutputPath,
        CapturedAudioSession? audioSession,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(tempVideoPath))
        {
            return;
        }

        var audioFiles = audioSession?.GetRecordedFiles() ?? [];
        await WaitForFileReadyAsync(tempVideoPath, cancellationToken);

        if (audioFiles.Count == 0)
        {
            await ReplaceFileWhenReadyAsync(tempVideoPath, finalOutputPath, cancellationToken);
            return;
        }

        foreach (var audioFile in audioFiles)
        {
            await WaitForFileReadyAsync(audioFile, cancellationToken);
        }

        var arguments = BuildMuxArguments(tempVideoPath, finalOutputPath, audioFiles);
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = arguments,
            CreateNoWindow = true,
            UseShellExecute = false
        };

        using var muxProcess = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start ffmpeg mux process.");

        await muxProcess.WaitForExitAsync(cancellationToken);

        if (muxProcess.ExitCode == 0 && File.Exists(finalOutputPath))
        {
            TryDeleteFile(tempVideoPath);
            audioSession?.Cleanup();
            return;
        }

        await ReplaceFileWhenReadyAsync(tempVideoPath, finalOutputPath, cancellationToken);
        audioSession?.Cleanup();
    }

    private static string BuildAreaVideoInput(RectInt32 rect, int framerate, int drawMouse) =>
        $"-y -f gdigrab -framerate {framerate} -offset_x {rect.X} -offset_y {rect.Y} -video_size {rect.Width}x{rect.Height} -draw_mouse {drawMouse} -i desktop ";

    private static string BuildWindowPipeVideoInput(RectInt32 rect, int framerate) =>
        $"-y -f rawvideo -pix_fmt bgra -framerate {framerate} -video_size {rect.Width}x{rect.Height} -i - ";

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

    private static bool RequiresWindowFramePump(CaptureTargetDefinition target) =>
        target.Kind == CaptureTargetKind.Window && target.WindowHandle != 0;

    private static int ResolveFramerate(FrameRateMode mode) => mode switch
    {
        FrameRateMode.Fps30 => 30,
        FrameRateMode.Fps60 => 60,
        FrameRateMode.MatchDisplay => 60,
        _ => 60
    };

    private static async Task PumpWindowFramesAsync(
        Stream outputStream,
        nint hwnd,
        RectInt32 initialRect,
        RecordingOptions options,
        CancellationToken cancellationToken)
    {
        var framerate = ResolveFramerate(options.FrameRateMode);
        var frameIntervalTicks = Stopwatch.Frequency / (double)framerate;
        var frameBuffer = new byte[initialRect.Width * initialRect.Height * 4];
        var lastGoodFrame = new byte[frameBuffer.Length];
        var hasLastGoodFrame = true;
        var startedAt = Stopwatch.GetTimestamp();
        long emittedFrames = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            var frameStartedAt = Stopwatch.GetTimestamp();
            var frameToWrite = lastGoodFrame;

            try
            {
                var frameBytes = CaptureWindowFrameBytes(hwnd, initialRect, frameBuffer);
                Buffer.BlockCopy(frameBytes, 0, lastGoodFrame, 0, frameBytes.Length);
                hasLastGoodFrame = true;
                frameToWrite = frameBytes;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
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

    private static byte[] CaptureWindowFrameBytes(nint hwnd, RectInt32 initialRect, byte[] reusableBuffer)
    {
        using var frame = CaptureWindowFrameBitmap(hwnd, initialRect);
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

    private static Bitmap CaptureWindowFrameBitmap(nint hwnd, RectInt32 initialRect)
    {
        if (WindowCaptureUtility.IsWindowCurrentlyUnavailable(hwnd))
        {
            throw new InvalidOperationException("Window is currently unavailable for capture.");
        }

        using var source = WindowCaptureUtility.CaptureWindow(hwnd, initialRect, preferPrintWindow: false);
        if (source.Width == initialRect.Width && source.Height == initialRect.Height)
        {
            return (Bitmap)source.Clone();
        }

        var canvas = new Bitmap(initialRect.Width, initialRect.Height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(canvas);
        graphics.Clear(Color.Black);
        graphics.DrawImage(source, new Rectangle(0, 0, initialRect.Width, initialRect.Height));
        return canvas;
    }

    private static string BuildMuxArguments(
        string tempVideoPath,
        string finalOutputPath,
        IReadOnlyList<string> audioFiles)
    {
        var audioInputs = string.Join(" ", audioFiles.Select(path => $"-i \"{path}\""));
        var amixInputs = string.Concat(Enumerable.Range(1, audioFiles.Count).Select(index => $"[{index}:a]"));

        return audioFiles.Count switch
        {
            1 => $"-y -i \"{tempVideoPath}\" {audioInputs} -filter_complex \"[1:a]aformat=sample_rates=48000:channel_layouts=stereo[a]\" -map 0:v:0 -map \"[a]\" -c:v copy -c:a aac -ar 48000 -ac 2 -b:a 192k -shortest \"{finalOutputPath}\"",
            _ => $"-y -i \"{tempVideoPath}\" {audioInputs} -filter_complex \"{amixInputs}amix=inputs={audioFiles.Count}:duration=longest:dropout_transition=0,aformat=sample_rates=48000:channel_layouts=stereo[a]\" -map 0:v:0 -map \"[a]\" -c:v copy -c:a aac -ar 48000 -ac 2 -b:a 192k -shortest \"{finalOutputPath}\""
        };
    }

    private static async Task ReplaceFileWhenReadyAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        await WaitForFileReadyAsync(sourcePath, cancellationToken);
        TryDeleteFile(destinationPath);
        File.Move(sourcePath, destinationPath, overwrite: true);
    }

    private static void TryDeleteFile(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch
        {
        }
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

    private static async Task WaitForFileReadyAsync(string path, CancellationToken cancellationToken)
    {
        var startedAt = DateTime.UtcNow;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return;
            }
            catch (IOException) when (DateTime.UtcNow - startedAt < FileReadyTimeout)
            {
                await Task.Delay(200, cancellationToken);
            }
            catch (UnauthorizedAccessException) when (DateTime.UtcNow - startedAt < FileReadyTimeout)
            {
                await Task.Delay(200, cancellationToken);
            }
        }
    }
    private sealed class CapturedAudioSession : IAsyncDisposable
    {
        private readonly List<AudioTrackCapture> _captures;

        private CapturedAudioSession(List<AudioTrackCapture> captures)
        {
            _captures = captures;
        }

        public static Task<CapturedAudioSession?> StartAsync(
            AudioMode audioMode,
            CancellationToken cancellationToken)
        {
            if (audioMode == AudioMode.None)
            {
                return Task.FromResult<CapturedAudioSession?>(null);
            }

            var captures = new List<AudioTrackCapture>();

            if (audioMode is AudioMode.Microphone or AudioMode.Mixed)
            {
                var microphoneCapture = AudioTrackCapture.CreateMicrophoneCapture();
                if (microphoneCapture is not null)
                {
                    captures.Add(microphoneCapture);
                }
            }

            if (audioMode is AudioMode.System or AudioMode.Mixed)
            {
                var loopbackCapture = AudioTrackCapture.CreateLoopbackCapture();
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

            return Task.FromResult<CapturedAudioSession?>(
                captures.Count == 0 ? null : new CapturedAudioSession(captures));
        }

        public IReadOnlyList<string> GetRecordedFiles() =>
            _captures
                .Select(capture => capture.OutputPath)
                .Where(File.Exists)
                .ToList();

        public void Cleanup()
        {
            foreach (var capture in _captures)
            {
                capture.Cleanup();
            }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var capture in _captures)
            {
                await capture.DisposeAsync();
            }
        }
    }

    private sealed class AudioTrackCapture : IAsyncDisposable
    {
        private readonly IWaveIn _capture;
        private readonly WaveFileWriter _writer;
        private readonly object _writeLock = new();
        private readonly TaskCompletionSource _stopCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _stopped;

        private AudioTrackCapture(IWaveIn capture, string outputPath)
        {
            _capture = capture;
            OutputPath = outputPath;
            _writer = new WaveFileWriter(outputPath, capture.WaveFormat);

            _capture.DataAvailable += OnDataAvailable;
            _capture.RecordingStopped += OnRecordingStopped;
        }

        public string OutputPath { get; }

        public static AudioTrackCapture? CreateMicrophoneCapture()
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
                return device is null
                    ? null
                    : new AudioTrackCapture(new WasapiCapture(device), BuildTempAudioPath("mic"));
            }
            catch
            {
                return null;
            }
        }

        public static AudioTrackCapture? CreateLoopbackCapture()
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                return device is null
                    ? null
                    : new AudioTrackCapture(new WasapiLoopbackCapture(device), BuildTempAudioPath("sys"));
            }
            catch
            {
                return null;
            }
        }

        public void Start()
        {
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
                _capture.StopRecording();
            }
            catch
            {
                _writer.Dispose();
                _capture.Dispose();
                _stopCompletion.TrySetResult();
            }

            await _stopCompletion.Task;
        }

        public void Cleanup()
        {
            TryDeleteFile(OutputPath);
        }

        private static string BuildTempAudioPath(string suffix) =>
            Path.Combine(Path.GetTempPath(), $"ezmovie-{Guid.NewGuid():N}.{suffix}.wav");

        private void OnDataAvailable(object? sender, WaveInEventArgs e)
        {
            lock (_writeLock)
            {
                _writer.Write(e.Buffer, 0, e.BytesRecorded);
                _writer.Flush();
            }
        }

        private void OnRecordingStopped(object? sender, StoppedEventArgs e)
        {
            lock (_writeLock)
            {
                _writer.Dispose();
            }

            _capture.DataAvailable -= OnDataAvailable;
            _capture.RecordingStopped -= OnRecordingStopped;
            _capture.Dispose();
            _stopCompletion.TrySetResult();
        }
    }
}
