using ezmovie.Core.Models;

namespace ezmovie.Core.Services;

public interface IStreamingService : IAsyncDisposable
{
    Task<StreamSessionInfo> StartAsync(StreamingOptions options, CancellationToken cancellationToken = default);

    ValueTask<Stream> OpenPublishStreamAsync(CancellationToken cancellationToken = default);

    Task StopAsync(CancellationToken cancellationToken = default);
}
