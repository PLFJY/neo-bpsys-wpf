using System.Windows;
using System.Windows.Controls;
using neo_bpsys_wpf.Core.Attributes;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Controls.Modern.Navigation;
using neo_bpsys_wpf.Views.Pages.Plugin;
using Wpf.Ui.Controls;
using neo_bpsys_wpf.ViewModels.Pages;
using System.ComponentModel;

namespace neo_bpsys_wpf.Views.Pages;

/// <summary>
/// PluginPage.xaml 的交互逻辑
/// </summary>
[BackendPageInfo("94ABE666-EB81-4244-BDA2-A5E6486FB091",
    "Plugins",
    SymbolRegular.AppsAddIn24,
    BackendPageCategory.External)]
public partial class PluginPage : Page
{
    private readonly Helpers.LocalTabNavigation _tabs;
    private PluginPageViewModel? _viewModel;

    /// <summary>创建插件管理页与市场导航入口。</summary>
    public PluginPage()
    {
        InitializeComponent();
        _tabs = new Helpers.LocalTabNavigation(PluginTabs, LocalFrame);

        PluginTabs.MenuItems.Add(new ModernNavigationViewItem
        {
            Content = "Installed",
            Icon = SymbolRegular.AppsList24,
            TargetPageType = typeof(PluginInstalledView)
        });
        PluginTabs.MenuItems.Add(new ModernNavigationViewItem
        {
            Content = "PluginMarket",
            Icon = SymbolRegular.AppsAddIn24,
            TargetPageType = typeof(PluginMarketView)
        });

        Loaded += OnLoaded;
        Unloaded += (_, _) => Observe(null);
        DataContextChanged += (_, _) => { if (IsLoaded) Observe(DataContext as PluginPageViewModel); };
        Helpers.BackendPresentation.Attach(this, () => (DataContext as PluginPageViewModel)?.EnsureMarketLoaded());
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Observe(DataContext as PluginPageViewModel);
        _tabs.SelectFirstItemIfNoneSelected();
    }

    private void Observe(PluginPageViewModel? viewModel)
    {
        if (_viewModel is not null) _viewModel.PropertyChanged -= OnViewModelChanged;
        _viewModel = viewModel;
        if (_viewModel is not null) _viewModel.PropertyChanged += OnViewModelChanged;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PluginPageViewModel.SelectedMarketPlugin) && _viewModel?.SelectedMarketPlugin is not null)
            _tabs.Navigate(typeof(PluginMarketView));
    }
}
