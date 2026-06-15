using System.Text.Json;
using ezmovie.Core.Models;
using ezmovie.Core.Services;

namespace ezmovie.Infrastructure.Streaming;

public sealed class StreamCodeService : IStreamCodeService
{
    private const string Prefix = "EZM-";

    public string Encode(StreamCodePayload payload)
    {
        var json = JsonSerializer.Serialize(payload);
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        var base64 = Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

        return Prefix + base64;
    }

    public bool TryDecode(string streamCode, out StreamCodePayload? payload)
    {
        payload = null;
        if (!streamCode.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var encoded = streamCode[Prefix.Length..]
                .Replace('-', '+')
                .Replace('_', '/');

            var padding = 4 - encoded.Length % 4;
            if (padding is > 0 and < 4)
            {
                encoded = encoded.PadRight(encoded.Length + padding, '=');
            }

            var bytes = Convert.FromBase64String(encoded);
            payload = JsonSerializer.Deserialize<StreamCodePayload>(bytes);
            return payload is not null;
        }
        catch
        {
            return false;
        }
    }
}
