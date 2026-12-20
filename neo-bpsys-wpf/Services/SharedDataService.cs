using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.Messaging.Messages;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Events;
using neo_bpsys_wpf.Core.Helpers;
using neo_bpsys_wpf.Core.Messages;
using neo_bpsys_wpf.Core.Models;
using neo_bpsys_wpf.Helpers;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Windows.Threading;
using Match = neo_bpsys_wpf.Core.Models.Match;
using Game = neo_bpsys_wpf.Core.Models.Game;
using Team = neo_bpsys_wpf.Core.Models.Team;

namespace neo_bpsys_wpf.Services;

/// <summary>
/// 共享数据服务, 实现了 <see cref="ISharedDataService"/> 接口，负责全局的共享数据
/// </summary>
public partial class SharedDataService : ISharedDataService
{
    private readonly ISettingsHostService _settingsHostService;
    private readonly IInfoBarService _infoBarService;
    private readonly ILogger<SharedDataService> _logger;

    private readonly JsonSerializerOptions _jsonSerializerOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    #region 初始化

    public SharedDataService(
        ISettingsHostService settingsHostService,
        IInfoBarService infoBarService,
        ILogger<SharedDataService> logger)
    {
        _settingsHostService = settingsHostService;
        _infoBarService = infoBarService;
        _logger = logger;

        HomeTeam = new Team(Camp.Sur, TeamType.HomeTeam);
        AwayTeam = new Team(Camp.Hun, TeamType.AwayTeam);

        _currentGame = new Game(HomeTeam, AwayTeam, GameProgress.Free);

        var comparer = StringComparer.Create(_settingsHostService.Settings.CultureInfo, false);
        SurCharaDict = new SortedDictionary<string, Character>(comparer);
        HunCharaDict = new SortedDictionary<string, Character>(comparer);
        ReadCharaListFromFile(_settingsHostService.Settings.CultureInfo);

        CanCurrentSurBannedList = [.. Enumerable.Repeat(true, AppConstants.CurrentBanSurCount)];
        CanCurrentHunBannedList = [.. Enumerable.Repeat(true, AppConstants.CurrentBanHunCount)];
        CanGlobalSurBannedList = [.. Enumerable.Repeat(false, AppConstants.GlobalBanSurCount)];
        CanGlobalHunBannedList = [.. Enumerable.Repeat(false, AppConstants.GlobalBanHunCount)];

        CanCurrentSurBannedList.CollectionChanged += (_, e) =>
            HandleBanCollectionChanged(BanListName.CanCurrentSurBanned, e);
        CanCurrentHunBannedList.CollectionChanged += (_, e) =>
            HandleBanCollectionChanged(BanListName.CanCurrentHunBanned, e);
        CanGlobalSurBannedList.CollectionChanged += (_, e) =>
            HandleBanCollectionChanged(BanListName.CanGlobalSurBanned, e);
        CanGlobalHunBannedList.CollectionChanged += (_, e) =>
            HandleBanCollectionChanged(BanListName.CanGlobalHunBanned, e);

        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += Timer_Tick;

        SubscribeCurrentGameRelatedEvents(CurrentGame);
        _settingsHostService.LanguageSettingChanged += (sender, args) => ReadCharaListFromFile(args.CultureInfo);
    }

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

    #endregion

    #region 队伍

    /// <summary>
    /// 主队
    /// </summary>
    public Team HomeTeam { get; set; }

    /// <summary>
    /// 客队
    /// </summary>
    public Team AwayTeam { get; set; }

    #endregion

    #region 对局

    private Game _currentGame;

