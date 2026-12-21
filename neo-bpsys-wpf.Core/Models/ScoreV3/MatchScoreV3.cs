using System.ComponentModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using neo_bpsys_wpf.Core.Abstractions;
using neo_bpsys_wpf.Core.Enums;

namespace neo_bpsys_wpf.Core.Models.ScoreV3;

/// <summary>
/// 此类用于存储整场 <see cref="Match"/> 的权威比分数据
/// </summary>
public class MatchScoreV3
{
    /// <summary>
    /// JSON 恢复用的构造
    /// </summary>
    [JsonConstructor]
    public MatchScoreV3(Dictionary<GameProgress, Game> games)
    {
        _scoreSnapshotDictionary = new Dictionary<GameProgress, ScoreSnapshot>();
        foreach (var value in Enum.GetValues<GameProgress>().Distinct())
        {
            if (value == GameProgress.Game1FirstHalf)
            {
                if (_scoreSnapshotDictionary.ContainsKey(value))
                    _scoreSnapshotDictionary[value] = new ScoreSnapshot(null, games[value]);

                continue;
            }

            if (_scoreSnapshotDictionary.ContainsKey(value))
                _scoreSnapshotDictionary[value] = new ScoreSnapshot(_scoreSnapshotDictionary[value - 1], games[value]);
        }
    }

    private readonly Dictionary<GameProgress, ScoreSnapshot>
        _scoreSnapshotDictionary;

    /// <summary>
    /// 使用 dp 计算的比分快照
    /// </summary>
    public IReadOnlyDictionary<GameProgress, ScoreSnapshot> ScoreSnapshotDictionary => _scoreSnapshotDictionary;
}