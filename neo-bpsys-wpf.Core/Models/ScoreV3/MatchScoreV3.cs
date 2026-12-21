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
    /// 初始化 DP 表
    /// </summary>
    /// <param name="games"></param>
    public MatchScoreV3(Dictionary<GameProgress, Game> games)
    {
        _scoreSnapshotDictionary = [];
        ScoreSnapshot? previous = null;

        foreach (var progress in Enum.GetValues<GameProgress>()
                     .Distinct()
                     .Where(x => x != GameProgress.Free)
                     .OrderBy(x => (int)x))
        {
            var snapshot = new ScoreSnapshot(previous, games[progress]);

            _scoreSnapshotDictionary.Add(progress, snapshot);

            previous = snapshot;
        }
    }

    private readonly Dictionary<GameProgress, ScoreSnapshot>
        _scoreSnapshotDictionary;

    /// <summary>
    /// 使用 dp 计算的比分快照
    /// </summary>
    public IReadOnlyDictionary<GameProgress, ScoreSnapshot> ScoreSnapshotDictionary => _scoreSnapshotDictionary;
}