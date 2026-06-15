using ezmovie.Core.Enums;
using ezmovie.Core.Models;
using ezmovie.Core.Services;

namespace ezmovie.Infrastructure.Encoding;

public sealed class FfmpegCommandBuilder : IEncoderService
{
    public RecordingSessionPlan BuildRecordingPlan(CaptureTargetDefinition target, RecordingOptions options)
    {
        var fps = options.FrameRateMode switch
        {
            FrameRateMode.Fps30 => "30 FPS",
            FrameRateMode.Fps60 => "60 FPS",
            FrameRateMode.MatchDisplay => "跟随屏幕刷新率",
            _ => "未知帧率"
        };

        var quality = options.VideoQuality switch
        {
            VideoQuality.Standard => "标准",
            VideoQuality.High => "高质量",
            VideoQuality.NearLossless => "近无损",
            _ => "未知画质"
        };

        var audio = options.AudioMode switch
        {
            AudioMode.None => "无",
            AudioMode.Microphone => "麦克风",
            AudioMode.System => "系统声音",
            AudioMode.Mixed => "麦克风 + 系统声音",
            _ => "未知"
        };

        var summary =
            $"目标={target.DisplayName}; 音频={audio}; " +
            $"帧率={fps}; 画质={quality}; 鼠标={(options.IncludeCursor ? "显示" : "隐藏")}; " +
            $"输出={options.OutputDirectory}";

        return new RecordingSessionPlan(
            CaptureMode.Recording,
            target,
            options.AudioMode,
            options.FrameRateMode,
            options.VideoQuality,
            options.IncludeCursor,
            summary);
    }
}
