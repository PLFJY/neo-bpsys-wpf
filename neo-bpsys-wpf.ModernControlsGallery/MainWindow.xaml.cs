#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using neo_bpsys_wpf.Controls.Modern.Frame;
using neo_bpsys_wpf.Controls.Modern.Navigation;
using neo_bpsys_wpf.Controls.Modern.Scrolling;
using neo_bpsys_wpf.Controls.Modern.SplitView;
using neo_bpsys_wpf.Themes;
using Wpf.Ui.Appearance;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;

namespace neo_bpsys_wpf.ModernControlsGallery;

public partial class MainWindow : Window
{
    private readonly Services.IBackendNavigationService _routes;
    private int _dynamicItemNumber;
    private int _frameNavigationNumber;
    private TextBlock? _navigationPaneHeader;
    private TextBlock? _navigationPaneFooter;
    private readonly ModernNavigationViewItem _mutableItem = new() { Content = "Mutable icon and text", Icon = SymbolRegular.Home24 };
    private readonly SymbolIcon _hierarchyIcon = new() { Symbol = SymbolRegular.Folder24 };

    public MainWindow()
    {
        InitializeComponent();

        _routes = GalleryRouting.Connect(RouteNavigation, RouteFrame);
        _routes.PageChanged += (_, args) => RouteStatus.Text = args.PageType.Name;
        ThemeSelector.ItemsSource = new[] { ApplicationTheme.Light, ApplicationTheme.Dark };
        ThemeSelector.SelectedItem = ApplicationTheme.Light;
        FrameTransitionSelector.ItemsSource = new[] { "Entrance", "Fade", "Slide from left", "Slide from right", "Suppress" };
        FrameTransitionSelector.SelectedItem = "Suppress";
        NavigationModeSelector.ItemsSource = Enum.GetValues<ModernNavigationViewPaneDisplayMode>();
        NavigationModeSelector.SelectedItem = ModernNavigationViewPaneDisplayMode.Auto;
        SplitModeSelector.ItemsSource = Enum.GetValues<ModernSplitViewDisplayMode>();
        SplitModeSelector.SelectedItem = ModernSplitViewDisplayMode.CompactInline;
        SplitPlacementSelector.ItemsSource = Enum.GetValues<ModernSplitViewPanePlacement>();
        SplitPlacementSelector.SelectedItem = ModernSplitViewPanePlacement.Left;

        NavigationDemo.PaneTitle = "Navigation Gallery";
        _navigationPaneHeader = new TextBlock { Text = "Resize the window or choose a pane mode", Margin = new Thickness(12, 4, 8, 8), TextWrapping = TextWrapping.Wrap };
        _navigationPaneFooter = new TextBlock { Text = "ModernNavigationView", Margin = new Thickness(8) };
        NavigationDemo.PaneHeader = _navigationPaneHeader;
        NavigationDemo.PaneFooter = _navigationPaneFooter;
        NavigationDemo.DisplayModeChanged += (_, _) => UpdateNavigationPaneSlotVisibility();
        NavigationDemo.PaneOpened += (_, _) => UpdateNavigationPaneSlotVisibility();
        NavigationDemo.PaneClosed += (_, _) => UpdateNavigationPaneSlotVisibility();
        UpdateNavigationPaneSlotVisibility();
        NavigationDemo.MenuItems.Add(new ModernNavigationViewItem { Content = "Overview", TargetPageType = typeof(GalleryRoutePage) });
        NavigationDemo.MenuItems.Add(new ModernNavigationViewItem { Content = "Long list", Icon = SymbolRegular.Home24, TargetPageType = typeof(GalleryRoutePage) });
        NavigationDemo.NavigationItemInvoked += (_, args) =>
        {
            if (args.TargetPageType is null)
                return;

            args.Handled = true;
            args.NavigationSucceeded = NavigationDemoFrame.Navigate(
                new GalleryRoutePage(args.Entry.DisplayText),
                args.RecommendedNavigationTransitionInfo);
        };
        var hierarchy = new ModernNavigationViewItem { Content = "Hierarchy", Icon = _hierarchyIcon, InfoBadge = new TextBlock { Text = "3" } };
        hierarchy.MenuItems.Add(new ModernNavigationViewItem { Content = "Child route", Icon = SymbolRegular.Person24, TargetPageType = typeof(GalleryRoutePage) });
        hierarchy.MenuItems.Add(new ModernNavigationViewItem { Content = "Nested child" });
        NavigationDemo.MenuItems.Add(hierarchy);
        NavigationDemo.MenuItems.Add(new ModernNavigationViewItem { Icon = SymbolRegular.Home24, TargetPageType = typeof(GalleryRoutePage) });
        NavigationDemo.MenuItems.Add(new ModernNavigationViewItem { Content = "Disabled", Icon = SymbolRegular.Person24, IsEnabled = false });
        NavigationDemo.MenuItems.Add(_mutableItem);
        var textHierarchy = new ModernNavigationViewItem { Content = "Text hierarchy" };
        textHierarchy.MenuItems.Add(new ModernNavigationViewItem { Content = "Text child" });
        NavigationDemo.MenuItems.Add(textHierarchy);
        var iconHierarchy = new ModernNavigationViewItem { Content = "Icon hierarchy", Icon = SymbolRegular.Folder24 };
        iconHierarchy.MenuItems.Add(new ModernNavigationViewItem { Content = "Icon child", Icon = SymbolRegular.Person24 });
        NavigationDemo.MenuItems.Add(iconHierarchy);
        NavigationDemo.MenuItems.Add(new ModernNavigationViewItem { Content = "Icon and badge", Icon = SymbolRegular.Person24, InfoBadge = "8" });
        for (var index = 1; index <= 12; index++)
            NavigationDemo.MenuItems.Add(new ModernNavigationViewItem { Content = $"Menu {index}", Icon = SymbolRegular.Document24 });

        NavigationDemo.MenuItems.Add(new ModernNavigationViewItemHeader { Content = "Examples" });
        NavigationDemo.MenuItems.Add(new ModernNavigationViewItemSeparator());
        NavigationDemo.FooterMenuItems.Add(new ModernNavigationViewItem { Content = "Footer action", Icon = SymbolRegular.Folder24, SelectsOnInvoked = false });
        NavigationDemo.FooterMenuItems.Add(new ModernNavigationViewItem { Content = "Footer one", Icon = SymbolRegular.Home24, TargetPageType = typeof(GalleryRoutePage) });
        NavigationDemo.FooterMenuItems.Add(new ModernNavigationViewItem { Content = "Footer two", Icon = SymbolRegular.Person24, TargetPageType = typeof(GalleryRoutePage) });
        NavigationDemo.FooterMenuItems.Add(new ModernNavigationViewItem { Content = "Footer three", TargetPageType = typeof(GalleryRoutePage) });
        NavigationDemo.FooterMenuItems.Add(new ModernNavigationViewItem { Content = "Footer four", TargetPageType = typeof(GalleryRoutePage) });
        NavigationDemoFrame.Navigate(new GalleryRoutePage("NavigationView first route"), new SuppressNavigationTransitionInfo());
        FrameDemo.Navigate(new GalleryRoutePage("Frame initial route"), new SuppressNavigationTransitionInfo());
        FrameDemo.Navigating += (_, args) =>
        {
            if (CancelFrameNavigationCheckBox.IsChecked == true)
            {
                args.Cancel = true;
                FrameNavigationStatus.Text = "Navigation cancelled before commit";
            }
        };
        FrameDemo.Navigated += (_, args) =>
        {
            FrameNavigationStatus.Text = $"Parameter: {args.Parameter ?? "(none)"}; mode: {args.NavigationMode}";
        };

        SplitDemo.PaneClosing += (_, args) => args.Cancel = CancelSplitCloseCheckBox.IsChecked == true;
        SplitDemo.PaneOpened += (_, _) => SplitOpenCheckBox.IsChecked = true;
        SplitDemo.PaneClosed += (_, _) => SplitOpenCheckBox.IsChecked = false;

        LongList.ItemsSource = Enumerable.Range(1, 160).Select(index => $"Horizontal and vertical row {index:000}").ToArray();
        NestedList.ItemsSource = Enumerable.Range(1, 30).Select(index => $"Nested viewport row {index:00}").ToArray();
        VirtualizedList.ItemsSource = Enumerable.Range(1, 1000).Select(index => $"Virtualized row {index:0000}").ToArray();


    }

