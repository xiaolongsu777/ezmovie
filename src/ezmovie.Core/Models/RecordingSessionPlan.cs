using ezmovie.Core.Enums;

namespace ezmovie.Core.Models;

public sealed record RecordingSessionPlan(
    CaptureMode Mode,
    CaptureTargetDefinition Target,
    AudioMode AudioMode,
    FrameRateMode FrameRateMode,
    VideoQuality VideoQuality,
    bool IncludeCursor,
    string Summary);
