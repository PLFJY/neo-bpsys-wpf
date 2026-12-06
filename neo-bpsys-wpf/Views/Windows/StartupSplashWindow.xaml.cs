using neo_bpsys_wpf.Helpers;
using System.Windows;
using System.Windows.Media.Animation;

namespace neo_bpsys_wpf.Views.Windows;

public partial class StartupSplashWindow : Window
{
    private Storyboard? _loadingStoryboard;
    private TaskCompletionSource? _closeCompletion;
    private bool _isClosed;

    public StartupSplashWindow()
    {
        InitializeComponent();
        UpdateLocalizedText();
        Loaded += OnLoaded;
    }

    public void UpdateLocalizedText()
    {
        TaglineText.Text = I18nHelper.GetLocalizedString(
            AppI18nDictionaries.Shell, "AModernIdentityVBPSoftware");
        AuthorText.Text = I18nHelper.GetLocalizedString(
            AppI18nDictionaries.Shell, "MadeByZeroPLFJY");
    }

    public void UpdateStatus(string status)
    {
        if (_isClosed) return;
        StatusText.Text = status;
    }

    public async Task CloseAsync()
    {
        if (_isClosed) return;
        if (_closeCompletion is { } closeCompletion)
        {
            await closeCompletion.Task;
            return;
        }

        _closeCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _loadingStoryboard?.Stop(this);

        if (!IsVisible)
        {
            CloseImmediately();
            return;
        }

        var fadeOut = ((Storyboard)Resources["FadeOutStoryboard"]).Clone();
        fadeOut.Completed += (_, _) => FinishClose();
        fadeOut.Begin(this, true);
        await _closeCompletion.Task;
    }

    public void CloseImmediately()
    {
        if (_isClosed) return;
        _loadingStoryboard?.Stop(this);
        FinishClose();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_isClosed) return;
        var fadeIn = ((Storyboard)Resources["FadeInStoryboard"]).Clone();
        fadeIn.Begin(this, true);
        _loadingStoryboard = (Storyboard)Resources["LoadingStoryboard"];
        _loadingStoryboard.Begin(this, true);
    }

    private void FinishClose()
    {
        if (_isClosed) return;
        _isClosed = true;
        Close();
        _closeCompletion?.TrySetResult();
    }
}
