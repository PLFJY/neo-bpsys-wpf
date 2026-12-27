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
/// PluginsWorkspace.xaml 的交互逻辑
/// </summary>
[BackendNavigationInfo(
    "plugins",
    "PluginsWorkspace",
    Icon = Wpf.Ui.Controls.SymbolRegular.AppsAddIn24,
    Order = 70)]
public partial class PluginsWorkspace : UserControl
{
    public PluginsWorkspace()
    {
        InitializeComponent();
    }
}