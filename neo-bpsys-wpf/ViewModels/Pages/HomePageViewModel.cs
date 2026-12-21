namespace neo_bpsys_wpf.ViewModels.Pages;

/// <summary>首页的开发基线视图模型。</summary>
public sealed class HomePageViewModel
{
    /// <summary>更新日志区域是否展开。</summary>
    public bool IsExpanded => false;
    /// <summary>更新日志文本。</summary>
    public string ReleaseNotes => string.Empty;
}
