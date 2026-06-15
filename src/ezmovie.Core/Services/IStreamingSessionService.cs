using ezmovie.Core.Models;

namespace ezmovie.Core.Services;

public interface IStreamingSessionService : IAsyncDisposable
{
    bool IsStreaming { get; }

    Task StartAsync(
        CaptureTargetDefinition target,
        StreamingOptions options,
        StreamSessionInfo sessionInfo,
        CancellationToken cancellationToken = default);

    Task StopAsync(CancellationToken cancellationToken = default);
}
