namespace ezmovie.Core.Models;

public sealed record TimedStreamChunk(
    byte[] Data,
    DateTimeOffset PublishedAt,
    bool IsHeaderChunk);
