using ezmovie.Core.Models;

namespace ezmovie.Core.Services;

public interface IScreenshotService
{
    Task<ScreenshotResult> CaptureAsync(
        CaptureTargetDefinition target,
        ScreenshotOptions options,
        CancellationToken cancellationToken = default);
}
