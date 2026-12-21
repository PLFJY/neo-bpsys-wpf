using CommunityToolkit.Mvvm.ComponentModel;
using neo_bpsys_wpf.Core.Abstractions;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Models.FrontedLayout.Binding;
using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace neo_bpsys_wpf.Core.Models;

/// <summary>
/// 用于对局内表示状态的队伍类包装
/// </summary>
public partial class GameTeam : ObservableObjectBase
{

    private Team _team;

    /// <summary>
    /// 当前指向的队伍
    /// </summary>
    [JsonIgnore]
    public IReadonlyTeam TeamInfo => _team;

    /// <summary>
    /// 当前指向的队伍，JSON 序列化和反序化用
    /// </summary>
    [JsonInclude]
    [JsonPropertyName("TeamInfo")]
    [FrontedBindingIgnore]
    internal Team TeamData => _team;

    /// <summary>
    /// 队伍类型
    /// </summary>
    public TeamType TeamType { get; }

    /// <summary>
    /// 构造函数
    /// </summary>
    /// <param name="teamData">队伍对象</param>
    /// <param name="teamType">所属阵营</param>
    /// <param name="globalBannedHunList">监管者全局禁用列表</param>
    /// <param name="globalBannedSurList">求生者全局禁用列表</param>
    /// <param name="globalBannedHunRecordList">监管者全局禁选记录列表</param>
    /// <param name="globalBannedSurRecordList">求生者全局禁选记录列表</param>
    /// <param name="surMemberOnFieldIds">求生者已上场选手 ID</param>
    /// <param name="hunMemberOnFieldId">监管者已上场选手 ID</param>
    public GameTeam(Team teamData, TeamType teamType,
        ObservableCollection<Character?>? globalBannedHunList = null,
        ObservableCollection<Character?>? globalBannedSurList = null,
        ObservableCollection<Character?>? globalBannedHunRecordList = null,
        ObservableCollection<Character?>? globalBannedSurRecordList = null,
        Guid?[]? surMemberOnFieldIds = null,
        Guid? hunMemberOnFieldId = null)
    {
        //基础信息初始化
        _team = teamData;
        TeamType = teamType;

        // 全局禁用列表初始化和恢复
        GlobalBannedHunList = globalBannedHunList ??
            [
                .. Enumerable.Range(0, AppConstants.GlobalBanHunCount).Select(_ => new Character(Camp.Hun))
            ];
        GlobalBannedSurList = globalBannedSurList ??
            [
                .. Enumerable.Range(0, AppConstants.GlobalBanSurCount).Select(_ => new Character(Camp.Sur))
            ];

        GlobalBannedHunRecordList = globalBannedHunRecordList ??
            [.. Enumerable.Range(0, AppConstants.GlobalBanHunCount).Select<int, Character?>(_ => null)];
        GlobalBannedSurRecordList = globalBannedSurRecordList ??
            [.. Enumerable.Range(0, AppConstants.GlobalBanSurCount).Select<int, Character?>(_ => null)];



        //上场选手列表初始化
        SurMemberOnFieldCollection = new(_surMemberOnFieldCollection);

        // 恢复上场阵容
        RestoreOnFieldMembers(
            surMemberOnFieldIds,
            hunMemberOnFieldId);
    }

