#nullable enable

using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Media;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

internal sealed class ModernNavigationViewItemPresenterAutomationPeer(FrameworkElement owner)
    : FrameworkElementAutomationPeer(owner), ISelectionItemProvider, IExpandCollapseProvider
{
    public override object? GetPattern(PatternInterface patternInterface)
    {
        if (patternInterface == PatternInterface.SelectionItem)
            return this;
        if (patternInterface == PatternInterface.ExpandCollapse && Entry?.HasChildren == true)
            return this;
        return base.GetPattern(patternInterface);
    }

    protected override string GetNameCore() => Entry?.DisplayText ?? base.GetNameCore();

    protected override string GetClassNameCore() => nameof(ModernNavigationViewItem);

    protected override AutomationControlType GetAutomationControlTypeCore() =>
        FindNavigationView()?.PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top
            ? AutomationControlType.TabItem
            : AutomationControlType.ListItem;

    bool ISelectionItemProvider.IsSelected => Entry?.IsSelected == true;

    IRawElementProviderSimple ISelectionItemProvider.SelectionContainer
    {
        get
        {
            var view = FindNavigationView();
            var peer = view is null ? null : UIElementAutomationPeer.CreatePeerForElement(view);
            return peer is null ? null! : ProviderFromPeer(peer);
        }
    }

    void ISelectionItemProvider.AddToSelection() => SelectEntry();

    void ISelectionItemProvider.RemoveFromSelection()
    {
        EnsureEnabled();
        if (Entry is { IsSelected: true } && FindNavigationView() is { } view)
            view.SelectedItem = null;
    }

    void ISelectionItemProvider.Select() => SelectEntry();

    ExpandCollapseState IExpandCollapseProvider.ExpandCollapseState => Entry is not { HasChildren: true } entry
        ? ExpandCollapseState.LeafNode
        : entry.IsExpanded ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;

    void IExpandCollapseProvider.Collapse()
    {
        EnsureEnabled();
        if (Entry is { HasChildren: true } entry)
            entry.IsExpanded = false;
    }

    void IExpandCollapseProvider.Expand()
    {
        EnsureEnabled();
        if (Entry is { HasChildren: true } entry)
            entry.IsExpanded = true;
    }

    private ModernNavigationEntry? Entry => (Owner as FrameworkElement)?.DataContext as ModernNavigationEntry;

    private void SelectEntry()
    {
        EnsureEnabled();
        if (Entry is { IsEnabled: true } entry && FindNavigationView() is { } view)
            view.NavigateEntryCommand.Execute(entry);
    }

    private void EnsureEnabled()
    {
        if (Owner is UIElement { IsEnabled: false }
            || Entry is { IsEnabled: false }
            || Entry?.SourceItem is UIElement { IsEnabled: false })
            throw new ElementNotEnabledException();
    }

    private ModernNavigationView? FindNavigationView()
    {
        if (Entry?.NavigationView is { } owner) return owner;
        var visited = new HashSet<DependencyObject>();
        DependencyObject? current = Owner;
        while (current is not null && visited.Add(current))
        {
            if (current is ModernNavigationView view)
                return view;

            current = VisualTreeHelper.GetParent(current)
                ?? LogicalTreeHelper.GetParent(current)
                ?? (current as FrameworkElement)?.TemplatedParent;
        }

        return null;
    }
}
