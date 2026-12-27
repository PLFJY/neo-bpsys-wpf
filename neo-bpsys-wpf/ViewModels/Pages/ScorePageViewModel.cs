using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Models;
using neo_bpsys_wpf.Helpers;
using System.Collections.ObjectModel;
using System.ComponentModel;
using Team = neo_bpsys_wpf.Core.Models.Team;
using WPFLocalizeExtension.Engine;
using neo_bpsys_wpf.Views.Windows;
using System.Windows;

namespace neo_bpsys_wpf.ViewModels.Pages;

/// <summary>
/// 比分预览行数据，用于在比分页面表格中展示单场/半场信息。
/// </summary>
public sealed class ScorePreviewRow
{
    /// <summary>
    /// 构造比分预览行数据。
    /// </summary>
    public ScorePreviewRow(
        string gameLabel,
        string halfLabel,
        GameProgress progress,
        string progressText,
        string resultText,
        string homeCampText,
        string awayCampText,
        string homeMinorScoreText,
        string awayMinorScoreText,
        string homeTotalMinorScoreText,
        string awayTotalMinorScoreText,
        bool hasResult,
        bool isCurrentProgress,
        string rowStatusText,
        string homeTeamName,
        string awayTeamName)
    {
        GameLabel = gameLabel;
        HalfLabel = halfLabel;
        Progress = progress;
        ProgressText = progressText;
        ResultText = resultText;
        HomeCampText = homeCampText;
        AwayCampText = awayCampText;
        HomeMinorScoreText = homeMinorScoreText;
        AwayMinorScoreText = awayMinorScoreText;
        HomeTotalMinorScoreText = homeTotalMinorScoreText;
        AwayTotalMinorScoreText = awayTotalMinorScoreText;
        HasResult = hasResult;
        IsCurrentProgress = isCurrentProgress;
        RowStatusText = rowStatusText;
        HomeTeamName = homeTeamName;
        AwayTeamName = awayTeamName;
    }

    /// <summary>比赛标签（如"第 1 局"）。</summary>
    public string GameLabel { get; }

    /// <summary>半场标签（"上半场" / "下半场"）。</summary>
    public string HalfLabel { get; }

    /// <summary>比赛进度。</summary>
    public GameProgress Progress { get; }

    /// <summary>进度文本。</summary>
    public string ProgressText { get; }

    /// <summary>结果文本。</summary>
    public string ResultText { get; }

    /// <summary>主队阵营文本。</summary>
    public string HomeCampText { get; }

    /// <summary>客队阵营文本。</summary>
    public string AwayCampText { get; }

    /// <summary>主队小分文本。</summary>
    public string HomeMinorScoreText { get; }

    /// <summary>客队小分文本。</summary>
    public string AwayMinorScoreText { get; }

    /// <summary>截至该行半场的主队累计小分文本。</summary>
    public string HomeTotalMinorScoreText { get; }

    /// <summary>截至该行半场的客队累计小分文本。</summary>
    public string AwayTotalMinorScoreText { get; }

    /// <summary>是否有结果。</summary>
    public bool HasResult { get; }

    /// <summary>是否为当前进度。</summary>
    public bool IsCurrentProgress { get; }

    /// <summary>行状态文本。</summary>
    public string RowStatusText { get; }

    /// <summary>主队名称。</summary>
    public string HomeTeamName { get; }

    /// <summary>客队名称。</summary>
    public string AwayTeamName { get; }
}


 /// <summary>基于当前比赛维护比分的页面模型。</summary>
public partial class ScorePageViewModel : ViewModelBase
{
    private readonly ISharedDataService _sharedDataService;
    /// <summary>初始化比分页面。</summary>
    public ScorePageViewModel(ISharedDataService sharedDataService) => _sharedDataService = sharedDataService;
    /// <summary>当前对局。</summary>
    public Game CurrentGame => _sharedDataService.CurrentMatch.CurrentGame;
    /// <summary>主场队伍。</summary>
    public GameTeam HomeTeam => _sharedDataService.CurrentMatch.HomeTeam;
    /// <summary>客场队伍。</summary>
    public GameTeam AwayTeam => _sharedDataService.CurrentMatch.AwayTeam;
    /// <summary>是否为自由对局。</summary>
    public bool IsFreeMode => _sharedDataService.CurrentMatch.GameProgress == GameProgress.Free;
    /// <summary>当前半场结果。</summary>
    public GameResult? SelectedCurrentHalfResult { get => CurrentGame.Result; set { CurrentGame.Result = value; OnPropertyChanged(); } }
    /// <summary>比分预览使用比赛中的全部半场。</summary>
    public IEnumerable<Game> ScorePreviewRows => _sharedDataService.CurrentMatch.GameDictionary.Values;
    [RelayCommand] private void Escape4() => SelectedCurrentHalfResult = GameResult.Escape4;
    [RelayCommand] private void Escape3() => SelectedCurrentHalfResult = GameResult.Escape3;
    [RelayCommand] private void Tie() => SelectedCurrentHalfResult = GameResult.Tie;
    [RelayCommand] private void Out3() => SelectedCurrentHalfResult = GameResult.Out3;
    [RelayCommand] private void Out4() => SelectedCurrentHalfResult = GameResult.Out4;
    [RelayCommand] private void ClearCurrentHalfScore() => SelectedCurrentHalfResult = null;
    [RelayCommand] private void Reset() { foreach (var game in _sharedDataService.CurrentMatch.GameDictionary.Values) game.Result = null; }
    [RelayCommand] private void SettleFreeMajorScore() => _sharedDataService.CurrentMatch.FreeScore.CalculateRoundScore();
}
