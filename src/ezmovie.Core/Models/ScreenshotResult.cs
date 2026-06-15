using ezmovie.Core.Enums;

namespace ezmovie.Core.Models;

public sealed record ScreenshotResult(
    string FilePath,
    CaptureTargetDefinition Target,
    ImageFileFormat Format);
