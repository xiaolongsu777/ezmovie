using System.Drawing.Imaging;
using ezmovie.Core.Enums;
using ezmovie.Core.Models;
using ezmovie.Core.Services;

namespace ezmovie.Infrastructure.Capture;

public sealed class ScreenshotService : IScreenshotService
{
    public Task<ScreenshotResult> CaptureAsync(
        CaptureTargetDefinition target,
        ScreenshotOptions options,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(options.OutputDirectory);
        var extension = options.ImageFormat == ImageFileFormat.Png ? "png" : "jpg";
        var filePath = Path.Combine(
            options.OutputDirectory,
            $"ezmovie-screenshot-{DateTime.Now:yyyyMMdd-HHmmss}.{extension}");

        using var bitmap = target.Kind == CaptureTargetKind.Window && target.WindowHandle != 0
            ? WindowCaptureUtility.CaptureWindow(target)
            : WindowCaptureUtility.CaptureScreenArea(GetCaptureRect(target));

        var format = options.ImageFormat == ImageFileFormat.Png ? ImageFormat.Png : ImageFormat.Jpeg;
        bitmap.Save(filePath, format);

        return Task.FromResult(new ScreenshotResult(filePath, target, options.ImageFormat));
    }

    private static RectInt32 GetCaptureRect(CaptureTargetDefinition target)
    {
        if (target.Region is { } region)
        {
            return region;
        }

        if (target.Bounds is { } bounds)
        {
            return bounds;
        }

        return new RectInt32(0, 0, 1920, 1080);
    }

}
