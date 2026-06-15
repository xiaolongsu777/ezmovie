using ezmovie.Core.Models;

namespace ezmovie.Core.Services;

public interface IRecordingSessionService : IAsyncDisposable
{
    bool IsRecording { get; }

    Task<RecordingSessionInfo> StartAsync(
        CaptureTargetDefinition target,
        RecordingOptions options,
        CancellationToken cancellationToken = default);

    Task StopAsync(CancellationToken cancellationToken = default);
}
