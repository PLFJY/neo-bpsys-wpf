using neo_bpsys_wpf.Core.Attributes;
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
/// LiveWorkspace.xaml 的交互逻辑
/// </summary>
[BackendNavigationInfo(
    "matchControl",
    "MatchControlWorkspace",
    Icon = Wpf.Ui.Controls.SymbolRegular.Games24,
    Order = 10)]
public partial class MatchControlWorkspace : UserControl
{
    public MatchControlWorkspace()
    {
        InitializeComponent();
    }
}
