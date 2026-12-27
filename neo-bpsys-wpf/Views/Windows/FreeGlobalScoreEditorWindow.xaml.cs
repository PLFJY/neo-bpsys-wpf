
using System.Windows;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Enums;
using Wpf.Ui.Controls;
namespace neo_bpsys_wpf.Views.Windows;
/// <summary>编辑当前比赛的自由比分。</summary>
public partial class FreeGlobalScoreEditorWindow : FluentWindow
{
    private readonly ISharedDataService _sharedDataService;
    /// <summary>初始化当前比赛的比分编辑窗口。</summary>
    public FreeGlobalScoreEditorWindow(IFrontedLayoutService layoutService, IFrontedRenderer renderer, ISharedDataService sharedDataService)
    {
        _sharedDataService = sharedDataService;
        InitializeComponent();
        DataContext = sharedDataService.CurrentMatch.FreeScore;
    }
    private void CompletedCheckBox_Checked(object sender, RoutedEventArgs e) => _sharedDataService.CurrentMatch.FreeScore.CalculateRoundScore();
    private void HomeSurvivorPreset_Click(object sender, RoutedEventArgs e) => _sharedDataService.CurrentMatch.CurrentGame.HomeTeamCamp = Camp.Sur;
    private void AwaySurvivorPreset_Click(object sender, RoutedEventArgs e) => _sharedDataService.CurrentMatch.CurrentGame.HomeTeamCamp = Camp.Hun;
    private void ResultPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: GameResult result }) return;
        var (sur, hun) = result switch
        {
            GameResult.Escape4 => (5, 0), GameResult.Escape3 => (3, 1),
            GameResult.Tie => (2, 2), GameResult.Out3 => (1, 3), GameResult.Out4 => (0, 5),
            _ => throw new ArgumentOutOfRangeException(nameof(result))
        };
        var score = _sharedDataService.CurrentMatch.FreeScore;
        var homeSur = _sharedDataService.CurrentMatch.CurrentGame.HomeTeamCamp == Camp.Sur;
        score.HomeMinorScore = homeSur ? sur : hun;
        score.AwayMinorScore = homeSur ? hun : sur;
    }
}
