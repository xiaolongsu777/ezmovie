using ezmovie.Core.Models;

namespace ezmovie.Core.Services;

public interface IEncoderService
{
    RecordingSessionPlan BuildRecordingPlan(CaptureTargetDefinition target, RecordingOptions options);
}
