using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace neo_bpsys_wpf.Helix3D.Controls;

/// <summary>Standalone window for editing the four shared shader color curves.</summary>
internal sealed class ColorCurveWindow : Window
{
    /// <summary>Creates the editor window bound to a curve configuration.</summary>
    public ColorCurveWindow(ColorCurveConfig curve, Window owner)
    {
        Owner = owner;
        Title = "颜色曲线编辑器";
        Width = 340;
        SizeToContent = SizeToContent.Height;
        MinHeight = 340;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShaderUiTheme.UseTheme(this, BackgroundProperty, "ApplicationBackgroundBrush", Color.FromRgb(32, 33, 36));
        ShaderUiTheme.UseTheme(this, ForegroundProperty, "TextFillColorPrimaryBrush", Color.FromRgb(238, 243, 250));

        var root = new StackPanel { Margin = new Thickness(18) };
        var title = new TextBlock { Text = "颜色曲线", FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
        ShaderUiTheme.ThemeText(title);
        var note = new TextBlock
        {
            Text = "亮度、红、绿、蓝四条曲线由节点图中共用的颜色曲线节点使用。点击曲线添加控制点，拖动可调整形状；吸管工具可从软件内置颜色选择器中取色，并在对应颜色通道上添加控制点。",
            FontSize = 12, TextWrapping = TextWrapping.Wrap, LineHeight = 18, Margin = new Thickness(0, 0, 0, 12)
        };
        ShaderUiTheme.ThemeText(note, secondary: true);
        var editor = new ColorCurveEditor(curve) { HorizontalAlignment = HorizontalAlignment.Left };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var done = new Button { Content = "完成", MinWidth = 76, Padding = new Thickness(14, 6, 14, 6), IsDefault = true, IsCancel = true };
        done.Click += (_, _) => Close();
        footer.Children.Add(done);

        root.Children.Add(title);
        root.Children.Add(note);
        root.Children.Add(editor);
        root.Children.Add(footer);
        Content = root;
    }
}
