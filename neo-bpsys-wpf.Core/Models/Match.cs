using CommunityToolkit.Mvvm.ComponentModel;
using neo_bpsys_wpf.Core.Abstractions;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Models.FrontedLayout.Binding;
using neo_bpsys_wpf.Core.Models.ScoreSystem;
using System.IO;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace neo_bpsys_wpf.Core.Models;

/// <summary>
/// 比赛类，指一整场 BO3 或者一整场 BO5 比赛，包含若干个 <see cref="Game"/>，作为整场比赛的权威来源
/// </summary>
public partial class Match : ObservableObjectBase
{

    /// <summary>
    /// 对局 ID
    /// </summary>
    public Guid Guid { get; }
    
    /// <summary>
    /// 开始时间
    /// </summary>
    public DateTime StartTime { get; }

    /// <summary>
    /// 本场赛制，可以随时更换
    /// </summary>
    [ObservableProperty] public partial MatchFormat MatchFormat { get; set; }

    /// <summary>
    /// 对局进度
    /// </summary>
    [ObservableProperty] public partial GameProgress GameProgress { get; set; }

    /// <summary>
    /// Game 字典，用于表示这个 Match 里面的所有Game
    /// </summary>
    public Dictionary<GameProgress, Game> GameDictionary { get; } 

    /// <summary>
    /// 当前对局
    /// </summary>
    [JsonIgnore]
    public Game CurrentGame => GameDictionary[GameProgress];

    [ObservableProperty]
    public partial GameTeam HomeTeam { get; set; }

    [ObservableProperty]
    public partial GameTeam AwayTeam { get; set; }

    /// <summary>
    /// 比分状态，包含全场比分、半场比分、总局比分等
    /// </summary>
    public MatchScoreState MatchScoreState { get; }

    /// <summary>
    /// 地图V2字典
    /// </summary>
    [FrontedBindingIgnore]
    public Dictionary<string, MapV2> MapV2Dictionary { get; }

    [JsonConstructor]
    public Match(GameTeam? homeTeam = null, GameTeam? awayTeam = null,
        Guid? guid = null, DateTime? startTime = null,
        MatchFormat matchFormat = MatchFormat.Bo5,
        Dictionary<GameProgress, Game>? gameDictionary = null,
        Game? currentGame = null,
        GameProgress? gameProgress = null,
        MatchScoreState? matchScoreState = null,
        Dictionary<string, MapV2>? mapV2Dictionary = null)
    {
        //初始化基本信息
        Guid = guid ?? Guid.NewGuid();
        StartTime = startTime ?? DateTime.Now;

        //赛制
        MatchFormat = matchFormat;
        GameProgress = gameProgress ?? GameProgress.Game1FirstHalf;

        //比分
        MatchScoreState = matchScoreState ?? new MatchScoreState();
        MatchScoreState.Recalculate(isBo3Mode: matchFormat == MatchFormat.Bo3);
        MatchScoreState.RefreshCurrentDisplay(
            GameProgress,
            TeamType.HomeTeam,
            TeamType.AwayTeam,
            isBo3Mode: false);

        //初始化队伍
        HomeTeam = homeTeam ?? new (new Team(), TeamType.HomeTeam);
        AwayTeam = awayTeam ?? new (new Team(), TeamType.AwayTeam);

        GameDictionary = gameDictionary ?? [];
        // 初始化 GameDictionary
        foreach (var progress in Enum.GetValues<GameProgress>())
        {
            GameDictionary[progress] = new Game(HomeTeam, AwayTeam, progress);
        }

        //初始化 MapV2
        MapV2Dictionary = mapV2Dictionary ?? [];
        if (MapV2Dictionary.Count == 0)
        {
            //如果地图V2的字典为空则添加地图信息
            foreach (var map in Enum.GetValues<Map>())
            {
                MapV2Dictionary.Add(map.ToString(), new MapV2(map));
            }
        }
    }

    /// <summary>
    /// 选择的地图的图片
    /// </summary>
    [ObservableProperty]
    [JsonIgnore]
    public partial ImageSource? PickedMapImageLarge { get; set; }

    /// <summary>
    /// 选择地图
    /// </summary>
    /// <param name="map">地图</param>
    /// <param name="team">操作队伍</param>
    /// <exception cref="InvalidOperationException">地图不存在</exception>
    public void PickMap(Map? map, Team team)
    {
        if (map == null)
        {
            foreach (var mapV2 in MapV2Dictionary.Values.Where(mapV2 => !mapV2.IsBanned))
            {
                mapV2.IsPicked = false;
                mapV2.OperationTeam = null;
            }

            return;
        }

        var matchedMap = MapV2Dictionary.Values.First(x => x.MapName == map);
        matchedMap.OperationTeam = team;
        matchedMap.IsPicked = true;
        matchedMap.IsBanned = false;

        foreach (var mapValue in MapV2Dictionary.Values.Where(x => x.IsPicked && x != matchedMap))
        {
            mapValue.IsPicked = false;
            mapValue.OperationTeam = null;
        }
    }
}