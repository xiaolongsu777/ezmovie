using ezmovie.Core.Enums;
using ezmovie.Core.Models;

namespace ezmovie.Core.Services;

public interface IAudioService
{
    IReadOnlyList<AudioMode> GetSupportedModes();

    Task<string?> GetDefaultMicrophoneNameAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AudioDeviceInfo>> GetMicrophonesAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AudioDeviceInfo>> GetRenderDevicesAsync(CancellationToken cancellationToken = default);
}
