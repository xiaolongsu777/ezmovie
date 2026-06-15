using ezmovie.Core.Models;

namespace ezmovie.Core.Services;

public interface IStreamCodeService
{
    string Encode(StreamCodePayload payload);

    bool TryDecode(string streamCode, out StreamCodePayload? payload);
}
