using ezmovie.Core.Services;

namespace ezmovie.Infrastructure.Overlay;

public sealed class OverlayCoordinator : IOverlayCoordinator
{
    public bool SupportsWindowHighlighting => true;

    public bool SupportsRegionSelection => true;
}
