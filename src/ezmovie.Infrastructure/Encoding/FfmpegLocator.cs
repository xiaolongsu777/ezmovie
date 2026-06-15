namespace ezmovie.Infrastructure.Encoding;

public sealed class FfmpegLocator
{
    private readonly string[] _candidates =
    [
        Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe"),
        Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg", "ffmpeg.exe"),
        Path.Combine(Directory.GetCurrentDirectory(), "tools", "ffmpeg", "ffmpeg.exe")
    ];

    public string Resolve()
    {
        foreach (var candidate in _candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var segment in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var ffmpegPath = Path.Combine(segment.Trim(), "ffmpeg.exe");
            if (File.Exists(ffmpegPath))
            {
                return ffmpegPath;
            }
        }

        throw new FileNotFoundException(
            "ffmpeg.exe was not found. Install FFmpeg or place it under tools/ffmpeg/ffmpeg.exe.");
    }
}
