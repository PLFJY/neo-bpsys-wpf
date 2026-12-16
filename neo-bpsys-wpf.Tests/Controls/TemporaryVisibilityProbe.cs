using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using neo_bpsys_wpf.Controls.Modern.Navigation;
using neo_bpsys_wpf.Tests.Infrastructure;
using Wpf.Ui.Markup;
using Wpf.Ui.Appearance;
using Xunit;
namespace neo_bpsys_wpf.Tests.Controls;
[Collection(WpfUiCollectionDefinition.Name)]
public class TemporaryVisibilityProbe {
 [Theory][InlineData(ModernNavigationViewPaneDisplayMode.Top)][InlineData(ModernNavigationViewPaneDisplayMode.Left)][InlineData(ModernNavigationViewPaneDisplayMode.LeftCompact)][InlineData(ModernNavigationViewPaneDisplayMode.LeftMinimal)][InlineData(ModernNavigationViewPaneDisplayMode.Auto)]
 public async Task HideAndRestore(ModernNavigationViewPaneDisplayMode mode) => await WpfTestThread.RunAsync(async () => {
 var view=new ModernNavigationView {PaneDisplayMode=mode,IsSettingsVisible=false,IsPaneToggleVisible=false,IsBackButtonVisible=Wpf.Ui.Controls.NavigationViewBackButtonVisible.Collapsed,PaneTitle=null, Content=new TextBlock {Text="Content"}};
 view.MenuItems.Add(new ModernNavigationViewItem {Content="One"});
 var w=new Window {Content=view,Width=800,Height=500,ShowInTaskbar=false,Left=-10000,Top=-10000};
 w.Resources.MergedDictionaries.Add(new ThemesDictionary {Theme=ApplicationTheme.Light});
 w.Resources.MergedDictionaries.Add(new ControlsDictionary());
 w.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/neo-bpsys-wpf;component/Controls/Modern/SplitView/ModernSplitView.xaml",UriKind.Relative)});
 w.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/neo-bpsys-wpf;component/Controls/Modern/Navigation/ModernNavigationView.xaml",UriKind.Relative)});
 try {
 w.Show();await Task.Delay(200);
 view.IsPaneVisible=false;await Task.Delay(120);
 Assert.Equal(Visibility.Collapsed,view.TemplateSettings.TopPaneVisibility);
 Assert.Equal(Visibility.Collapsed,view.TemplateSettings.LeftPaneVisibility);
 view.IsPaneVisible=true;await Task.Delay(120);
 Assert.Equal(mode==ModernNavigationViewPaneDisplayMode.Top ? Visibility.Visible : Visibility.Collapsed,view.TemplateSettings.TopPaneVisibility);
 Assert.Equal(mode==ModernNavigationViewPaneDisplayMode.Top ? Visibility.Collapsed : Visibility.Visible,view.TemplateSettings.LeftPaneVisibility);
 } finally {w.Close();}
 });
}
