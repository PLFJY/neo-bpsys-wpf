using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using neo_bpsys_wpf.Controls.Modern.Navigation;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Models;
using neo_bpsys_wpf.Core.Services.Registry;
using neo_bpsys_wpf.Helpers;
using System.Collections.ObjectModel;
using Wpf.Ui.Appearance;

namespace neo_bpsys_wpf.ViewModels.Windows;

public partial class MainWindowViewModel : ObservableObject
{
    private readonly ISharedDataService _sharedData;
    public MainWindowViewModel(ISharedDataService sharedData)
    {
        _sharedData = sharedData;
        foreach (var node in BackendPagesRegistryService.BuildTree().Children)
        {
            var item = new ModernNavigationViewItem { Content = node.Name, Icon = node.Icon, TargetPageType = node.ContentType, TargetPageTag = node.Id };
            (node.Category == BackendPageCategory.Internal ? MenuItems : FooterMenuItems).Add(item);
        }
        sharedData.CountDownValueChanged += (_, _) => OnPropertyChanged(nameof(RemainingSeconds));
    }

    /// <summary>当前对局。</summary>
    public Game CurrentGame => _sharedData.CurrentGame;
    /// <summary>倒计时显示。</summary>
    public string RemainingSeconds => _sharedData.RemainingSeconds;
    /// <summary>后台导航项。</summary>
    public ObservableCollection<ModernNavigationViewItem> MenuItems { get; } = [];
    /// <summary>底部导航项。</summary>
    public ObservableCollection<ModernNavigationViewItem> FooterMenuItems { get; } = [];
    /// <summary>应用主题。</summary>
    [ObservableProperty] public partial ApplicationTheme ApplicationTheme { get; set; } = ApplicationTheme.Dark;

    [RelayCommand]
    private void ThemeSwitch()
    {
        ApplicationTheme = ApplicationTheme == ApplicationTheme.Dark ? ApplicationTheme.Light : ApplicationTheme.Dark;
        ThemeTransitionBus.NotifyStarted();
        ApplicationThemeManager.Apply(ApplicationTheme);
    }
}
