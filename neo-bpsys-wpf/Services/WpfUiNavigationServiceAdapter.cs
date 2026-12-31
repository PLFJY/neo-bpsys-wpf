#nullable enable

using Wpf.Ui;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Controls;

namespace neo_bpsys_wpf.Services;

/// <summary>
/// Keeps page-navigation calls available to plugins compiled against WPF-UI while routing through the app-owned navigation service.
/// </summary>
/// <param name="navigationService">The application navigation service.</param>
public sealed class WpfUiNavigationServiceAdapter(IBackendNavigationService navigationService) : INavigationService
{
    /// <inheritdoc />
    public INavigationView GetNavigationControl() =>
        throw new NotSupportedException("The application navigation host is ModernNavigationView and does not expose WPF-UI INavigationView.");

    /// <inheritdoc />
    public void SetNavigationControl(INavigationView navigation) =>
        throw new NotSupportedException("Attach ModernNavigationView through IBackendNavigationService.AttachNavigationHost.");

    /// <inheritdoc />
    public bool Navigate(Type pageType) => navigationService.Navigate(pageType);

    /// <inheritdoc />
    public bool Navigate(Type pageType, object? dataContext) => navigationService.Navigate(pageType, dataContext);

    /// <inheritdoc />
    public bool Navigate(string pageTag) => navigationService.Navigate(pageTag);

    /// <inheritdoc />
    public bool Navigate(string pageTag, object? dataContext) => navigationService.Navigate(pageTag, dataContext);

    /// <inheritdoc />
    public bool GoBack() => navigationService.GoBack();

    /// <inheritdoc />
    public bool NavigateWithHierarchy(Type pageType) => navigationService.NavigateWithHierarchy(pageType);

    /// <inheritdoc />
    public bool NavigateWithHierarchy(Type pageType, object? dataContext) =>
        navigationService.NavigateWithHierarchy(pageType, dataContext);
}
