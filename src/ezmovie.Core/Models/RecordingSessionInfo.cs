namespace ezmovie.Core.Models;

public sealed record RecordingSessionInfo(
    string OutputPath,
    int ProcessId,
    DateTimeOffset StartedAt,
    string CommandLineSummary);
