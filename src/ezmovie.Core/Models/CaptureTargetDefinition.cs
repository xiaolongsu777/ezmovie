using ezmovie.Core.Enums;

namespace ezmovie.Core.Models;

public sealed record CaptureTargetDefinition(
    CaptureTargetKind Kind,
    string DisplayName,
    string? DisplayId = null,
    nint WindowHandle = 0,
    RectInt32? Region = null,
    RectInt32? Bounds = null);
