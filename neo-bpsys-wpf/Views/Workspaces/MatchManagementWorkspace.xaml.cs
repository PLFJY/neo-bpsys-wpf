using neo_bpsys_wpf.Core.Attributes;
using neo_bpsys_wpf.Services;
using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;

namespace neo_bpsys_wpf.Views.Workspaces;

/// <summary>
/// MatchManagementWorkspace.xaml 的交互逻辑
/// </summary>
[BackendNavigationInfo(
    "matchManagement",
    "MatchManagementWorkspace",
    Icon = Wpf.Ui.Controls.SymbolRegular.CalendarEdit24,
    Order = 10)]
public partial class MatchManagementWorkspace : UserControl
{
    public MatchManagementWorkspace(IBackendNavigationService navigationService)
    {
        InitializeComponent();
    }
}
