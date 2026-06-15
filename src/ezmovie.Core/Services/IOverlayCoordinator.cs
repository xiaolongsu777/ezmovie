namespace ezmovie.Core.Services;

public interface IOverlayCoordinator
{
    bool SupportsWindowHighlighting { get; }

    bool SupportsRegionSelection { get; }
}
