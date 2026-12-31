#nullable enable

using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Media;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

internal sealed class ModernNavigationViewAutomationPeer(ModernNavigationView owner)
    : FrameworkElementAutomationPeer(owner), ISelectionProvider
{
    public override object? GetPattern(PatternInterface patternInterface) =>
        patternInterface == PatternInterface.Selection ? this : base.GetPattern(patternInterface);

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;

    protected override string GetClassNameCore() => nameof(ModernNavigationView);

    bool ISelectionProvider.CanSelectMultiple => false;

    bool ISelectionProvider.IsSelectionRequired => false;

    IRawElementProviderSimple[] ISelectionProvider.GetSelection()
    {
        if (Owner is not ModernNavigationView view || view.SelectedItem is not { } selectedItem ||
            view.ContainerFromMenuItem(selectedItem) is not System.Windows.DependencyObject container)
        {
            return [];
        }

        if (container is UIElement containerElement
            && UIElementAutomationPeer.CreatePeerForElement(containerElement) is { } containerPeer
            && containerPeer.GetPattern(PatternInterface.SelectionItem) is ISelectionItemProvider)
        {
            return GetProvider(containerPeer);
        }

        return [];
    }

    private IRawElementProviderSimple[] GetProvider(AutomationPeer peer)
    {
        var provider = ProviderFromPeer(peer);
        return provider is null ? [] : [provider];
    }

}
