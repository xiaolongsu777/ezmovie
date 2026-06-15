using ezmovie.Core.Enums;

namespace ezmovie.Core.Models;

public sealed record RecordingOptions(
    string OutputDirectory,
    AudioMode AudioMode,
    VideoQuality VideoQuality,
    FrameRateMode FrameRateMode,
    bool IncludeCursor);
