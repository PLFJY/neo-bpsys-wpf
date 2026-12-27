using neo_bpsys_wpf.Core.Attributes;
using neo_bpsys_wpf.Core.Enums;
using System.Windows.Controls;
using Wpf.Ui.Controls;

namespace neo_bpsys_wpf.Views.Pages;

/// <summary>
/// SettingsPage.xaml 的交互逻辑
/// </summary>
[BackendPageInfo(
    "settings",
    "SettingsPage",
    SymbolRegular.Settings24,
    BackendPageCategory.External)]
public partial class SettingsPage : Page
{
    public SettingsPage()
    {
        InitializeComponent();
    }
}