    private void UpdateNavigationPaneSlotVisibility()
    {
        var showPaneText = NavigationDemo.DisplayMode != ModernNavigationViewDisplayMode.Compact || NavigationDemo.IsPaneOpen;
        var visibility = showPaneText ? Visibility.Visible : Visibility.Collapsed;
        if (_navigationPaneHeader is not null)
            _navigationPaneHeader.Visibility = visibility;
        if (_navigationPaneFooter is not null)
            _navigationPaneFooter.Visibility = visibility;
    }

    private void ThemeSelector_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeSelector.SelectedItem is not ApplicationTheme theme || Application.Current is null)
            return;

        ApplicationThemeManager.Apply(theme, Wpf.Ui.Controls.WindowBackdropType.None);
        foreach (var dictionary in Application.Current.Resources.MergedDictionaries.OfType<IconThemesDictionary>())
            dictionary.Theme = theme;
    }

    private void NavigationModeSelector_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NavigationModeSelector.SelectedItem is ModernNavigationViewPaneDisplayMode mode)
            NavigationDemo.PaneDisplayMode = mode;
    }

    private void Settings_OnChanged(object sender, RoutedEventArgs e)
    {
        if (NavigationDemo is not null)
            NavigationDemo.IsSettingsVisible = SettingsCheckBox.IsChecked == true;
    }

    private void AutoSuggest_OnChanged(object sender, RoutedEventArgs e)
    {
        if (NavigationDemo is null || AutoSuggestCheckBox is null)
            return;

        NavigationDemo.AutoSuggestBox = AutoSuggestCheckBox.IsChecked == true
            ? new Wpf.Ui.Controls.AutoSuggestBox
            {
                PlaceholderText = "Search navigation",
                OriginalItemsSource = new[] { "Overview", "Long list", "Hierarchy", "Child route" }
            }
            : null;
    }

    private void PaneCustomContent_OnChanged(object sender, RoutedEventArgs e)
    {
        if (NavigationDemo is null || PaneCustomContentCheckBox is null)
            return;

        NavigationDemo.PaneCustomContent = PaneCustomContentCheckBox.IsChecked == true
            ? new Border
            {
                Margin = new Thickness(8),
                Padding = new Thickness(8),
                BorderBrush = SystemColors.ControlDarkBrush,
                BorderThickness = new Thickness(1),
                Child = new TextBlock { Text = "Custom pane content", TextWrapping = TextWrapping.Wrap }
            }
            : null;
    }

    private void AddNavigationItem_OnClick(object sender, RoutedEventArgs e)
    {
        var number = ++_dynamicItemNumber;
        NavigationDemo.MenuItems.Add(new ModernNavigationViewItem
        {
            Content = $"Dynamic {number}",
            TargetPageType = typeof(GalleryRoutePage),
            TargetPageTag = $"dynamic-{number}"
        });
    }

    private void ChangeNavigationItem_OnClick(object sender, RoutedEventArgs e)
    {
        var alternate = Equals(_mutableItem.Icon, SymbolRegular.Home24);
        _mutableItem.Icon = alternate ? SymbolRegular.Person24 : SymbolRegular.Home24;
        _mutableItem.Content = alternate ? "Changed icon and text" : "Mutable icon and text";
    }

    private void ToggleFilledIcon_OnClick(object sender, RoutedEventArgs e) => _hierarchyIcon.Filled = !_hierarchyIcon.Filled;

    private void RemoveNavigationItem_OnClick(object sender, RoutedEventArgs e)
    {
        var item = NavigationDemo.MenuItems.OfType<ModernNavigationViewItem>()
            .LastOrDefault(candidate => candidate.TargetPageTag?.StartsWith("dynamic-", StringComparison.Ordinal) == true);
        if (item is not null) NavigationDemo.MenuItems.Remove(item);
    }

    private void SplitModeSelector_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SplitModeSelector.SelectedItem is ModernSplitViewDisplayMode mode)
            SplitDemo.DisplayMode = mode;
    }

    private void SplitPlacementSelector_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SplitPlacementSelector.SelectedItem is ModernSplitViewPanePlacement placement)
            SplitDemo.PanePlacement = placement;
    }

    private void SplitOpen_OnChanged(object sender, RoutedEventArgs e)
    {
        if (SplitDemo is not null)
            SplitDemo.IsPaneOpen = SplitOpenCheckBox.IsChecked == true;
    }

    private void SplitLightDismiss_OnChanged(object sender, RoutedEventArgs e)
    {
        if (SplitDemo is not null)
            SplitDemo.IsLightDismissEnabled = SplitLightDismissCheckBox.IsChecked == true;
    }

    private void SplitCancelClose_OnChanged(object sender, RoutedEventArgs e) { }

    private void SplitOpen_OnClick(object sender, RoutedEventArgs e) => SplitDemo.IsPaneOpen = false;

    private void FrameBack_OnClick(object sender, RoutedEventArgs e) => FrameDemo.GoBack();

    private void FrameForward_OnClick(object sender, RoutedEventArgs e) => FrameDemo.GoForward();

    private void FrameNavigate_OnClick(object sender, RoutedEventArgs e)
    {
        var parameter = $"sample-{++_frameNavigationNumber}";
        var pageType = CacheFramePageCheckBox.IsChecked == true
            ? typeof(GalleryCachedRoutePage)
            : typeof(GalleryRoutePage);
        FrameDemo.Navigate(pageType, parameter, CreateSelectedTransitionInfo());
    }

    private void FrameNested_OnClick(object sender, RoutedEventArgs e)
    {
        var parameter = $"nested-{++_frameNavigationNumber}";
        FrameDemo.Navigate(typeof(GalleryNestedFramePage), parameter, CreateSelectedTransitionInfo());
    }

    private void FrameRapidNavigation_OnClick(object sender, RoutedEventArgs e)
    {
        for (var index = 0; index < 5; index++)
            FrameDemo.Navigate(typeof(GalleryRoutePage), $"rapid-{++_frameNavigationNumber}", CreateSelectedTransitionInfo());
    }

    private ModernNavigationTransitionInfo CreateSelectedTransitionInfo() => (FrameTransitionSelector.SelectedItem as string) switch
    {
        "Entrance" => new EntranceNavigationTransitionInfo(),
        "Fade" => new FadeNavigationTransitionInfo(),
        "Slide from left" => new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromLeft },
        "Slide from right" => new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromRight },
        _ => new SuppressNavigationTransitionInfo()
    };

    private void HorizontalScroll_OnClick(object sender, RoutedEventArgs e) =>
        ScrollAnimationHelper.SmoothScrollToHorizontalOffset(ScrollDemo, ScrollDemo.HorizontalOffset + 700);

    private void ScrollToStart_OnClick(object sender, RoutedEventArgs e)
    {
        ScrollDemo.ScrollToHorizontalOffset(0);
        ScrollDemo.ScrollToVerticalOffset(0);
    }

    private async void RouteDeep_OnClick(object sender, RoutedEventArgs e) => await _routes.NavigateAsync(typeof(GalleryDeepPage));
    private async void RouteOther_OnClick(object sender, RoutedEventArgs e) => await _routes.NavigateAsync(typeof(GalleryOtherPage));
    private void RouteBack_OnClick(object sender, RoutedEventArgs e) => _routes.GoBack();
    private void RouteForward_OnClick(object sender, RoutedEventArgs e) => _routes.GoForward();

}

