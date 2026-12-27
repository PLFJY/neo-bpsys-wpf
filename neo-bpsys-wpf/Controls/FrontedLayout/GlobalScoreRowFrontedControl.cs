using neo_bpsys_wpf.Core.Abstractions.Services;

using System.Windows.Controls;
using neo_bpsys_wpf.Core.Models.FrontedLayout;
using neo_bpsys_wpf.Core.Services.FrontedLayout;
namespace neo_bpsys_wpf.Controls.FrontedLayout;
/// <summary>显示当前比赛全部半场的比分行。</summary>
[FrontedV3Control("GlobalScoreRow", IsBuiltIn = true)]
public class GlobalScoreRowFrontedControl : FrontedV3ControlBase
{
    /// <inheritdoc />
    protected override void OnInitializeFrontedV3(FrontedV3ControlContext context)
    {
        Content = new ItemsControl { ItemsSource = context.SharedDataService.CurrentMatch.MatchScoreV3.ScoreSnapshotDictionary.Values };
    }
}
