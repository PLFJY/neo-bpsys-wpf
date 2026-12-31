using System.Windows;
using System.Windows.Controls;
using neo_bpsys_wpf.Services.Scene3D;
using Wpf.Ui.Controls;

namespace neo_bpsys_wpf.Views.Windows;

/// <summary>独立承载同一个 3D 工作台页面的可重挂载窗口。</summary>
public partial class Scene3DWorkbenchWindow : FluentWindow
{
    private readonly Scene3DWorkbenchWindowService _service;

    /// <summary>创建独立工作台窗口。</summary>
    /// <param name="service">窗口与主导航协调器。</param>
    public Scene3DWorkbenchWindow(Scene3DWorkbenchWindowService service)
    {
        _service = service;
        InitializeComponent();
        Closing += OnClosing;
    }

    internal Frame HostFrame => WorkbenchFrame;

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_service.IsDocking) return;
        e.Cancel = true;
        _service.Dock();
    }
}
