using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.Messaging.Messages;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Attributes;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Events;
using neo_bpsys_wpf.Core.Helpers;
using neo_bpsys_wpf.Core.Messages;
using neo_bpsys_wpf.Core.Services.Registry;
using neo_bpsys_wpf.Helpers;
using neo_bpsys_wpf.Controls.Modern.Navigation;
using neo_bpsys_wpf.ProductTour;
using neo_bpsys_wpf.Tutorial;
using neo_bpsys_wpf.Views.Pages;
using neo_bpsys_wpf.ViewModels;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Game = neo_bpsys_wpf.Core.Models.Game;

namespace neo_bpsys_wpf.ViewModels.Windows;

public partial class MainWindowViewModel :
    ViewModelBase,
    IRecipient<ValueChangedMessage<string>>,
    IRecipient<PropertyChangedMessage<bool>>,
    IRecipient<PropertyChangedMessage<int>>,
    IRecipient<HighlightMessage>
{
    /// <summary>主导航插件入口的待更新数量。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPluginUpdates))]
    public partial int PluginUpdateCount { get; set; }

    /// <summary>是否有可更新插件。</summary>
    public bool HasPluginUpdates => PluginUpdateCount > 0;

    /// <summary>是否发现应用更新。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AppUpdateCount))]
    public partial bool HasAppUpdate { get; set; }

    /// <summary>应用更新角标数量。</summary>
    public int AppUpdateCount => HasAppUpdate ? 1 : 0;
#pragma warning disable CS8618
    public MainWindowViewModel()
#pragma warning restore CS8618
    {
        // Decorative constructor for design-time only.
    }

    private readonly ISharedDataService _sharedDataService;
    private readonly IFilePickerService _filePickerService;
    private readonly ISettingsHostService _settingsHostService;
    private readonly IContentDialogService _contentDialogService;

    private readonly JsonSerializerOptions _jsonSerializerOptions = new()
    {
        WriteIndented = true,
        Converters =
        {
            new JsonStringEnumConverter()
        }
    };

    private readonly IGameGuidanceService _gameGuidanceService;
    private readonly IInfoBarService _infoBarService;
    private readonly ITutorialSignalService _tutorialSignalService;
    private readonly ILogger<MainWindowViewModel> _logger;
    private readonly ISmartBpAutoRecognitionGlobalControl _smartBpAutoRecognitionGlobalControl;
    private readonly IGlobalRestartService _globalRestartService;
    private bool _isThemeApplying;
    private bool _themeChangePending;

    /// <summary>主窗口公告中心。</summary>
    public AnnouncementCenterViewModel AnnouncementCenter { get; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StopSmartBpAutoRecognitionCommand))]
    public partial bool IsSmartBpAutoRecognitionRunning { get; set; }

    [ObservableProperty]
    public partial ApplicationTheme ApplicationTheme { get; set; } = ApplicationTheme.Dark;

    partial void OnApplicationThemeChanged(ApplicationTheme value)
    {
        ThemeTransitionBus.NotifyStarted();
    }

    private bool _isGuidanceStarted;

    public bool IsGuidanceStarted
    {
        get => _isGuidanceStarted;
        set
        {
            _isGuidanceStarted = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanGameProgressChange));
        }
    }

    public Game CurrentGame => _sharedDataService.CurrentGame;

    public bool CanGameProgressChange => !IsGuidanceStarted;

    private GameProgress _selectedGameProgress = GameProgress.Free;

    public string RemainingSeconds => _sharedDataService.RemainingSeconds;

    public GameProgress SelectedGameProgress
    {
        get => _selectedGameProgress;
        set => SetPropertyWithAction(ref _selectedGameProgress, value, _ =>
        {
            _selectedGameProgress = value;
            CurrentGame.GameProgress = _selectedGameProgress;
            if (_selectedGameProgress == GameProgress.Game1FirstHalf)
            {
                _tutorialSignalService.Publish(TutorialSignalIds.GameProgressSelectedBo1FirstHalf, _selectedGameProgress);
            }

        });
    }

    [ObservableProperty]
    public partial string ActionName { get; set; } = string.Empty;

    public MainWindowViewModel(
        ISharedDataService sharedDataService,
        IGameGuidanceService gameGuidanceService,
        IInfoBarService infoBarService,
        IFilePickerService filePickerService,
        ISettingsHostService settingsHostService,
        IContentDialogService contentDialogService,
        ITutorialSignalService tutorialSignalService,
        ISmartBpAutoRecognitionGlobalControl smartBpAutoRecognitionGlobalControl,
        IGlobalRestartService globalRestartService,
        AnnouncementCenterViewModel announcementCenter,
        ILogger<MainWindowViewModel> logger,
        IUpdaterService updaterService)
    {
        _sharedDataService = sharedDataService;
        _gameGuidanceService = gameGuidanceService;
        _infoBarService = infoBarService;
        _filePickerService = filePickerService;
        _settingsHostService = settingsHostService;
        _contentDialogService = contentDialogService;
        _tutorialSignalService = tutorialSignalService;
        _smartBpAutoRecognitionGlobalControl = smartBpAutoRecognitionGlobalControl;
        _globalRestartService = globalRestartService;
        AnnouncementCenter = announcementCenter;
        _logger = logger;
        _isGuidanceStarted = false;
        _jsonSerializerOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() },
        };
        GameList = GameListBo5;
        IsBo3Mode = _sharedDataService.IsBo3Mode;
        BuildNavigationMenuItems();
        void RefreshAppUpdate()
        {
            void Refresh() => HasAppUpdate = !string.IsNullOrEmpty(updaterService.NewVersionInfo?.TagName)
                && !string.Equals(updaterService.NewVersionInfo.TagName, AppConstants.AppVersion, StringComparison.OrdinalIgnoreCase);
            if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess()) dispatcher.Invoke(Refresh);
            else Refresh();
        }
        updaterService.NewVersionInfoChanged += (_, _) => RefreshAppUpdate();
        RefreshAppUpdate();
        sharedDataService.CountDownValueChanged += (_, _) => OnPropertyChanged(nameof(RemainingSeconds));
        sharedDataService.CurrentGameChanged += (_, _) => OnPropertyChanged(nameof(CurrentGame));
        IsSmartBpAutoRecognitionRunning = smartBpAutoRecognitionGlobalControl.IsRunning;
        smartBpAutoRecognitionGlobalControl.StateChanged += (_, _) =>
            IsSmartBpAutoRecognitionRunning = smartBpAutoRecognitionGlobalControl.IsRunning;

        // 订阅对局引导服务的显式事件
        _gameGuidanceService.GuidanceStateChanged += (_, args) =>
        {
            IsGuidanceStarted = args.IsStarted;
        };

        _gameGuidanceService.GuidanceStepChanged += (_, args) =>
        {
            ActionName = GetGuidanceActionDisplayName(args.Action);
            _tutorialSignalService.Publish(
                TutorialSignalIds.GuidanceStepChanged,
                new
                {
                    args.Action,
                    ActionName
                });
        };

        _gameGuidanceService.GuidanceHighlightChanged += (_, args) =>
        {
            IsSwapHighlighted = args.GameAction == GameAction.PickCamp;
            IsEndGuidanceHighlighted = args.GameAction == GameAction.EndGuidance;
        };

        _sharedDataService.GameProgressChanged += (_, _) =>
        {
            SyncSelectedGameProgressFromCurrentGame();
        };

        _globalRestartService.RestartRequiredStateChanged += (_, _) =>
            OnPropertyChanged(nameof(IsRestartRequired));
    }

    public bool IsRestartRequired => _globalRestartService.IsRestartRequired;

    private bool CanStopSmartBpAutoRecognition() => IsSmartBpAutoRecognitionRunning;

    private void SyncSelectedGameProgressFromCurrentGame()
    {
        if (_selectedGameProgress == CurrentGame.GameProgress)
        {
            return;
        }

        _selectedGameProgress = CurrentGame.GameProgress;
        OnPropertyChanged(nameof(SelectedGameProgress));
    }

    [RelayCommand(CanExecute = nameof(CanStopSmartBpAutoRecognition))]
    private Task StopSmartBpAutoRecognitionAsync() => _smartBpAutoRecognitionGlobalControl.StopAsync();

    [RelayCommand]
    private Task ForceSmartBpSyncGameStateAsync() => _smartBpAutoRecognitionGlobalControl.ForceSyncGameStateAsync();

    private void BuildNavigationMenuItems()
    {
        foreach (var info in BackendPagesRegistryService.BuildTree().Children)
        {
            if (info.ContentType == null) continue;
            switch (info.Category)
            {
                case BackendPageCategory.Internal:
                    MenuItems.Add(CreateModernNavigationItem(info));
                    break;
                case BackendPageCategory.External:
                    var item = CreateModernNavigationItem(info);
                    if (info.ContentType == typeof(PluginPage))
                        item.InfoBadge = CreateUpdateBadge(nameof(PluginUpdateCount), nameof(HasPluginUpdates));
                    if (info.ContentType == typeof(SettingPage))
                        item.InfoBadge = CreateUpdateBadge(nameof(AppUpdateCount), nameof(HasAppUpdate));
                    FooterMenuItems.Insert(0, item);
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }
    }

    private static ModernNavigationViewItem CreateModernNavigationItem(BackendNavigationNode info) => new()
    {
        Content = info.Name,
        Icon = info.Icon,
        TargetPageType = info.ContentType,
        TargetPageTag = info.Id
    };

    private InfoBadge CreateUpdateBadge(string countProperty, string visibilityProperty)
    {
        var badge = new InfoBadge();
        badge.SetBinding(InfoBadge.ValueProperty, new System.Windows.Data.Binding(countProperty) { Source = this });
        badge.SetBinding(UIElement.VisibilityProperty, new System.Windows.Data.Binding(visibilityProperty)
        { Source = this, Converter = new BooleanToVisibilityConverter() });
        return badge;
    }

    [RelayCommand]
    private async Task ThemeSwitchAsync()
    {
        // 主题资源字典切换是同步重活；快速连点只保留最近一次待处理切换，避免排队多次字典替换。
        if (_isThemeApplying)
        {
            _themeChangePending = true;
            return;
        }

        _isThemeApplying = true;
        try
        {
            do
            {
                _themeChangePending = false;
                await Task.Delay(60);
                // 主题实际应用可能来自主题按钮以外的入口（系统主题跟随、快捷键、插件），
                // 这里再广播一次，保证主窗口遮罩与页面级淡入淡出不会因属性路径缺失而丢失。
                Helpers.ThemeTransitionBus.NotifyStarted();
                var themeStopwatch = System.Diagnostics.Stopwatch.StartNew();
                ApplicationThemeManager.Apply(ApplicationTheme);
                themeStopwatch.Stop();
                neo_bpsys_wpf.Core.Rendering.FrontedRenderDiagnostics.RecordEvent(
                    $"themeApply:{ApplicationTheme}",
                    themeStopwatch.Elapsed.TotalMilliseconds);
                _logger.LogInformation(
                    "Theme switch applied: {Theme}, {ElapsedMs:F1} ms",
                    ApplicationTheme,
                    themeStopwatch.Elapsed.TotalMilliseconds);
            }
            while (_themeChangePending);
        }
        finally
        {
            _isThemeApplying = false;
        }
    }

    [RelayCommand]
    private void Swap()
    {
        _sharedDataService.CurrentGame.Swap();
        OnPropertyChanged();
    }

    [RelayCommand]
    private async Task SaveGameInfoAsync()
    {
        try
        {
            var outputDirectory = await ResolveGameStateSaveDirectoryAsync();
            if (outputDirectory is null)
            {
                return;
            }

            var json = JsonSerializer.Serialize(CurrentGame, _jsonSerializerOptions);
            var fullPath = Path.Combine(outputDirectory, $"{CurrentGame.StartTime:yyyy-MM-dd-HH-mm-ss}.json");
            if (!Directory.Exists(outputDirectory))
                Directory.CreateDirectory(outputDirectory);
            await File.WriteAllTextAsync(fullPath, json);
            await MessageBoxHelper.ShowInfoAsync($"{I18nHelper.GetLocalizedString(AppI18nDictionaries.Shell, "SaveSuccessfullyTo")}\n{fullPath}",
                I18nHelper.GetLocalizedString(AppI18nDictionaries.Shell, "SaveInfo"));
            _logger.LogInformation("Save game {CurrentGameGuid} info successfully", CurrentGame.Guid);
        }
        catch (Exception ex)
        {
            await MessageBoxHelper.ShowInfoAsync($"{I18nHelper.GetLocalizedString(AppI18nDictionaries.Shell, "SaveFailed")}\n{ex.Message}",
                I18nHelper.GetLocalizedString(AppI18nDictionaries.Shell, "SaveInfo"));
            _logger.LogError("Save game {CurrentGameGuid} info failed\n{ExMessage}", CurrentGame.Guid, ex.Message);
        }
    }

    private async Task<string?> ResolveGameStateSaveDirectoryAsync()
    {
        var settings = _settingsHostService.Settings;
        var canReuseConfiguredDirectory = settings.IsGameStateSaveDirectoryPromptSuppressed
            && !string.IsNullOrWhiteSpace(settings.GameStateSaveDirectory)
            && Directory.Exists(settings.GameStateSaveDirectory);

        if (canReuseConfiguredDirectory)
        {
            return settings.GameStateSaveDirectory;
        }

        var selectedDirectory = _filePickerService.PickFolder();
        if (string.IsNullOrWhiteSpace(selectedDirectory))
        {
            return null;
        }

        settings.GameStateSaveDirectory = selectedDirectory;
        settings.IsGameStateSaveDirectoryPromptSuppressed = await MessageBoxHelper.ShowConfirmAsync(
            I18nHelper.GetLocalizedString(AppI18nDictionaries.Shell, "DoNotAskGameStateSaveDirectoryAgain"),
            I18nHelper.GetLocalizedString(AppI18nDictionaries.Shell, "SaveInfo"),
            I18nHelper.GetLocalizedString(AppI18nDictionaries.Common, "Yes"),
            I18nHelper.GetLocalizedString(AppI18nDictionaries.Common, "Cancel"));
        await _settingsHostService.SaveConfigAsync();
        return selectedDirectory;
    }

    [RelayCommand]
    private async Task ImportGameInfoAsync()
    {
        var filePath = _filePickerService.PickJsonFile();

        if (string.IsNullOrEmpty(filePath))
            return;

        try
        {
            await _sharedDataService.ImportGameAsync(filePath);
            _infoBarService
                .ShowSuccessInfoBar(
                $"{I18nHelper.GetLocalizedString(AppI18nDictionaries.Shell, "ImportSuccessfullyFrom")}\n{filePath}");
            _logger.LogInformation("Import game info successfully from {FilePath}", filePath);
        }
        catch (JsonException ex)
        {
            await MessageBoxHelper.ShowErrorAsync(
                $"{I18nHelper.GetLocalizedString(AppI18nDictionaries.Team, "JsonFileFormatError")}\n{ex.Message}");
            _logger.LogError("Import game info failed: JSON format error\n{ExMessage}", ex.Message);
        }
        catch (Exception ex)
        {
            await MessageBoxHelper.ShowErrorAsync($"{I18nHelper.GetLocalizedString(AppI18nDictionaries.Shell, "ImportFailed")}\n{ex.Message}");
            _logger.LogError("Import game info failed from {FilePath}\n{ExMessage}", filePath, ex.Message);
        }
    }


    [RelayCommand]
    private void TimerStart()
    {
        if (int.TryParse(TimerTime, out var time))
        {
            _sharedDataService.TimerStart(time);
        }
        else
        {
            _ = MessageBoxHelper.ShowErrorAsync(I18nHelper.GetLocalizedString(AppI18nDictionaries.Shell, "InvalidInput"));
            _logger.LogError("Timer input is not valid");
        }
    }

    [RelayCommand]
    private void TimerStop()
    {
        _sharedDataService.TimerStop();
    }

    [RelayCommand]
    private async Task NextGameAsync()
    {
        if (_settingsHostService.Settings.IsNextGameConfirmationSuppressed)
        {
            StartNewGameAndAdvanceToNextGame();
            return;
        }

        var doNotAskAgain = new CheckBox
        {
            Content = I18nHelper.GetLocalizedString(AppI18nDictionaries.Shell, "DoNotAskNextGameAgain"),
            Margin = new Thickness(0, 12, 0, 0)
        };
        var canAdvance = CanAdvanceToNextGame();
        var dialog = new ContentDialog
        {
            Title = I18nHelper.GetLocalizedString(AppI18nDictionaries.Shell, "StartNewGame"),
            Content = new StackPanel
            {
                Children =
                {
                    new System.Windows.Controls.TextBlock
                    {
                        Text = I18nHelper.GetLocalizedString(AppI18nDictionaries.Shell, "ResetAndMoveToNextGameQuestion"),
                        TextWrapping = TextWrapping.Wrap
                    },
                    doNotAskAgain
                }
            },
            PrimaryButtonText = I18nHelper.GetLocalizedString(AppI18nDictionaries.Common, "Yes"),
            PrimaryButtonIcon = new SymbolIcon(SymbolRegular.ArrowNext24),
            IsPrimaryButtonEnabled = canAdvance,
            SecondaryButtonText = I18nHelper.GetLocalizedString(AppI18nDictionaries.Shell, "ResetOnly"),
            SecondaryButtonIcon = new SymbolIcon(SymbolRegular.ArrowReset24),
            CloseButtonText = I18nHelper.GetLocalizedString(AppI18nDictionaries.Shell, "ClickedByMistake"),
            CloseButtonIcon = new SymbolIcon(SymbolRegular.Dismiss24)
        };
        var result = await _contentDialogService.ShowAsync(dialog);
        if (result is ContentDialogResult.None)
        {
            return;
        }

        if (doNotAskAgain.IsChecked == true)
        {
            _settingsHostService.Settings.IsNextGameConfirmationSuppressed = true;
            await _settingsHostService.SaveConfigAsync();
        }

        if (result is ContentDialogResult.Primary)
        {
            StartNewGameAndAdvanceToNextGame();
            return;
        }

        StartNewGame();
    }

    private void StartNewGameAndAdvanceToNextGame()
    {
        StartNewGame();
        if (CanAdvanceToNextGame())
        {
            var index = GameList.IndexOf(SelectedGameProgress);
            SelectedGameProgress = GameList.GetAt(index + 1).Key;
            _tutorialSignalService.Publish(TutorialSignalIds.NextGameClicked);
        }
    }

    private void StartNewGame()
    {
        _sharedDataService.NewGame();
        _tutorialSignalService.Publish(TutorialSignalIds.NewGameCreated, CurrentGame);
    }

    private bool CanAdvanceToNextGame() => GameList.IndexOf(SelectedGameProgress) < GameList.Count - 1;

    private static string GetGuidanceActionDisplayName(GameAction action) => action switch
    {
        GameAction.BanMap => I18nHelper.GetLocalizedString(AppI18nDictionaries.Bp, "BanMap"),
        GameAction.PickMap => I18nHelper.GetLocalizedString(AppI18nDictionaries.Bp, "PickMap"),
        GameAction.PickCamp => I18nHelper.GetLocalizedString(AppI18nDictionaries.Bp, "PickCamp"),
        GameAction.BanSur => I18nHelper.GetLocalizedString(AppI18nDictionaries.Bp, "BanSurvivor"),
        GameAction.BanHun => I18nHelper.GetLocalizedString(AppI18nDictionaries.Bp, "BanHunter"),
        GameAction.PickSur => I18nHelper.GetLocalizedString(AppI18nDictionaries.Bp, "PickSurvivor"),
        GameAction.DistributeChara => I18nHelper.GetLocalizedString(AppI18nDictionaries.Game, "DistributeCharacters"),
        GameAction.PickHun => I18nHelper.GetLocalizedString(AppI18nDictionaries.Bp, "PickHunter"),
        GameAction.PickSurTalent => I18nHelper.GetLocalizedString(AppI18nDictionaries.Bp, "PickSurTalent"),
        GameAction.PickHunTalent => I18nHelper.GetLocalizedString(AppI18nDictionaries.Bp, "PickHunTalent"),
        _ => action.ToString()
    };

    [RelayCommand]
    private async Task StartNavigationAsync()
    {
        var result = await _gameGuidanceService.StartGuidance();
        if (string.IsNullOrEmpty(result)) return;
        ActionName = result;
        IsGuidanceStarted = true;
        _tutorialSignalService.Publish(TutorialSignalIds.GameGuidanceStarted, result);
    }

    [RelayCommand]
    private void StopNavigation()
    {
        _gameGuidanceService.StopGuidance();
        IsGuidanceStarted = false;
        ActionName = string.Empty;
        _tutorialSignalService.Publish(TutorialSignalIds.GameGuidanceStopped);
    }

    [RelayCommand]
    private async Task NavigateToNextStepAsync()
    {
        ActionName = await _gameGuidanceService.NextStepAsync() ?? string.Empty;
        _tutorialSignalService.Publish(TutorialSignalIds.GuidanceNextClicked, ActionName);
        await Task.Delay(250);
    }

    [RelayCommand]
    private async Task NavigateToPreviousStepAsync()
    {
        ActionName = await _gameGuidanceService.PrevStepAsync() ?? string.Empty;
        await Task.Delay(250);
    }

    public void Receive(ValueChangedMessage<string> message)
    {
        switch (message.Value)
        {
            case nameof(_sharedDataService.RemainingSeconds):
                OnPropertyChanged(nameof(RemainingSeconds));
                break;
        }
    }

    public void Receive(PropertyChangedMessage<bool> message)
    {
        switch (message.PropertyName)
        {
            case nameof(IGameGuidanceService.IsGuidanceStarted)
                when message.NewValue != IsGuidanceStarted:
                IsGuidanceStarted = message.NewValue;
                break;
        }
    }

    /// <summary>接收插件目录的待更新数量变化。</summary>
    /// <param name="message">插件更新数量消息。</param>
    public void Receive(PropertyChangedMessage<int> message)
    {
        if (message.Sender is Pages.PluginPageViewModel
            && message.PropertyName == nameof(Pages.PluginPageViewModel.InstalledPluginUpdateCount))
            PluginUpdateCount = message.NewValue;
    }

    private bool _isBo3Mode;

    public bool IsBo3Mode
    {
        get => _isBo3Mode;
        set => SetPropertyWithAction(ref _isBo3Mode, value, _ =>
        {
            _sharedDataService.IsBo3Mode = _isBo3Mode;
            if (SelectedGameProgress > GameProgress.Game3SecondHalf)
            {
                SelectedGameProgress = GameProgress.Free;
            }

            GameList = !IsBo3Mode ? GameListBo5 : GameListBo3;
        });
    }

    [ObservableProperty]
    public partial bool IsSwapHighlighted { get; set; }

    [ObservableProperty]
    public partial bool IsEndGuidanceHighlighted { get; set; }

    public void Receive(HighlightMessage message)
    {
        IsSwapHighlighted = message.GameAction == GameAction.PickCamp;
        IsEndGuidanceHighlighted = message.GameAction == GameAction.EndGuidance;
    }

    public string TimerTime { get; set; } = "30";

    public List<int> RecommendTimerList { get; } = [30, 45, 60, 90, 120, 150, 180];

    [ObservableProperty]
    public partial OrderedDictionary<GameProgress, string> GameList { get; set; }

    private static OrderedDictionary<GameProgress, string> GameListBo5 => new()
    {
        { GameProgress.Free, "Free" },
        { GameProgress.Game1FirstHalf, "Game1FirstHalf" },
        { GameProgress.Game1SecondHalf, "Game1SecondHalf" },
        { GameProgress.Game2FirstHalf, "Game2FirstHalf" },
        { GameProgress.Game2SecondHalf, "Game2SecondHalf" },
        { GameProgress.Game3FirstHalf, "Game3FirstHalf" },
        { GameProgress.Game3SecondHalf, "Game3SecondHalf" },
        { GameProgress.Game4FirstHalf, "Game4FirstHalf" },
        { GameProgress.Game4SecondHalf, "Game4SecondHalf" },
        { GameProgress.Game5FirstHalf, "Game5FirstHalf" },
        { GameProgress.Game5SecondHalf, "Game5SecondHalf" },
        { GameProgress.Game5OvertimeFirstHalf, "Game5OvertimeFirstHalf" },
        { GameProgress.Game5OvertimeSecondHalf, "Game5OvertimeSecondHalf" },
    };

    private static OrderedDictionary<GameProgress, string> GameListBo3 => new()
    {
        { GameProgress.Free, "Free" },
        { GameProgress.Game1FirstHalf, "Game1FirstHalf" },
        { GameProgress.Game1SecondHalf, "Game1SecondHalf" },
        { GameProgress.Game2FirstHalf, "Game2FirstHalf" },
        { GameProgress.Game2SecondHalf, "Game2SecondHalf" },
        { GameProgress.Game3FirstHalf, "Game3FirstHalf" },
        { GameProgress.Game3SecondHalf, "Game3SecondHalf" },
        { GameProgress.Game3OvertimeFirstHalf, "Game3OvertimeFirstHalf" },
        { GameProgress.Game3OvertimeSecondHalf, "Game3OvertimeSecondHalf" }
    };

    public ObservableCollection<ModernNavigationViewItem> MenuItems { get; } = [];

    public ObservableCollection<ModernNavigationViewItem> FooterMenuItems { get; } = [];
}
