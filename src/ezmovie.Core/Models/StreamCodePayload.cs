namespace ezmovie.Core.Models;

public sealed record StreamCodePayload(
    string IpAddress,
    int Port,
    string RoomId);
