using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using neo_bpsys_wpf.ViewModels.Pages;
namespace neo_bpsys_wpf.Views.Pages.FrontManage;
public partial class FrontedLayoutPackagesView : UserControl
{
    /// <summary>初始化视图。</summary>
    public FrontedLayoutPackagesView() => InitializeComponent();
    private void PackageListBox_OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is FrontManagePageViewModel viewModel
            && viewModel.ActivateSelectedPackageByDoubleClickCommand.CanExecute(null))
        {
            viewModel.ActivateSelectedPackageByDoubleClickCommand.Execute(null);
        }
    }

    private void PackageListBox_OnRequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        if (sender == LayoutPackageList)
        {
            e.Handled = true;
        }
    }

    private void PackageListBox_OnPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox listBox
            || e.OriginalSource is not DependencyObject source
            || ItemsControl.ContainerFromElement(listBox, source) is not ListBoxItem item)
        {
            return;
        }

        listBox.SelectedItem = item.DataContext;
    }
}
