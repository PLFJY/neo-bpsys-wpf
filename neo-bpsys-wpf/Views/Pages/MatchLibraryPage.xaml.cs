using neo_bpsys_wpf.Core.Attributes;
using neo_bpsys_wpf.Core.Enums;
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
using Wpf.Ui.Controls;

namespace neo_bpsys_wpf.Views.Pages;

/// <summary>
/// MatchLibraryPage.xaml 的交互逻辑
/// </summary>
[BackendPageInfo(
    "matchLibrary",
    "MatchLibraryPage",
    SymbolRegular.Library24,
    BackendPageCategory.Internal,
    NavigationId = "matchManagement",
    Order = 20)]
public partial class MatchLibraryPage : Page
{
    public MatchLibraryPage()
    {
        InitializeComponent();
    }

    private void MatchActions_OnMouseLeftButtonDown(
    object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
            e.Handled = true;
    }
}