/// <summary>Provides a small route page for exercising the gallery frame.</summary>
public class GalleryRoutePage : Page, IModernFrameNavigationAware
{
    private readonly TextBlock _parameterText;

    /// <summary>Creates the default gallery route page.</summary>
    public GalleryRoutePage() : this("Navigation route") { }

    /// <summary>Creates a gallery route page with the specified title.</summary>
    /// <param name="title">The page title shown by the sample.</param>
    public GalleryRoutePage(string title) : this(title, null) { }

    /// <summary>Creates a gallery route page with the specified title and navigation parameter.</summary>
    /// <param name="title">The page title shown by the sample.</param>
    /// <param name="parameter">The navigation parameter displayed by the sample.</param>
    public GalleryRoutePage(string title, object? parameter)
    {
        SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        var titleText = new TextBlock { Text = title, FontSize = 28, FontWeight = FontWeights.SemiBold };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        _parameterText = new TextBlock
        {
            Text = $"Navigation parameter: {parameter ?? "(none)"}",
            Margin = new Thickness(0, 12, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        _parameterText.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        var content = new StackPanel
        {
            Children =
            {
                titleText,
                _parameterText,
                new TextBlock
                {
                    Margin = new Thickness(0, 16, 0, 8),
                    FontWeight = FontWeights.SemiBold,
                    Text = "Scroll this route, navigate away, then return with Back to inspect scroll restoration."
                }
            }
        };
        for (var index = 1; index <= 48; index++)
        {
            content.Children.Add(new Border
            {
                Margin = new Thickness(0, 2, 0, 2),
                Padding = new Thickness(8),
                BorderBrush = SystemColors.ControlDarkBrush,
                BorderThickness = new Thickness(1),
                Child = new TextBlock { Text = $"Scrollable route row {index:00}" }
            });
        }

        Content = new Border
        {
            Padding = new Thickness(28),
            Child = content
        };
    }

    /// <inheritdoc />
    public virtual void OnNavigatingFrom(ModernFrameNavigatingEventArgs args) { }

    /// <inheritdoc />
    public virtual void OnNavigatedFrom(ModernFrameNavigationEventArgs args) { }

    /// <inheritdoc />
    public virtual void OnNavigatedTo(ModernFrameNavigationEventArgs args) =>
        _parameterText.Text = $"Navigation parameter: {args.Parameter ?? "(none)"}; mode: {args.NavigationMode}";
}

/// <summary>A gallery route that opts into the Frame's bounded Enabled page cache.</summary>
public sealed class GalleryCachedRoutePage : GalleryRoutePage
{
    /// <summary>Creates a route page that is eligible for Frame caching.</summary>
    public GalleryCachedRoutePage() : base("Cached route") =>
        ModernFrame.SetNavigationCacheMode(this, ModernNavigationCacheMode.Enabled);
}

/// <summary>A gallery route containing a nested Frame to exercise coordinated host lifecycles.</summary>
public sealed class GalleryNestedFramePage : GalleryRoutePage
{
    /// <summary>Creates a route page with an independent nested Frame.</summary>
    public GalleryNestedFramePage() : base("Nested Frame host")
    {
        var nestedFrame = new ModernFrame
        {
            Height = 220,
            Margin = new Thickness(0, 16, 0, 0),
            DefaultTransitionInfo = new SuppressNavigationTransitionInfo()
        };
        nestedFrame.Navigate(new GalleryRoutePage("Nested Frame route"), new SuppressNavigationTransitionInfo());
        if (Content is Border { Child: StackPanel content })
            content.Children.Insert(2, nestedFrame);
    }
}
