using CommunityToolkit.Mvvm.Messaging;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using neo_bpsys_wpf.Core.Attributes;
using neo_bpsys_wpf.Controls.Modern.Navigation;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Messages;
using neo_bpsys_wpf.Views.Pages.FrontManage;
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

    /// <summary>
    /// 初始化 <see cref="FrontManagePage"/> 类的新实例。
    /// </summary>
    public FrontManagePage()
    {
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
        Loaded += OnLoaded;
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





}
