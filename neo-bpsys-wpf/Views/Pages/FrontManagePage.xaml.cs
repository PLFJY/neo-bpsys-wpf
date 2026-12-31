using CommunityToolkit.Mvvm.Messaging;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using neo_bpsys_wpf.Core.Attributes;
using neo_bpsys_wpf.Controls.Modern.Navigation;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Messages;
using neo_bpsys_wpf.ProductTour;
using neo_bpsys_wpf.Views.Pages.FrontManage;
using neo_bpsys_wpf.Tutorial;
using neo_bpsys_wpf.Core;
using Wpf.Ui.Controls;

namespace neo_bpsys_wpf.Views.Pages;

/// <summary>
/// FrontManagePage.xaml 的交互逻辑
/// </summary>
[BackendPageInfo("0532C747-A9E8-44E7-A8FB-7416DF8FC4C6",
    "FrontendManagement",
    SymbolRegular.ShareScreenStart24,
    BackendPageCategory.External)]
public partial class FrontManagePage : Page, IRecipient<FrontManageTabNavigationMessage>
{
    private readonly Helpers.LocalTabNavigation _tabs;
    private readonly ITutorialRunner? _tutorialRunner;
    private readonly global::neo_bpsys_wpf.Services.NavigationService? _navigationService;
    private CancellationTokenSource _tutorialLifetime = new();

    /// <summary>
    /// 初始化 <see cref="FrontManagePage"/> 类的新实例。
    /// </summary>
    /// <param name="tutorialRunner">教程运行器。</param>
    /// <param name="navigationService">导航服务。</param>
    public FrontManagePage(
        ITutorialRunner? tutorialRunner = null,
        global::neo_bpsys_wpf.Services.NavigationService? navigationService = null)
    {
        _tutorialRunner = tutorialRunner;
        _navigationService = navigationService;
        InitializeComponent();
        _tabs = new Helpers.LocalTabNavigation(FrontManageTabs, LocalFrame);
        Helpers.BackendPresentation.Attach(this, () =>
        {
            if (DataContext is ViewModels.Pages.FrontManagePageViewModel viewModel) viewModel.EnsurePackagesLoaded();
        });

        FrontManageTabs.MenuItems.Add(new ModernNavigationViewItem
        {
            Content = "FrontendWindows",
            Icon = SymbolRegular.ShareScreenStart24,
            TargetPageType = typeof(FrontedWindowsView),
            Name = "FrontedWindowsTab"
        });
        FrontManageTabs.MenuItems.Add(new ModernNavigationViewItem
        {
            Content = "LayoutPackages",
            Icon = SymbolRegular.AppsList24,
            TargetPageType = typeof(FrontedLayoutPackagesView),
            Name = "LayoutPackagesTab"
        });

        Loaded += async (_, _) =>
        {
            if (_tutorialLifetime.IsCancellationRequested)
            {
                _tutorialLifetime.Dispose();
                _tutorialLifetime = new CancellationTokenSource();
            }

            TutorialSignalPublisher.Publish(TutorialSignalIds.NavigationFrontManageOpened);
            if (IsCurrentFrontManagePage())
            {
                await TryRunTutorialAsync();
            }
        };
        Unloaded += (_, _) => _tutorialLifetime.Cancel();
        Loaded += OnLoaded;
        IsVisibleChanged += async (_, e) =>
        {
            if (Equals(e.NewValue, true) && IsCurrentFrontManagePage())
            {
                await TryRunTutorialAsync();
            }
        };
        WeakReferenceMessenger.Default.Register(this);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _tabs.SelectFirstItemIfNoneSelected();
    }

    /// <inheritdoc/>
    public void Receive(FrontManageTabNavigationMessage message)
    {
        if (message.TabKey == FrontManageTabNavigationMessage.LayoutPackagesTabKey)
        {
            _tabs.Navigate(typeof(FrontedLayoutPackagesView));
        }
    }

    private async Task TryRunTutorialAsync()
    {
        var runner = _tutorialRunner ?? IAppHost.Host?.Services.GetService<ITutorialRunner>();
        if (runner == null)
        {
            return;
        }

        await runner.RunSequenceAsync(this, TutorialPageKeys.FrontManage, _tutorialLifetime.Token);
    }

    private bool IsCurrentFrontManagePage()
    {
        var navigationService = _navigationService
            ?? IAppHost.Host?.Services.GetService<global::neo_bpsys_wpf.Services.NavigationService>();
        return navigationService == null
            || ReferenceEquals(navigationService.CurrentPageContent, this);
    }

}
