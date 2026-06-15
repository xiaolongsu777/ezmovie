using ezmovie.Core.Models;

namespace ezmovie.Core.Services;

public interface ICaptureService
{
    Task<IReadOnlyList<CaptureTargetDefinition>> GetAvailableDisplaysAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CaptureTargetDefinition>> GetAvailableWindowsAsync(CancellationToken cancellationToken = default);

    Task<CaptureTargetDefinition?> GetInteractiveRegionAsync(CancellationToken cancellationToken = default);
}
