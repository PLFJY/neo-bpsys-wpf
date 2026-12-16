#nullable enable

using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;

namespace neo_bpsys_wpf.Controls.Modern.SplitView;

internal sealed class ModernSplitViewAutomationPeer(ModernSplitView owner)
    : FrameworkElementAutomationPeer(owner), IExpandCollapseProvider
{
    public override object? GetPattern(PatternInterface patternInterface) =>
        patternInterface == PatternInterface.ExpandCollapse ? this : base.GetPattern(patternInterface);

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;

    protected override string GetClassNameCore() => nameof(ModernSplitView);

    protected override string GetNameCore() =>
        AutomationProperties.GetName(Owner) is { Length: > 0 } name ? name : base.GetNameCore();

    ExpandCollapseState IExpandCollapseProvider.ExpandCollapseState =>
        ((ModernSplitView)Owner).IsPaneOpen ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;

    void IExpandCollapseProvider.Collapse() => ((ModernSplitView)Owner).SetCurrentValue(
        ModernSplitView.IsPaneOpenProperty,
        false);

    void IExpandCollapseProvider.Expand() => ((ModernSplitView)Owner).SetCurrentValue(
        ModernSplitView.IsPaneOpenProperty,
        true);

    internal void RaiseExpandCollapseStateChanged(bool oldIsPaneOpen, bool newIsPaneOpen) =>
        RaisePropertyChangedEvent(
            ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty,
            oldIsPaneOpen ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed,
            newIsPaneOpen ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed);
}
