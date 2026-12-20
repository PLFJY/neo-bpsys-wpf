using System.ComponentModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using neo_bpsys_wpf.Core.Abstractions;
using neo_bpsys_wpf.Core.Enums;

namespace neo_bpsys_wpf.Core.Models.ScoreV3;

/// <summary>
/// 此类用于存储整场 <see cref="Match"/> 的权威比分数据
/// </summary>
public partial class MatchScoreV3 : ObservableObjectBase
{

    /// <summary>
    /// 对局结果字典，这里存的是最权威的原始数据
    /// </summary>
    public Dictionary<GameProgress, GameScoreV3> GameResultDict { get; }

    /// <summary>
    /// JSON 恢复用的构造
    /// </summary>
    /// <param name="gameResultDict">对局结果字典，用于恢复数据</param>
    [JsonConstructor]
    public MatchScoreV3(
        Dictionary<GameProgress, GameScoreV3>? gameResultDict = null)
    {
        GameResultDict = gameResultDict ?? [];

        foreach (var progress in Enum.GetValues<GameProgress>().Distinct())
        {
            if (progress == GameProgress.Free)
                continue;

            if (!GameResultDict.ContainsKey(progress))
                GameResultDict.Add(progress, new GameScoreV3());
        }

        ScoreSnapshots = new Dictionary<GameProgress, ScoreSnapshot>();

        foreach (var score in GameResultDict.Values)
            score.PropertyChanged += OnGameScoreChanged;
    }


    /// <summary>
    /// 使用 dp 计算的比分快照
    /// </summary>
    public IReadOnlyDictionary<GameProgress, ScoreSnapshot> ScoreSnapshots;


    private void OnGameScoreChanged(object? sender, PropertyChangedEventArgs e)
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
    }
}