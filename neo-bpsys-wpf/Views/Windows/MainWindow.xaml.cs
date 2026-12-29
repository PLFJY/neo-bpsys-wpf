using Microsoft.Extensions.DependencyInjection;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Helpers;
using neo_bpsys_wpf.Helpers;
using neo_bpsys_wpf.Services;
using neo_bpsys_wpf.ViewModels.Windows;
using System.Windows;
using System.Windows.Media.Animation;
using Wpf.Ui.Controls;

namespace neo_bpsys_wpf.Views.Windows;

public partial class MainWindow : FluentWindow
{
    private readonly IBackendNavigationService _navigationService;

    public MainWindow(IBackendNavigationService navigationService, MainWindowViewModel viewModel,
        IInfoBarService infoBarService, ISnackbarService snackbarService, IContentDialogService contentDialogService)
    {
        _navigationService = navigationService;
        InitializeComponent();
        infoBarService.SetInfoBarControl(InfoBar);
        snackbarService.SetSnackbarPresenter(SnbPre);
        contentDialogService.SetContentDialogHost(ContentDialogHost);
        DataContext = viewModel;
        navigationService.AttachNavigationHost(RootNavigation, RootFrame);
        Loaded += (_, _) =>
        {
            SetThemeMask();
            if (Resources["StartupLoading"] is Storyboard storyboard)
            {
                if (Controls.Modern.Motion.ApplicationMotion.IsEnabled) storyboard.Begin(this);
                else
                {
                    loading.Visibility = Visibility.Collapsed;
                    loadingProgress.Value = 100;
                }
            }
        };
        ThemeTransitionBus.Started += OnThemeTransition;
        Closed += (_, _) =>
        {
            ThemeTransitionBus.Started -= OnThemeTransition;
            _navigationService.Dispose();
        };

        Closing += async (_, e) =>
        {
            e.Cancel = true;
            var messageBox = new Wpf.Ui.Controls.MessageBox()
            {
                PrimaryButtonText = I18nHelper.GetLocalizedString("Shell", "Exit"),
                PrimaryButtonIcon = new SymbolIcon() { Symbol = SymbolRegular.ArrowExit20 },
                Title = I18nHelper.GetLocalizedString("Common", "Warning"),
                Content = I18nHelper.GetLocalizedString("Shell", "AreYouSureYouWantToExit"),
                CloseButtonText = I18nHelper.GetLocalizedString("Common", "Close"),
                CloseButtonIcon = new SymbolIcon() { Symbol = SymbolRegular.Dismiss20 },
            };

            var result = await messageBox.ShowDialogAsync();
            if(result == Wpf.Ui.Controls.MessageBoxResult.Primary)
            {
                AppBase.Current.Shutdown();
            }
        };
    }

    private void OnThemeTransition(object? sender, EventArgs e) => SetThemeMask();

    private void SetThemeMask()
    {
        themeMask.Background = new System.Windows.Media.SolidColorBrush(
            DataContext is MainWindowViewModel { ApplicationTheme: Wpf.Ui.Appearance.ApplicationTheme.Dark }
                ? System.Windows.Media.Color.FromRgb(32, 32, 32)
                : System.Windows.Media.Colors.White);
    }

    /// <summary>导航到已注册的后台页面。</summary>
    /// <param name="pageType">目标页面。</param>
    /// <returns>导航请求是否被接受。</returns>
    public bool Navigate(Type pageType) => _navigationService.Navigate(pageType);
}
