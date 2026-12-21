using CommunityToolkit.Mvvm.ComponentModel;
using neo_bpsys_wpf.Core.Abstractions;
using neo_bpsys_wpf.Core.Enums;
using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using neo_bpsys_wpf.Core.Models.FrontedLayout.Binding;

namespace neo_bpsys_wpf.Core.Models;

/// <summary>
/// 对局类, 创建需要导入 <see cref="Core.Models.Game.SurTeam"/> 和 <see cref="Core.Models.Game.HunTeam"/> 两支队伍以及对局进度
/// </summary>
[FrontedBindingObject]
public partial class Game : ObservableObjectBase
{
    #region 对局基本信息

    /// <summary>
    /// 对局GUID
    /// </summary>
    [FrontedBindingIgnore]
    public Guid Guid { get; }

    /// <summary>
    /// 对局开始时间
    /// </summary>
    [FrontedBindingIgnore]
    public DateTime StartTime { get; }

    private GameTeam _homeTeam;

    private GameTeam _awayTeam;

    /// <summary>
    /// 主队队伍阵营
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AwayTeamCamp))]
    [NotifyPropertyChangedFor(nameof(SurTeam))]
    [NotifyPropertyChangedFor(nameof(HunTeam))]
    public partial Camp HomeTeamCamp { get; set; }

    /// <summary>
    /// 客队队伍阵营，派生属性，请操作 <see cref="HomeTeamCamp"/>
    /// </summary>
    public Camp AwayTeamCamp => (Camp)((int)HomeTeamCamp ^ 1);

    /// <summary>
    /// 求生者队伍
    /// </summary>
    [JsonIgnore]
    public GameTeam SurTeam =>
        HomeTeamCamp == Camp.Sur ? _homeTeam : _awayTeam;

    /// <summary>
    /// 监管者队伍
    /// </summary>
    [JsonIgnore]
    public GameTeam HunTeam =>
        HomeTeamCamp == Camp.Hun ? _homeTeam : _awayTeam;

    /// <summary>
    /// 对局进度
    /// </summary>
    public GameProgress GameProgress { get; }

    /// <summary>
    /// 对局结果
    /// </summary>
    [ObservableProperty]
    public partial GameResult? Result { get; set; }

    #endregion

    #region 角色禁用

    /// <summary>
    /// 当局求生者禁用列表
    /// </summary>
    [ObservableProperty]
    [FrontedBindingCollection(FixedCount = AppConstants.CurrentBanSurCount)]
    public partial ObservableCollection<Character?> CurrentSurBannedList { get; set; } = [];

    /// <summary>
    /// 当局监管者禁用列表
    /// </summary>
    [ObservableProperty] [property: FrontedBindingCollection(FixedCount = AppConstants.CurrentBanHunCount)]
    private ObservableCollection<Character?> _currentHunBannedList = [];

    /// <summary>
    /// 获取当前对局与进度上下文中的权威 BP 槽位提交状态。
    /// </summary>
    [FrontedBindingIgnore]
    public BpSlotCommitStateSet BpSlotCommitState { get; }

    #endregion

    /// <summary>
    /// 用于 JSON 反序化
    /// </summary>
    /// <param name="gameProgress">对局进度</param>
    /// <param name="guid">对局GUID(用于恢复记录)</param>
    /// <param name="startTime">对局开始时间(用于恢复记录)</param>
    /// <param name="homeTeamCamp">主队队伍阵营</param>
    /// <param name="surPlayersData">求生者选手数据(用于恢复记录)</param>
    /// <param name="hunPlayerData">监管者选手数据(用于恢复记录)</param>
    /// <param name="currentSurBannedList">求生者禁用列表(用于恢复记录)</param>
    /// <param name="currentHunBannedList">监管者禁用列表(用于恢复记录)</param>
    /// <param name="bpSlotCommitState">当前上下文的 BP 槽位提交状态；旧存档缺失时全部为 Pending。</param>
    /// <param name="result">对局结果</param>
    [JsonConstructor]
    public Game(
        GameProgress gameProgress,
        Guid guid = default, DateTime startTime = default,
        Camp homeTeamCamp = Camp.Sur,
        ObservableCollection<Player>? surPlayersData = null,
        Player? hunPlayerData = null,
        ObservableCollection<Character?>? currentSurBannedList = null,
        ObservableCollection<Character?>? currentHunBannedList = null,
        BpSlotCommitStateSet? bpSlotCommitState = null,
        GameResult? result = null)
        : this(new GameTeam(new Team(), TeamType.HomeTeam), new GameTeam(new Team(), TeamType.AwayTeam), gameProgress)
    {
        //基本信息初始化
        Guid = guid == Guid.Empty ? Guid : guid;
        StartTime = startTime == default ? StartTime : startTime;

        HomeTeamCamp = homeTeamCamp;

        GameProgress = gameProgress;

        BpSlotCommitState = bpSlotCommitState ?? BpSlotCommitState;

        Result = result;

        //恢复Player数据
        if (surPlayersData != null)
        {
            for (var i = 0; i < 4 && i < surPlayersData.Count; i++)
            {
                var savedData = surPlayersData[i];
                SurPlayerList[i].Character = savedData.Character;
                SurPlayerList[i].Talent = savedData.Talent;
                SurPlayerList[i].Trait = savedData.Trait;
                SurPlayerList[i].ChangeMember(savedData.MemberData);
                SurPlayerList[i].Statistics = savedData.Statistics;
            }
        }

        if (hunPlayerData != null)
        {
            HunPlayer.Character = hunPlayerData.Character;
            HunPlayer.Talent = hunPlayerData.Talent;
            HunPlayer.Trait = hunPlayerData.Trait;
            HunPlayer.ChangeMember(hunPlayerData.MemberData);
            HunPlayer.Statistics = hunPlayerData.Statistics;
        }

        //新建角色禁用列表
        CurrentSurBannedList = currentSurBannedList ?? CurrentSurBannedList;
        CurrentHunBannedList = currentHunBannedList ?? CurrentHunBannedList;
    }

    /// <summary>
    /// 主构造，用于首次创建内容初始化
    /// </summary>
    /// <param name="homeTeam">主队的对象</param>
    /// <param name="awayTeam">客队的对象</param>
    /// <param name="gameProgress">对局进度</param>
    public Game(GameTeam homeTeam, GameTeam awayTeam, GameProgress gameProgress)
    {
        //初始化队伍信息
        _homeTeam = homeTeam;
        _awayTeam = awayTeam;

        //设置求生者队伍为主队，顺便触发 PropertyChanged 通知前台更新
        HomeTeamCamp = Camp.Sur;

        //基本信息初始化
        Guid = Guid.NewGuid();
        StartTime = DateTime.Now;

        GameProgress = gameProgress;

        BpSlotCommitState = new BpSlotCommitStateSet();


        //创建Player
        SurPlayersData =
        [
            .. Enumerable.Range(0, 4).Select(i =>
                new Player(
                    SurTeam.SurMemberOnFieldCollection[i] ?? new Member(Camp.Sur)))
        ];

        SurPlayerList = new ReadOnlyObservableCollection<Player>(SurPlayersData);
        HunPlayer = new Player(HunTeam.HunMemberOnField ?? new Member(Camp.Hun));

        //新建角色禁用列表
        CurrentSurBannedList =
        [
            .. Enumerable.Range(0, AppConstants.CurrentBanSurCount).Select(_ => new Character(Camp.Sur))
        ];
        CurrentHunBannedList =
        [
            .. Enumerable.Range(0, AppConstants.CurrentBanHunCount).Select(_ => new Character(Camp.Hun))
        ];

        //填充全局禁选列表
        SurTeam.UpdateGlobalBanFromRecord();
        HunTeam.UpdateGlobalBanFromRecord();
    }

    /// <summary>
    /// 用于 JSON 反序化第二波的时候从 <see cref="Match"/> 外部塞入两个主客队
    /// </summary>
    /// <param name="homeTeam"></param>
    /// <param name="awayTeam"></param>
    public void AttachTeams(GameTeam homeTeam, GameTeam awayTeam)
    {
        _homeTeam = homeTeam;
        _awayTeam = awayTeam;

        foreach (var player in SurPlayerList) 
        {
            ResolvePlayerMember(player, SurTeam);
        }
        
        ResolvePlayerMember(HunPlayer, HunTeam);
        
        OnPropertyChanged(nameof(SurTeam));
        OnPropertyChanged(nameof(HunTeam));
    }
    
    /// <summary>
    /// 解析成员并填充进选手
    /// </summary>
    /// <param name="player"></param>
    /// <param name="gameTeam"></param>
    private static void ResolvePlayerMember(
        Player player, GameTeam gameTeam)
    {
        var member = gameTeam.TeamData.SurMemberListData
            .Concat(gameTeam.TeamData.HunMemberListData)
            .FirstOrDefault(x => x.Guid == player.Member.Guid);

        if (member != null)
            player.ChangeMember(member);
    }

    #region 上场选手

    [JsonInclude] internal ObservableCollection<Player> SurPlayersData { get; }

    /// <summary>
    /// 上场选手(求生者)
    /// </summary>
    [JsonIgnore]
    [FrontedBindingCollection(FixedCount = 4)]
    public ReadOnlyObservableCollection<Player> SurPlayerList { get; }

    [JsonInclude] internal Player HunPlayerData => HunPlayer;

    /// <summary>
    /// 上场选手(监管者)
    /// </summary>
    [JsonIgnore]
    public Player HunPlayer { get; }

    #endregion

    #region 换边

    /// <summary>
    /// 换边
    /// </summary>
    public void Swap()
    {
        //取反
        HomeTeamCamp = AwayTeamCamp;
        TeamSwapped?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 换边事件
    /// </summary>
    public event EventHandler? TeamSwapped;

    #endregion

    #region 选手/角色换位

    /// <summary>
    /// 选手换位
    /// </summary>
    /// <param name="source">源</param>
    /// <param name="target">目标</param>
    public void SwapMembersInPlayers(int source, int target)
    {
        var tmp = SurPlayersData[source].MemberData;
        SurPlayersData[source].ChangeMember(SurPlayersData[target].MemberData);
        SurPlayersData[target].ChangeMember(tmp);
    }

    /// <summary>
    /// 角色换位
    /// </summary>
    /// <param name="source">源</param>
    /// <param name="target">目标</param>
    public void SwapCharactersInPlayers(int source, int target)
    {
        (SurPlayersData[source].Character, SurPlayersData[target].Character) =
            (SurPlayersData[target].Character, SurPlayersData[source].Character);
    }

    #endregion


    /// <summary>
    /// 导出对局
    /// </summary>
    public GameExport ExportGame() => new(SurTeam, HunTeam, this);

    /// <summary>
    /// 用于单对局导出的记录类型
    /// </summary>
    /// <param name="SurTeam">求生者队伍</param>
    /// <param name="HunTeam">监管者队伍</param>
    /// <param name="Game">对局详情</param>
    public record GameExport(
        GameTeam SurTeam,
        GameTeam HunTeam,
        Game Game);
}