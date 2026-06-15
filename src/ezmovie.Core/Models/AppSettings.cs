using ezmovie.Core.Enums;

namespace ezmovie.Core.Models;

public sealed record AppSettings
{
    public string SaveDirectory { get; init; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "ezmovie");

    public ImageFileFormat ScreenshotFormat { get; init; } = ImageFileFormat.Png;

    public AudioMode DefaultAudioMode { get; init; } = AudioMode.None;

    public VideoQuality DefaultVideoQuality { get; init; } = VideoQuality.High;

    public FrameRateMode DefaultFrameRateMode { get; init; } = FrameRateMode.Fps60;

    public bool IncludeCursor { get; init; } = true;

    public StreamDelayMode DefaultStreamDelayMode { get; init; } = StreamDelayMode.ZeroLatency;
}
