using ezmovie.Core.Enums;

namespace ezmovie.Core.Models;

public sealed record StreamingOptions(
    AudioMode AudioMode,
    VideoQuality VideoQuality,
    FrameRateMode FrameRateMode,
    bool IncludeCursor,
    StreamDelayMode DelayMode,
    int PreferredPort = 18333);
