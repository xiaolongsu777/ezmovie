using ezmovie.Core.Enums;
using ezmovie.Core.Models;
using ezmovie.Core.Services;
using NAudio.CoreAudioApi;

namespace ezmovie.Infrastructure.Audio;

public sealed class AudioService : IAudioService
{
    private static readonly IReadOnlyList<AudioMode> Modes =
    [
        AudioMode.None,
        AudioMode.Microphone,
        AudioMode.System,
        AudioMode.Mixed
    ];

    public IReadOnlyList<AudioMode> GetSupportedModes() => Modes;

    public Task<string?> GetDefaultMicrophoneNameAsync(CancellationToken cancellationToken = default)
    {
        using var enumerator = new MMDeviceEnumerator();
        var microphone = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
        return Task.FromResult<string?>(microphone?.FriendlyName);
    }

    public Task<IReadOnlyList<AudioDeviceInfo>> GetMicrophonesAsync(CancellationToken cancellationToken = default)
    {
        using var enumerator = new MMDeviceEnumerator();
        var defaultId = TryGetDefaultDeviceId(enumerator, DataFlow.Capture);
        var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
            .Select(device => new AudioDeviceInfo(device.ID, device.FriendlyName, device.ID == defaultId))
            .ToList();

        return Task.FromResult<IReadOnlyList<AudioDeviceInfo>>(devices);
    }

    public Task<IReadOnlyList<AudioDeviceInfo>> GetRenderDevicesAsync(CancellationToken cancellationToken = default)
    {
        using var enumerator = new MMDeviceEnumerator();
        var defaultId = TryGetDefaultDeviceId(enumerator, DataFlow.Render);
        var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
            .Select(device => new AudioDeviceInfo(device.ID, device.FriendlyName, device.ID == defaultId))
            .ToList();

        return Task.FromResult<IReadOnlyList<AudioDeviceInfo>>(devices);
    }

    private static string? TryGetDefaultDeviceId(MMDeviceEnumerator enumerator, DataFlow dataFlow)
    {
        try
        {
            return enumerator.GetDefaultAudioEndpoint(dataFlow, Role.Multimedia)?.ID;
        }
        catch
        {
            return null;
        }
    }
}
