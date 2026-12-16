#nullable enable

namespace neo_bpsys_wpf.Controls.Modern.Frame;

/// <summary>Provides page level lifecycle notifications for navigation through a <see cref="ModernFrame"/>.</summary>
public interface IModernFrameNavigationAware
{
    /// <summary>Called on the current page before navigation is committed; set <see cref="ModernFrameNavigatingEventArgs.Cancel"/> to cancel it.</summary>
    /// <param name="args">The requested destination, parameter, mode, and transition.</param>
    void OnNavigatingFrom(ModernFrameNavigatingEventArgs args);

    /// <summary>Called on the previous page after navigation has been accepted.</summary>
    /// <param name="args">The accepted destination, parameter, mode, and transition.</param>
    void OnNavigatedFrom(ModernFrameNavigationEventArgs args);

    /// <summary>Called on the destination page after its content is loaded and the transition is complete.</summary>
    /// <param name="args">The destination, parameter, mode, and transition.</param>
    void OnNavigatedTo(ModernFrameNavigationEventArgs args);
}