    /// <summary>
    /// 当前对局
    /// </summary>
    public Game CurrentGame
    {
        get => _currentGame;
        private set
        {
            if (_currentGame == value) return;
            var oldPickedMap = _currentGame.PickedMap;
            var oldGameProgress = _currentGame.GameProgress;
            var isMapV2BannedChanged = IsMapV2BannedChanged(_currentGame, value);
            UnsubscribeCurrentGameRelatedEvents(_currentGame);
            _currentGame = value;
            SubscribeCurrentGameRelatedEvents(CurrentGame);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentGame)));
            CurrentGameChanged?.Invoke(this, EventArgs.Empty);
            if (oldPickedMap != CurrentGame.PickedMap)
            {
                PickedMapChanged?.Invoke(this, EventArgs.Empty);
            }

            if (oldGameProgress != CurrentGame.GameProgress)
            {
                GameProgressChanged?.Invoke(this, EventArgs.Empty);
            }

            if (isMapV2BannedChanged)
            {
                MapV2BannedChanged?.Invoke(this, EventArgs.Empty);
            }

            PublishMapV2PickingBorderStateForAllMaps();
        }
    }

    public void NewGame()
    {
        Team surTeam;
        Team hunTeam;
        if (HomeTeam.Camp == Camp.Sur)
        {
            surTeam = HomeTeam;
            hunTeam = AwayTeam;
        }
        else
        {
            surTeam = AwayTeam;
            hunTeam = HomeTeam;
        }

        var pickedMap = CurrentGame.PickedMap;
        var bannedMap = CurrentGame.BannedMap;
        var mapV2Dictionary = CurrentGame.MapV2Dictionary;
        var gameProgress = CurrentGame.GameProgress;
        var matchScore = CurrentGame.MatchScore.Clone();

        CurrentGame =
            new Game(surTeam, hunTeam, gameProgress, pickedMap, bannedMap, mapV2Dictionary, matchScore: matchScore);

        _infoBarService
            .ShowSuccessInfoBar($"{I18nHelper.GetLocalizedString(AppI18nDictionaries.Game, "NewGameHasBeenCreated")}\n{CurrentGame.Guid}");
    }

    public async Task ImportGameAsync(string filePath)
    {
        try
        {
            var json = await File.ReadAllTextAsync(filePath);
            var hasSerializedMatchScore = HasSerializedMatchScore(json);
            var legacyScoreSnapshot = LegacyScoreSnapshot.FromJson(json);

            // Use a custom converter to resolve Character instances to the global shared instances
            var options = new JsonSerializerOptions(_jsonSerializerOptions);
            options.Converters.Add(new CharacterIdentityJsonConverter(SurCharaDict, HunCharaDict));

            var importedGame = JsonSerializer.Deserialize<Game>(json, options)
                               ?? throw new InvalidOperationException("Failed to deserialize game data.");

            // 更新队伍信息
            if (importedGame.SurTeam.TeamType == TeamType.HomeTeam)
            {
                HomeTeam.ImportTeamInfo(importedGame.SurTeam);
                AwayTeam.ImportTeamInfo(importedGame.HunTeam);
            }
            else
            {
                HomeTeam.ImportTeamInfo(importedGame.HunTeam);
                AwayTeam.ImportTeamInfo(importedGame.SurTeam);
            }

            // 导入的是当前生效状态；清除旧暂存记录，避免创建 Game 时覆盖导入的全局禁选。
            HomeTeam.ClearGlobalBanRecords();
            AwayTeam.ClearGlobalBanRecords();

            if (HomeTeam.Camp == AwayTeam.Camp) throw new OperationCanceledException("Invalid game record");

            Team surTeam, hunTeam;
            if (HomeTeam.Camp == Camp.Sur)
            {
                surTeam = HomeTeam;
                hunTeam = AwayTeam;
            }
            else
            {
                surTeam = AwayTeam;
                hunTeam = HomeTeam;
            }

            foreach (var pair in CurrentGame.MapV2Dictionary)
            {
                if (!importedGame.MapV2Dictionary.TryGetValue(pair.Key, out var importedMapV2))
                {
                    _logger.LogWarning(
                        "Imported game {FilePath} is missing MapV2 key {MapKey}; keeping current default map state.",
                        filePath,
                        pair.Key);
                    continue;
                }

                pair.Value.IsPicked = importedMapV2.IsPicked;
                pair.Value.IsBanned = importedMapV2.IsBanned;
                pair.Value.IsGloballyDisabled = importedMapV2.IsGloballyDisabled;
                pair.Value.IsCampVisible = importedMapV2.IsCampVisible;
                pair.Value.IsBreathing = importedMapV2.IsBreathing;
                pair.Value.OperationTeam = importedMapV2.OperationTeam;
            }

            var importedMatchScore = importedGame.MatchScore.Clone();
            var shouldKeepLegacyScoreMirror = !hasSerializedMatchScore || !HasRecordedMatchScore(importedMatchScore);
            if (shouldKeepLegacyScoreMirror && legacyScoreSnapshot.HasScore)
            {
                _logger.LogWarning(
                    "Imported game {FilePath} contains legacy Team.Score without usable MatchScore. " +
                    "Keeping MatchScore default because per-half history cannot be reconstructed; legacy score mirror is preserved.",
                    filePath);
            }

            CurrentGame = new Game(surTeam, hunTeam, importedGame.GameProgress, importedGame.PickedMap,
                importedGame.BannedMap,
                CurrentGame.MapV2Dictionary, importedGame.Guid, importedGame.StartTime,
                importedGame.SurPlayersData, importedGame.HunPlayerData,
                NormalizeBanList(importedGame.CurrentSurBannedList),
                NormalizeBanList(importedGame.CurrentHunBannedList),
                importedMatchScore);

            if (shouldKeepLegacyScoreMirror)
            {
                legacyScoreSnapshot.ApplyTo(CurrentGame);
            }

            _logger.LogInformation("Game imported successfully from {FilePath}", filePath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to import game from {FilePath}", filePath);
            throw;
        }
    }

    private void OnTeamSwapped(object? sender, EventArgs args) => TeamSwapped?.Invoke(this, EventArgs.Empty);

    private void SubscribeCurrentGameRelatedEvents(Game game)
    {
        game.TeamSwapped += OnTeamSwapped;
        game.PropertyChanged += OnCurrentGamePropertyChanged;
        foreach (var mapV2 in game.MapV2Dictionary.Values)
        {
            mapV2.PropertyChanged += OnMapV2PropertyChanged;
        }
    }

    private void UnsubscribeCurrentGameRelatedEvents(Game game)
    {
        game.TeamSwapped -= OnTeamSwapped;
        game.PropertyChanged -= OnCurrentGamePropertyChanged;
        foreach (var mapV2 in game.MapV2Dictionary.Values)
        {
            mapV2.PropertyChanged -= OnMapV2PropertyChanged;
        }
    }

    private void OnCurrentGamePropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(Game.PickedMap))
        {
            PickedMapChanged?.Invoke(this, EventArgs.Empty);
        }

        if (args.PropertyName == nameof(Game.GameProgress))
        {
            GameProgressChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnMapV2PropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MapV2.IsPicked) && sender is MapV2 { IsPicked: true })
        {
            IsMapV2Breathing = false;
        }

        if (args.PropertyName == nameof(MapV2.IsBanned) || args.PropertyName == nameof(MapV2.IsGloballyDisabled))
        {
            MapV2BannedChanged?.Invoke(this, EventArgs.Empty);
            if (sender is MapV2 mapV2)
            {
                PublishMapV2PickingBorderState(mapV2);
            }
        }
    }

    private void PublishMapV2PickingBorderStateForAllMaps()
    {
        foreach (var mapV2 in CurrentGame.MapV2Dictionary.Values)
        {
            PublishMapV2PickingBorderState(mapV2);
        }
    }

    private void PublishMapV2PickingBorderState(MapV2 mapV2)
    {
        var mapKey = CurrentGame.MapV2Dictionary
            .FirstOrDefault(pair => ReferenceEquals(pair.Value, mapV2))
            .Key;
        if (string.IsNullOrWhiteSpace(mapKey))
        {
            return;
        }

        MapV2PickingBorderStateChanged?.Invoke(
            this,
            new MapV2PickingBorderStateChangedEventArgs(
                mapKey,
                IsMapV2Breathing,
                mapV2.IsVisuallyBanned));
    }

    private static bool IsMapV2BannedChanged(Game oldGame, Game newGame)
    {
        if (ReferenceEquals(oldGame.MapV2Dictionary, newGame.MapV2Dictionary))
        {
            return false;
        }

        if (oldGame.MapV2Dictionary.Count != newGame.MapV2Dictionary.Count)
        {
            return true;
        }

        foreach (var (mapName, oldMapV2) in oldGame.MapV2Dictionary)
        {
            if (!newGame.MapV2Dictionary.TryGetValue(mapName, out var newMapV2))
            {
                return true;
            }

            if (oldMapV2.IsBanned != newMapV2.IsBanned)
            {
                return true;
            }

            if (oldMapV2.IsGloballyDisabled != newMapV2.IsGloballyDisabled)
            {
                return true;
            }
        }

        return false;
    }

    #endregion

    #region 角色字典

    /// <summary>
    /// 求生者角色字典
    /// </summary>
    public SortedDictionary<string, Character> SurCharaDict { get; set; }

    /// <summary>
    /// 监管者角色字典
    /// </summary>
    public SortedDictionary<string, Character> HunCharaDict { get; set; }

    #endregion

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

    private static ObservableCollection<Character?>? NormalizeBanList(ObservableCollection<Character?>? banList) =>
        banList is { Count: > 0 } ? banList : null;

    private static bool HasSerializedMatchScore(string json)
    {
        var root = JsonNode.Parse(json)?.AsObject();
        return root?.ContainsKey(nameof(Game.MatchScore)) == true;
    }

    private static bool HasRecordedMatchScore(neo_bpsys_wpf.Core.Models.ScoreSystem.MatchScoreState matchScore) =>
        matchScore.Games
            .SelectMany(game => new[] { game.FirstHalf, game.SecondHalf })
            .Any(half => half.Result != null);

    private sealed record LegacyScoreSnapshot(ScoreSnapshot? SurScore, ScoreSnapshot? HunScore)
    {
        public bool HasScore => SurScore?.HasScore == true || HunScore?.HasScore == true;

        public static LegacyScoreSnapshot FromJson(string json)
        {
            try
            {
                var root = JsonNode.Parse(json)?.AsObject();
                return new LegacyScoreSnapshot(
                    ScoreSnapshot.FromTeamNode(root?[nameof(Game.SurTeam)]),
                    ScoreSnapshot.FromTeamNode(root?[nameof(Game.HunTeam)]));
            }
            catch (JsonException)
            {
                return new LegacyScoreSnapshot(null, null);
            }
        }

        public void ApplyTo(Game game)
        {
            SurScore?.ApplyTo(game.SurTeam.Score);
            HunScore?.ApplyTo(game.HunTeam.Score);
        }
    }

    private sealed record ScoreSnapshot(int Win, int Tie, int GameScores)
    {
        public bool HasScore => Win != 0 || Tie != 0 || GameScores != 0;

        public static ScoreSnapshot? FromTeamNode(JsonNode? teamNode)
        {
            var scoreNode = teamNode?["Score"];
            if (scoreNode is null)
            {
                return null;
            }

            return new ScoreSnapshot(
                ReadInt(scoreNode["Win"]),
                ReadInt(scoreNode["Tie"]),
                ReadInt(scoreNode["GameScores"]));
        }

        public void ApplyTo(Score score)
        {
            score.Win = Win;
            score.Tie = Tie;
            score.GameScores = GameScores;
        }

        private static int ReadInt(JsonNode? node) =>
            node is JsonValue jsonValue && jsonValue.TryGetValue<int>(out var value)
                ? value
                : 0;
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

    /// <summary>
    /// 是否显示辅助特质
    /// </summary>
    private bool _isTraitVisible = true;

    public bool IsTraitVisible
    {
        get => _isTraitVisible;
        set
        {
            if (_isTraitVisible == value) return;
            var oldValue = _isTraitVisible;
            _isTraitVisible = value;
            IsTraitVisibleChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// 是否是BO3模式
    /// </summary>
    private bool _isBo3Mode;

    public bool IsBo3Mode
    {
        get => _isBo3Mode;
        set
        {
            if (_isBo3Mode == value) return;
            var oldValue = _isBo3Mode;
            _isBo3Mode = value;
            WeakReferenceMessenger.Default.Send(new PropertyChangedMessage<bool>(this, nameof(IsBo3Mode), oldValue,
                value));
            IsBo3ModeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool _isMapV2Breathing;

    /// <summary>
    /// 地图V2呼吸灯是否开启
    /// </summary>
    public bool IsMapV2Breathing
    {
        get => _isMapV2Breathing;
        set
        {
            if (_isMapV2Breathing == value) return;
            _isMapV2Breathing = value;
            foreach (var mapValue in CurrentGame.MapV2Dictionary.Values)
            {
                mapValue.IsBreathing = value;
            }

            IsMapV2BreathingChanged?.Invoke(this, EventArgs.Empty);
            PublishMapV2PickingBorderStateForAllMaps();
        }
    }

    private bool _isMapV2CampVisible;

    /// <summary>
    /// 地图V2阵营是否可见
    /// </summary>
    public bool IsMapV2CampVisible
    {
        get => _isMapV2CampVisible;
        set
        {
            if (_isMapV2CampVisible == value) return;
            _isMapV2CampVisible = value;
            IsMapV2CampVisibleChanged?.Invoke(this, EventArgs.Empty);
            foreach (var mapValue in CurrentGame.MapV2Dictionary.Values)
            {
                mapValue.IsCampVisible = value;
            }
        }
    }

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

    private class CharacterIdentityJsonConverter : JsonConverter<Character>
    {
        private readonly IDictionary<string, Character> _surDict;
        private readonly IDictionary<string, Character> _hunDict;

        public CharacterIdentityJsonConverter(IDictionary<string, Character> surDict,
            IDictionary<string, Character> hunDict)
        {
            _surDict = surDict;
            _hunDict = hunDict;
        }

        public override Character? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null) return null;

            using var jsonDoc = JsonDocument.ParseValue(ref reader);
            var root = jsonDoc.RootElement;

            if (root.TryGetProperty("Camp", out var campProp) &&
                root.TryGetProperty("Name", out var nameProp))
            {
                var camp = campProp.Deserialize<Camp>(options);
                var name = nameProp.GetString();

                if (!string.IsNullOrEmpty(name))
                {
                    if (camp == Camp.Sur && _surDict.TryGetValue(name, out var surCharacter))
                    {
                        return surCharacter;
                    }

                    if (camp == Camp.Hun && _hunDict.TryGetValue(name, out var hunCharacter))
                    {
                        return hunCharacter;
                    }
                }
            }

            // Fallback: manually construct
            var nameFallback = root.GetProperty("Name").GetString() ?? string.Empty;
            var campFallback = root.GetProperty("Camp").Deserialize<Camp>(options);
            var imageFileName = root.GetProperty("ImageFileName").GetString() ?? string.Empty;

            string? abbrev = null;
            if (root.TryGetProperty("Abbrev", out var abbrevProp))
                abbrev = abbrevProp.GetString();

            string? fullSpell = null;
            if (root.TryGetProperty("FullSpell", out var fullSpellProp))
                fullSpell = fullSpellProp.GetString();

            return new Character(nameFallback, campFallback, imageFileName, abbrev, fullSpell);
        }

        public override void Write(Utf8JsonWriter writer, Character value, JsonSerializerOptions options)
        {
            JsonSerializer.Serialize(writer, value, value.GetType(), FlattenOptions(options));
        }

        private JsonSerializerOptions FlattenOptions(JsonSerializerOptions options)
        {
            var newOptions = new JsonSerializerOptions(options);
            for (var i = newOptions.Converters.Count - 1; i >= 0; i--)
            {
                if (newOptions.Converters[i] is CharacterIdentityJsonConverter)
                {
                    newOptions.Converters.RemoveAt(i);
                }
            }

            return newOptions;
        }
    }
}
