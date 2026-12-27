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
/// DesignWorkspace.xaml 的交互逻辑
/// </summary>
[BackendNavigationInfo(
    "design",
    "DesignWorkspace",
    Icon = Wpf.Ui.Controls.SymbolRegular.EditSettings24,
    Order = 50)]
public partial class DesignWorkspace : UserControl
{
    public DesignWorkspace()
    {
        InitializeComponent();
    }
}