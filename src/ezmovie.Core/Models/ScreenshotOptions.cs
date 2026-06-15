using ezmovie.Core.Enums;

namespace ezmovie.Core.Models;

public sealed record ScreenshotOptions(
    string OutputDirectory,
    ImageFileFormat ImageFormat);
