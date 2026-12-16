namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>Provides data for a request to navigate back from a ModernNavigationView.</summary>
public sealed class ModernNavigationViewBackRequestedEventArgs : EventArgs
{
    /// <summary>Gets or sets whether a subscriber handled the request.</summary>
    public bool Handled { get; set; }
}
