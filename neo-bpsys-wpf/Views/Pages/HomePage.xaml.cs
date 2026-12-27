using neo_bpsys_wpf.Core.Attributes;
using neo_bpsys_wpf.Core.Enums;
using Wpf.Ui.Controls;

namespace neo_bpsys_wpf.Views.Pages;

[BackendPageInfo(
    "homePage",
    "HomePage",
    SymbolRegular.Home24,
    BackendPageCategory.Internal,
    NavigationId = "matchManagement",
    Order = 10)]
public partial class HomePage : System.Windows.Controls.Page
{
    public HomePage() => InitializeComponent();

    private void ReleaseNotesMarkdownViewer_OnPreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e) { }
}
