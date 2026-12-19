using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using neo_bpsys_wpf.Core.Abstractions;
using neo_bpsys_wpf.Core.Enums;

namespace neo_bpsys_wpf.Core.Models.ScoreV3;

/// <summary>
/// 对局比分，用于存储对局的结果和获取此半场派生的比分项
/// </summary>
public partial class GameScoreV3 : ObservableObjectBase
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AwayTeamCamp))]
    [NotifyPropertyChangedFor(nameof(HomeMinorPoint))]
    [NotifyPropertyChangedFor(nameof(AwayMinorPoint))]
    public partial Camp HomeTeamCamp { get; set; }


    /// <summary>
    /// 客队队伍阵营，派生属性，请修改 <see cref="HomeTeamCamp"/> 操作
    /// </summary>
    [JsonIgnore]
    public Camp AwayTeamCamp => (Camp)((int)HomeTeamCamp ^ 1);

    /// <summary>
    /// 对局结果
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SurMinorPoint))]
    [NotifyPropertyChangedFor(nameof(HunMinorPoint))]
    [NotifyPropertyChangedFor(nameof(HomeMinorPoint))]
    [NotifyPropertyChangedFor(nameof(AwayMinorPoint))]
    public partial GameResult? Result { get; set; }

    /// <summary>
    /// 构造，同为JSON构造
    /// </summary>
    /// <param name="homeTeamCamp">主队扮演阵营</param>
    /// <param name="gameResult">对局结果</param>
    [JsonConstructor]
    public GameScoreV3(Camp homeTeamCamp = Camp.Sur, GameResult? gameResult = null)
    {
        HomeTeamCamp = homeTeamCamp;
        Result = gameResult;
    }

    /// <summary>
    /// 求生者方小比分
    /// </summary>
    public int? SurMinorPoint => Result switch
    {
        GameResult.Escape4 => 5,
        GameResult.Escape3 => 3,
        GameResult.Tie => 2,
        GameResult.Out3 => 1,
        GameResult.Out4 => 0,
        _ => null
    };

    /// <summary>
    /// 监管者方小比分
    /// </summary>
    public int? HunMinorPoint => Result switch
    {
        GameResult.Escape4 => 0,
        GameResult.Escape3 => 1,
        GameResult.Tie => 2,
        GameResult.Out3 => 3,
        GameResult.Out4 => 5,
        _ => null
    };

    /// <summary>
    /// 主队小比分
    /// </summary>
    public int? HomeMinorPoint =>
        HomeTeamCamp == Camp.Sur
        ? SurMinorPoint
        : HunMinorPoint;

    /// <summary>
    /// 客队小比分
    /// </summary>
    public int? AwayMinorPoint =>
        AwayTeamCamp == Camp.Sur
        ? SurMinorPoint
        : HunMinorPoint;

}

