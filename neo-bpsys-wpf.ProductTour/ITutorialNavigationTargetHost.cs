namespace neo_bpsys_wpf.ProductTour;

/// <summary>Reveals navigation content before a product tour resolves its visual target.</summary>
public interface ITutorialNavigationTargetHost
{
    /// <summary>Prepares the matching navigation item for visual lookup.</summary>
    /// <param name="targetKey">The page type, route tag, item ID, or displayed navigation text.</param>
    bool EnsureNavigationTargetVisible(string targetKey);
}
