using System.Windows.Controls;
using neo_bpsys_wpf.Core.Attributes;
using neo_bpsys_wpf.Core.Enums;
using Wpf.Ui.Controls;
using System.Windows.Data;

namespace neo_bpsys_wpf.Views.Pages;

[BackendPageInfo("DC11039A-F03C-4A26-AD70-BAB9918B7D7D",
    "ScoreControl",
    SymbolRegular.NumberRow24,
    BackendPageCategory.Internal)]
public partial class ScorePage : Page
{
    /// <summary>初始化页面。</summary>
    public ScorePage() => InitializeComponent();

    private void RestoreScorePreviewDefaultSort_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        var view = CollectionViewSource.GetDefaultView(ScorePreviewDataGrid.ItemsSource);
        view?.SortDescriptions.Clear();

        foreach (var column in ScorePreviewDataGrid.Columns)
        {
            column.SortDirection = null;
        }

        view?.Refresh();
    }
}
