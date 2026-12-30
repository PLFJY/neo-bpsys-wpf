using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Events;
using neo_bpsys_wpf.Core.Messages;
using neo_bpsys_wpf.Core.Models;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Threading;
using Match = neo_bpsys_wpf.Core.Models.Match;

namespace neo_bpsys_wpf.Services;

public partial class SharedDataService : ISharedDataService
{
    private readonly ILogger<SharedDataService> _logger;

    /// <summary>当前比赛。</summary>
    public Match CurrentMatch { get; set; } = new();

    /// <inheritdoc />
    public GameTeam HomeTeam => CurrentMatch.HomeTeam;

    /// <inheritdoc />
    public GameTeam AwayTeam => CurrentMatch.AwayTeam;

    /// <inheritdoc />
    public Game CurrentGame => CurrentMatch.CurrentGame;

    /// <summary>初始化共享状态。</summary>
    public SharedDataService(ISettingsHostService settings, ILogger<SharedDataService> logger)
    {
        _logger = logger;
        var comparer = StringComparer.Create(settings.Settings.CultureInfo, false);
        SurCharaDict = new SortedDictionary<string, Character>(comparer);
        HunCharaDict = new SortedDictionary<string, Character>(comparer);
        ReadCharaListFromFile(settings.Settings.CultureInfo);
        CanCurrentSurBannedList = [.. Enumerable.Repeat(true, AppConstants.CurrentBanSurCount)];
        CanCurrentHunBannedList = [.. Enumerable.Repeat(true, AppConstants.CurrentBanHunCount)];
        CanGlobalSurBannedList = [.. Enumerable.Repeat(false, AppConstants.GlobalBanSurCount)];
        CanGlobalHunBannedList = [.. Enumerable.Repeat(false, AppConstants.GlobalBanHunCount)];
        CanCurrentSurBannedList.CollectionChanged += (_, e) => HandleBanCollectionChanged(BanListName.CanCurrentSurBanned, e);
        CanCurrentHunBannedList.CollectionChanged += (_, e) => HandleBanCollectionChanged(BanListName.CanCurrentHunBanned, e);
        CanGlobalSurBannedList.CollectionChanged += (_, e) => HandleBanCollectionChanged(BanListName.CanGlobalSurBanned, e);
        CanGlobalHunBannedList.CollectionChanged += (_, e) => HandleBanCollectionChanged(BanListName.CanGlobalHunBanned, e);
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += Timer_Tick;
        CurrentMatch.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Match.GameProgress))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentGame)));
                CurrentGameChanged?.Invoke(this, EventArgs.Empty);
                GameProgressChanged?.Invoke(this, EventArgs.Empty);
            }
            if (e.PropertyName == nameof(Match.MatchFormat))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsBo3Mode)));
                IsBo3ModeChanged?.Invoke(this, EventArgs.Empty);
            }
        };
        foreach (var game in CurrentMatch.GameDictionary.Values)
            game.TeamSwapped += (_, _) => TeamSwapped?.Invoke(this, EventArgs.Empty);
        foreach (var map in CurrentMatch.MapV2Dictionary.Values)
            map.PropertyChanged += OnMapV2PropertyChanged;
        settings.LanguageSettingChanged += (_, e) => ReadCharaListFromFile(e.CultureInfo);

        CurrentMatch = new();
    }

    private void OnMapV2PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MapV2 map) return;
        if (e.PropertyName == nameof(MapV2.IsPicked))
        {
            if (map.IsPicked) IsMapV2Breathing = false;
            PickedMapChanged?.Invoke(this, EventArgs.Empty);
        }
        if (e.PropertyName is nameof(MapV2.IsBanned) or nameof(MapV2.IsGloballyDisabled))
        {
            MapV2BannedChanged?.Invoke(this, EventArgs.Empty);
            PublishMapV2PickingBorderState(map);
        }
    }

    private void PublishMapV2PickingBorderStateForAllMaps()
    {
        foreach (var map in CurrentMatch.MapV2Dictionary.Values)
            PublishMapV2PickingBorderState(map);
    }

    private void PublishMapV2PickingBorderState(MapV2 map)
    {
        var key = CurrentMatch.MapV2Dictionary.FirstOrDefault(pair => ReferenceEquals(pair.Value, map)).Key;
        if (key is not null)
            MapV2PickingBorderStateChanged?.Invoke(this, new MapV2PickingBorderStateChangedEventArgs(key, IsMapV2Breathing, map.IsVisuallyBanned));
    }

    /// <inheritdoc />
    public SortedDictionary<string, Character> SurCharaDict { get; set; }

    /// <inheritdoc />
    public SortedDictionary<string, Character> HunCharaDict { get; set; }

    private void ReadCharaListFromFile(CultureInfo cultureInfo)
    {
        var filePaths = new[]
        {
            Path.Combine(AppConstants.ResourcesPath, "data", $"CharacterList-{cultureInfo.Name}.json"),
            Path.Combine(AppConstants.ResourcesPath, "data", "CharacterList.json")
        };

        var charaListFilePath = filePaths.FirstOrDefault(File.Exists);
        if (charaListFilePath == null)
            return;

        // 加载角色数据
        var characterFileContent = File.ReadAllText(charaListFilePath);

        JsonSerializerOptions options = new() { Converters = { new JsonStringEnumConverter() } };
        var characters = JsonSerializer.Deserialize<Dictionary<string, Character>>(
            characterFileContent,
            options
        );

        if (characters == null)
            return;

        var comparer = StringComparer.Create(cultureInfo, false);

        if (SurCharaDict.Count > 0) SurCharaDict = new SortedDictionary<string, Character>(comparer);
        if (HunCharaDict.Count > 0) HunCharaDict = new SortedDictionary<string, Character>(comparer);

        foreach (var i in characters)
        {
            var chara = new Character(i.Key, i.Value.Camp, i.Value.ImageFileName, i.Value.Abbrev, i.Value.FullSpell);
            if (i.Value.Camp == Camp.Sur)
                SurCharaDict?.Add(i.Key, chara);
            else
                HunCharaDict?.Add(i.Key, chara);
        }

        WeakReferenceMessenger.Default.Send(new CharacterDictChangedMessage(this));
    }

    #region Ban 位相关

    /// <summary>
    /// 当局禁用(求生者)是否可禁用
    /// </summary>
    public ObservableCollection<bool> CanCurrentSurBannedList { get; set; }

    /// <summary>
    /// 当局禁用(监管者)是否可禁用
    /// </summary>
    public ObservableCollection<bool> CanCurrentHunBannedList { get; set; }

    /// <summary>
    /// 全局禁用(求生者)是否可禁用
    /// </summary>
    public ObservableCollection<bool> CanGlobalSurBannedList { get; set; }

    /// <summary>
    /// 全局禁用(监管者)是否可禁用
    /// </summary>
    public ObservableCollection<bool> CanGlobalHunBannedList { get; set; }

    /// <summary>
    /// 设置Ban位数量，第一个参数传入列表名称<br/>
    /// </summary>
    /// <param name="listName">传入的列表名称</param>
    /// <param name="count">Ban位数量</param>
    /// <exception cref="ArgumentException"></exception>
    public void SetBanCount(BanListName listName, int count)
    {
        switch (listName)
        {
            case BanListName.CanCurrentSurBanned:
                for (var i = 0; i < CanCurrentSurBannedList.Count; i++)
                    CanCurrentSurBannedList[i] = i < count;
                break;
            case BanListName.CanCurrentHunBanned:
                for (var i = 0; i < CanCurrentHunBannedList.Count; i++)
                    CanCurrentHunBannedList[i] = i < count;
                break;
            case BanListName.CanGlobalSurBanned:
                for (var i = 0; i < CanGlobalSurBannedList.Count; i++)
                    CanGlobalSurBannedList[i] = i < count;
                break;
            case BanListName.CanGlobalHunBanned:
                for (var i = 0; i < CanGlobalHunBannedList.Count; i++)
                    CanGlobalHunBannedList[i] = i < count;
                break;
            default:
                _logger.LogWarning("Invalid ban list name: {ListName}", listName);
                throw new ArgumentOutOfRangeException(nameof(listName), listName, null);
        }
    }

    /// <summary>
    /// 处理Ban位数量改变并触发事件通知
    /// </summary>
    /// <param name="banListName">ban 位列表名称</param>
    /// <param name="e">事件参数</param>
    private void HandleBanCollectionChanged(BanListName banListName, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Replace) return;
        var index = e.NewStartingIndex;
        BanCountChanged?.Invoke(this, new BanCountChangedEventArgs(banListName, index));
    }

    #endregion

    #region 倒计时

    private readonly DispatcherTimer _timer = new();

    private int _remainingSeconds = -1;
    private int _countDownTotalSeconds;

    /// <inheritdoc />
    public int CountDownTotalSeconds => _countDownTotalSeconds;

    /// <inheritdoc />
    public int CountDownRemainingSeconds => Math.Max(0, _remainingSeconds);

    /// <summary>
    /// 倒计时剩余时间
    /// </summary>
    public string RemainingSeconds
    {
        get => _remainingSeconds < 0 ? "VS" : _remainingSeconds.ToString();
        set
        {
            if (!int.TryParse(value, out _remainingSeconds))
                _remainingSeconds = 0;

            NotifyCountDownValueChanged();
        }
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        if (_remainingSeconds >= 0)
        {
            _remainingSeconds--;
            NotifyCountDownValueChanged();
        }
        else
        {
            _timer.Stop();
        }
    }

    public void TimerStart(int? seconds)
    {
        if (seconds == null) return;
        _remainingSeconds = (int)seconds;
        _countDownTotalSeconds = Math.Max(0, (int)seconds);
        _timer.Start();
        NotifyCountDownValueChanged();
    }

    public void TimerStop()
    {
        _remainingSeconds = -1;
        _countDownTotalSeconds = 0;
        _timer.Stop();
        NotifyCountDownValueChanged();
    }

    private void NotifyCountDownValueChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RemainingSeconds)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CountDownRemainingSeconds)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CountDownTotalSeconds)));
        CountDownValueChanged?.Invoke(this, EventArgs.Empty);
    }

    #endregion


    private bool _isTraitVisible = true;

    /// <inheritdoc />
    public bool IsTraitVisible
    {
        get => _isTraitVisible;
        set
        {
            if (_isTraitVisible == value) return;
            _isTraitVisible = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsTraitVisible)));
            IsTraitVisibleChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <inheritdoc />
    public bool IsBo3Mode
    {
        get => CurrentMatch.MatchFormat == MatchFormat.Bo3;
        set => CurrentMatch.MatchFormat = value ? MatchFormat.Bo3 : MatchFormat.Bo5;
    }

    private bool _isMapV2Breathing;
    /// <inheritdoc />
    public bool IsMapV2Breathing
    {
        get => _isMapV2Breathing;
        set
        {
            if (_isMapV2Breathing == value) return;
            _isMapV2Breathing = value;
            foreach (var map in CurrentMatch.MapV2Dictionary.Values) map.IsBreathing = value;
            IsMapV2BreathingChanged?.Invoke(this, EventArgs.Empty);
            PublishMapV2PickingBorderStateForAllMaps();
        }
    }

    private bool _isMapV2CampVisible;
    /// <inheritdoc />
    public bool IsMapV2CampVisible
    {
        get => _isMapV2CampVisible;
        set
        {
            if (_isMapV2CampVisible == value) return;
            _isMapV2CampVisible = value;
            foreach (var map in CurrentMatch.MapV2Dictionary.Values) map.IsCampVisible = value;
            IsMapV2CampVisibleChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public ObservableCollection<Team> TeamList { get; } = [];

    #region 事件

    /// <summary>
    /// 当前对局改变事件
    /// </summary>
    public event EventHandler? CurrentGameChanged;

    /// <summary>
    /// 当前对局进度改变事件
    /// </summary>
    public event EventHandler? GameProgressChanged;

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Ban位数量改变事件
    /// </summary>
    public event EventHandler<BanCountChangedEventArgs>? BanCountChanged;

    /// <summary>
    /// 辅助特质可见性改变事件
    /// </summary>
    public event EventHandler? IsTraitVisibleChanged;

    /// <summary>
    /// BO3模式改变事件
    /// </summary>
    public event EventHandler? IsBo3ModeChanged;

    /// <summary>
    /// 倒计时剩余秒数改变事件
    /// </summary>
    public event EventHandler? CountDownValueChanged;

    /// <summary>
    /// 队伍换边事件
    /// </summary>
    public event EventHandler? TeamSwapped;

    /// <summary>
    /// 地图V2呼吸灯改变事件
    /// </summary>
    public event EventHandler? IsMapV2BreathingChanged;

    /// <summary>
    /// 地图 BP v2 选图边框状态改变事件
    /// </summary>
    public event EventHandler<MapV2PickingBorderStateChangedEventArgs>? MapV2PickingBorderStateChanged;

    /// <summary>
    /// 地图V2阵营是否可见改变事件
    /// </summary>
    public event EventHandler? IsMapV2CampVisibleChanged;

    /// <summary>
    /// 选择地图改变事件
    /// </summary>
    public event EventHandler? PickedMapChanged;

    /// <summary>
    /// 地图禁用状态改变事件（MapV2）
    /// </summary>
    public event EventHandler? MapV2BannedChanged;

    #endregion

}
