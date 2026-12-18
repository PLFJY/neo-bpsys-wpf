using CommunityToolkit.Mvvm.ComponentModel;
using neo_bpsys_wpf.Core.Abstractions;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Models;
using System;
using System.ComponentModel;
using System.Text;

using System.Text.Json.Serialization;

namespace neo_bpsys_wpf.Core.ScoreV3;

/// <summary>
/// 此类用于存储整场 <see cref="Match"/> 的权威比分数据
/// </summary>
public partial class MatchScoreV3 : ObservableObjectBase
{
    /// <summary>
    /// 赛制
    /// </summary>
    [ObservableProperty]
    public partial MatchFormat ScoreFormat { get; set; }

    /// <summary>
    /// 对局结果字典，这里存的是最权威的原始数据
    /// </summary>
    public Dictionary<GameProgress, GameScoreV3> GameResultDict { get; } = [];

    /// <summary>
    /// 构造
    /// </summary>
    /// <param name="scoreFormat">赛制</param>
    /// <param name="gameResultDict">对局结果字典，用于恢复数据</param>
    [JsonConstructor]
    public MatchScoreV3(MatchFormat scoreFormat = MatchFormat.Bo5,
        Dictionary<GameProgress, GameScoreV3>? gameResultDict = null)
    {
        ScoreFormat = scoreFormat;
        GameResultDict = gameResultDict ?? [];

        foreach (var progress in Enum.GetValues<GameProgress>().Distinct())
        {
            if (progress == GameProgress.Free)
                continue;

            if (!GameResultDict.ContainsKey(progress))
                GameResultDict.Add(progress, new GameScoreV3());
        }

        foreach (var score in GameResultDict.Values)
            score.PropertyChanged += OnGameScoreChanged;
    }

    /// <summary>
    /// 当前赛制支持的最大半场数量（含加赛）
    /// </summary>
    public int ActiveHalfCount => ScoreFormat switch
    {
        MatchFormat.Bo3 => 8,
        MatchFormat.Bo5 => 12,
        _ => 0
    };

    /// <summary>
    /// 当前赛制支持的最大局数（含加赛）
    /// </summary>
    public int ActiveRoundCount => ActiveHalfCount / 2;

    /// <summary>
    /// 当前赛制下所有有效的半场比分
    /// </summary>
    private IEnumerable<GameScoreV3> ActiveGameScores =>
        GameResultDict
            .Where(x => (int)x.Key >= 0 &&
                        (int)x.Key < ActiveHalfCount)
            .Select(x => x.Value);

    /// <summary>
    /// 主队整场总小比分
    /// </summary>
    public int HomeTotalMinorPoint =>
        ActiveGameScores.Sum(x => x.HomeMinorPoint ?? 0);

    /// <summary>
    /// 客队整场总小比分
    /// </summary>
    public int AwayTotalMinorPoint =>
        ActiveGameScores.Sum(x => x.AwayMinorPoint ?? 0);

    /// <summary>
    /// 获取指定局的主客队小比分
    /// </summary>
    /// <param name="roundIndex">从 0 开始的局索引</param>
    public (int Home, int Away) GetRoundMinorPoint(int roundIndex)
    {
        var firstHalf = GameResultDict[(GameProgress)(roundIndex * 2)];
        var secondHalf = GameResultDict[(GameProgress)(roundIndex * 2 + 1)];

        return (
            (firstHalf.HomeMinorPoint ?? 0) +
            (secondHalf.HomeMinorPoint ?? 0),

            (firstHalf.AwayMinorPoint ?? 0) +
            (secondHalf.AwayMinorPoint ?? 0)
        );
    }

    /// <summary>
    /// 判断指定局是否已经完成比分录入
    /// </summary>
    public bool IsRoundCompleted(int roundIndex) =>
        GameResultDict[(GameProgress)(roundIndex * 2)].Result != null &&
        GameResultDict[(GameProgress)(roundIndex * 2 + 1)].Result != null;

    /// <summary>
    /// 所有已完成局的主客队小比分
    /// </summary>
    private IEnumerable<(int Home, int Away)> CompletedRoundScores =>
        Enumerable.Range(0, ActiveRoundCount)
            .Where(IsRoundCompleted)
            .Select(GetRoundMinorPoint);

    /// <summary>
    /// 主队大比分胜场数
    /// </summary>
    public int HomeMajorWin =>
        CompletedRoundScores.Count(x => x.Home > x.Away);

    /// <summary>
    /// 客队大比分胜场数
    /// </summary>
    public int AwayMajorWin =>
        CompletedRoundScores.Count(x => x.Away > x.Home);

    /// <summary>
    /// 大比分平局数
    /// </summary>
    public int MajorTie =>
        CompletedRoundScores.Count(x => x.Home == x.Away);


    private void OnGameScoreChanged(
    object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is
            nameof(GameScoreV3.Result) or
            nameof(GameScoreV3.HomeTeamCamp))
        {
            RefreshScore();
        }
    }

    private void RefreshScore()
    {
        OnPropertyChanged(nameof(HomeTotalMinorPoint));
        OnPropertyChanged(nameof(AwayTotalMinorPoint));

        OnPropertyChanged(nameof(HomeMajorWin));
        OnPropertyChanged(nameof(AwayMajorWin));
        OnPropertyChanged(nameof(MajorTie));
    }

    partial void OnScoreFormatChanged(MatchFormat value)
    {
        OnPropertyChanged(nameof(ActiveHalfCount));
        OnPropertyChanged(nameof(ActiveRoundCount));

        RefreshScore();
    }
}
