using ezmovie.Core.Enums;

namespace ezmovie.Core.Models;

public sealed record StreamSessionInfo(
    string LocalIp,
    int Port,
    string RoomId,
    string Url,
    string StreamCode,
    StreamDelayMode DelayMode,
    int DelaySeconds);