    /// <summary>
    /// 更换指向的队伍
    /// </summary>
    /// <param name="team"></param>
    public void ChangeTeam(Team team)
    {
        var surIds = SurMemberOnFieldIds;
        var hunId = HunMemberOnFieldId;

        SetProperty(ref _team, team, nameof(TeamInfo));

        RestoreOnFieldMembers(surIds, hunId);

        MemberOnFieldChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RestoreOnFieldMembers(
        Guid?[]? surMemberOnFieldIds,
        Guid? hunMemberOnFieldId)
    {
        for (var i = 0; i < 4; i++)
        {
            var id = surMemberOnFieldIds != null
                     && i < surMemberOnFieldIds.Length
                ? surMemberOnFieldIds[i]
                : null;

            _surMemberOnFieldCollection[i] =
                _team.SurMemberList.FirstOrDefault(
                    member => member.Guid == id);
        }

      HunMemberOnField =
                  _team.HunMemberList.FirstOrDefault(
                      member => member.Guid == hunMemberOnFieldId);  
    }

    #region 全局禁选


    /// <summary>
    /// 全局被禁用的求生者列表
    /// </summary>
    [ObservableProperty]
    [FrontedBindingCollection(FixedCount = AppConstants.GlobalBanSurCount)]
    public partial ObservableCollection<Character?> GlobalBannedSurList { get; set; }

    /// <summary>
    /// 全局被禁用的监管者列表
    /// </summary>
    [ObservableProperty]
    [FrontedBindingCollection(FixedCount = AppConstants.GlobalBanHunCount)]
    public partial ObservableCollection<Character?> GlobalBannedHunList { get; set; }

    /// <summary>
    /// 全局被禁用的求生者记录
    /// </summary>
    [FrontedBindingIgnore]
    public ObservableCollection<Character?> GlobalBannedSurRecordList { get; }

    /// <summary>
    /// 全局被禁用的监管者记录
    /// </summary>
    [FrontedBindingIgnore]
    public ObservableCollection<Character?> GlobalBannedHunRecordList { get; }

    /// <summary>
    /// 将非空的暂存记录覆盖到当前生效的全局禁选列表
    /// </summary>
    public void UpdateGlobalBanFromRecord()
    {
        for (var i = 0; i < GlobalBannedSurRecordList.Count; i++)
        {
            if (GlobalBannedSurRecordList[i] == null) continue;
            GlobalBannedSurList[i] = GlobalBannedSurRecordList[i];
        }

        for (var i = 0; i < GlobalBannedHunRecordList.Count; i++)
        {
            if (GlobalBannedHunRecordList[i] == null) continue;
            GlobalBannedHunList[i] = GlobalBannedHunRecordList[i];
        }
    }

    /// <summary>
    /// 清空用于下一次同阵营对局的全局禁选暂存记录
    /// </summary>
    public void ClearGlobalBanRecords()
    {
        for (var i = 0; i < GlobalBannedSurRecordList.Count; i++)
            GlobalBannedSurRecordList[i] = null;
        for (var i = 0; i < GlobalBannedHunRecordList.Count; i++)
            GlobalBannedHunRecordList[i] = null;
    }

    partial void OnGlobalBannedSurListChanged(ObservableCollection<Character?> value)
    {
        EnsureFixedBanList(value, AppConstants.GlobalBanSurCount, Enums.Camp.Sur);
    }

    partial void OnGlobalBannedHunListChanged(ObservableCollection<Character?> value)
    {
        EnsureFixedBanList(value, AppConstants.GlobalBanHunCount, Enums.Camp.Hun);
    }

    private static void EnsureFixedBanList(
        ObservableCollection<Character?>? collection,
        int expectedCount,
        Enums.Camp camp)
    {
        if (collection is null)
        {
            return;
        }

        while (collection.Count < expectedCount)
        {
            collection.Add(new Character(camp));
        }

        while (collection.Count > expectedCount)
        {
            collection.RemoveAt(collection.Count - 1);
        }
    }
    #endregion

    #region 选手上场状态处理

    private readonly ObservableCollection<Member?> _surMemberOnFieldCollection = [null, null, null, null];

    /// <summary>
    /// 正在场上的求生者队员列表
    /// </summary>
    [JsonIgnore]
    [FrontedBindingIgnore]
    public ReadOnlyObservableCollection<Member?> SurMemberOnFieldCollection { get; private set; }

    [JsonInclude]
    [FrontedBindingIgnore]
    internal Guid?[] SurMemberOnFieldIds =>
    _surMemberOnFieldCollection
        .Select(member => member?.Guid)
        .ToArray();

    /// <summary>
    /// 正在场上的监管者队员
    /// </summary>
    [JsonIgnore]
    [FrontedBindingIgnore]
    [ObservableProperty]
    public partial Member? HunMemberOnField { get; private set; }

    [JsonInclude]
    [FrontedBindingIgnore]
    internal Guid? HunMemberOnFieldId =>
    HunMemberOnField?.Guid;

    /// <summary>
    /// 当前在场上的求生者数量
    /// </summary>
    private int OnFieldSurPlayerCount =>
    _surMemberOnFieldCollection.Count(m => m != null);

    /// <summary>
    /// 查询选手是否已经上场
    /// </summary>
    /// <param name="member"></param>
    /// <returns></returns>
    public bool IsOnField(IReadonlyMember member) =>
    _surMemberOnFieldCollection.Contains(member)
    || ReferenceEquals(HunMemberOnField, member);

    /// <summary>
    /// 检查是否允许队员上场
    /// </summary>
    /// <param name="camp">阵营</param>
    /// <returns>是否允许</returns>
    public bool CanMemberOnField(Camp camp)
    {
        if (camp == Enums.Camp.Hun)
        {
            return HunMemberOnField == null;
        }

        return OnFieldSurPlayerCount < 4;
    }

    /// <summary>
    /// 添加一名上场选手
    /// </summary>
    /// <param name="member">选手</param>
    /// <returns>是否成功</returns>
    public bool MemberOnField(Member member)
    {
        if (!CanMemberOnField(member.Camp))
            return false;

        if (IsOnField(member))
            return false;
        
        if (member.Camp == Enums.Camp.Hun)
        {
            HunMemberOnField = member;
        }
        else
        {
            for (var i = 0; i < _surMemberOnFieldCollection.Count; i++)
            {
                if (_surMemberOnFieldCollection[i] != null) continue;
                _surMemberOnFieldCollection[i] = member;
                break;
            }
        }

        MemberOnFieldChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>
    /// 移除一名上场选手
    /// </summary>
    /// <param name="member">选手</param>
    public void MemberOffField(Member member)
    {
        if (member.Camp == Enums.Camp.Hun)
        {
            if (HunMemberOnField != member) return;
            HunMemberOnField = null;
        }
        else
        {
            for (var i = 0; i < _surMemberOnFieldCollection.Count; i++)
            {
                if (_surMemberOnFieldCollection[i] != member) continue;
                _surMemberOnFieldCollection[i] = null;
                break;
            }
        }

        MemberOnFieldChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 选手上场状态改变
    /// </summary>
    public event EventHandler? MemberOnFieldChanged;

    #endregion

}