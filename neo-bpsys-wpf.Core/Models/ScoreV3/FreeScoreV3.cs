using CommunityToolkit.Mvvm.ComponentModel;
using neo_bpsys_wpf.Core.Abstractions;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Extensions;

namespace neo_bpsys_wpf.Core.Models.ScoreV3;

public partial class FreeScoreV3 : ObservableObjectBase
{
    private Match _match = null!;

    /// <summary>
    /// Attaches the match to the free score.
    /// </summary>
    /// <param name="match">The match to attach.</param>
    internal void AttachMatch(Match match) => _match = match;

    /// <summary>
    /// 主队小比分
    /// </summary>
    [ObservableProperty] public partial int HomeMinorScore { get; set; }

    /// <summary>
    /// 客队小比分
    /// </summary>
    [ObservableProperty] public partial int AwayMinorScore { get; set; }

    /// <summary>
    /// 主队大比分胜利
    /// </summary>
    [ObservableProperty] public partial int HomeMajorWin { get; set; }

    /// <summary>
    /// 客队大比分胜利
    /// </summary>
    [ObservableProperty] public partial int AwayMajorWin { get; set; }

    /// <summary>
    /// 主队大比分平局
    /// </summary>
    [ObservableProperty] public partial int HomeMajorTie { get; set; }

    /// <summary>
    /// 客队大比分平局
    /// </summary>
    [ObservableProperty] public partial int AwayMajorTie { get; set; }

    /// <summary>
    /// 求生者小比分
    /// </summary>
    public int SurMinorPoint => _match.GameDictionary[_match.GameProgress].HomeTeamCamp == Camp.Sur
        ? HomeMinorScore
        : AwayMinorScore;

    /// <summary>
    /// 监管者小比分
    /// </summary>
    public int HunMinorPoint => _match.GameDictionary[_match.GameProgress].HomeTeamCamp == Camp.Hun
        ? HomeMinorScore
        : AwayMinorScore;

    /// <summary>
    /// 求生者大比分胜利
    /// </summary>
    public int SurMajorWin => _match.GameDictionary[_match.GameProgress].HomeTeamCamp == Camp.Sur
        ? HomeMajorWin
        : AwayMajorWin;

    /// <summary>
    /// 监管者大比分胜利
    /// </summary>
    public int HunMajorWin => _match.GameDictionary[_match.GameProgress].HomeTeamCamp == Camp.Hun
        ? HomeMajorWin
        : AwayMajorWin;

    /// <summary>
    /// 求生者大比分平局
    /// </summary>
    public int SurMajorTie => _match.GameDictionary[_match.GameProgress].HomeTeamCamp == Camp.Sur
        ? HomeMajorTie
        : AwayMajorTie;
    
    /// <summary>
    /// 监管者大比分平局
    /// </summary>
    public int HunMajorTie => _match.GameDictionary[_match.GameProgress].HomeTeamCamp == Camp.Hun
        ? HomeMajorTie
        : AwayMajorTie;

    /// <summary>
    /// 大比分结算
    /// </summary>
    public void CalculateRoundScore()
    {
        HomeMajorWin += (HomeMinorScore > AwayMinorScore).AsInt;
        AwayMajorWin += (AwayMinorScore > HomeMinorScore).AsInt;
        HomeMajorTie += (HomeMinorScore == AwayMinorScore).AsInt;
        AwayMajorTie += (AwayMinorScore == HomeMinorScore).AsInt;
    }
}