using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace neo_bpsys_wpf.Helix3D.Views;

/// <summary>为单个模型选择任意多个着色器并调整混合系数。</summary>
public sealed class ModelShaderWindow : Window
{
    /// <summary>确认后的绑定。</summary>
    public List<ShaderBinding> SelectedBindings { get; } = [];

    /// <summary>显示模型着色器混合面板。</summary>
    public ModelShaderWindow(IEnumerable<ShaderConfig> shaders, IEnumerable<ShaderBinding> current)
    {
        Title = "模型着色器混合";
        Width = 430;
        Height = 460;
        Background = new SolidColorBrush(Color.FromRgb(28, 30, 35));
        Foreground = Brushes.White;
        Owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive);
        var weights = current.GroupBy(b => b.ShaderId).ToDictionary(g => g.Key, g => g.Last().Weight);
        var list = new StackPanel { Margin = new Thickness(14, 10, 14, 10) };
        var fields = new List<(ShaderConfig Shader, CheckBox Check, TextBox Weight)>();
        foreach (var shader in shaders)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 9) };
            var check = new CheckBox { Content = shader.Name, Width = 250, IsChecked = weights.ContainsKey(shader.Id), VerticalAlignment = VerticalAlignment.Center };
            var weight = new TextBox { Width = 72, Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromRgb(48, 51, 58)), Text = (weights.GetValueOrDefault(shader.Id, 1f)).ToString("0.00", CultureInfo.InvariantCulture), ToolTip = "混合系数 0–1" };
            DockPanel.SetDock(weight, Dock.Right);
            row.Children.Add(weight);
            row.Children.Add(check);
            list.Children.Add(row);
            fields.Add((shader, check, weight));
        }
        var ok = new Button { Content = "完成", Width = 76, Height = 30, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        ok.Click += (_, _) =>
        {
            SelectedBindings.Clear();
            foreach (var (shader, check, weight) in fields)
            {
                if (check.IsChecked != true) continue;
                if (!float.TryParse(weight.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) value = 1f;
                SelectedBindings.Add(new ShaderBinding { ShaderId = shader.Id, Weight = Math.Clamp(value, 0f, 1f) });
            }
            DialogResult = true;
        };
        list.Children.Add(ok);
        Content = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }
}
