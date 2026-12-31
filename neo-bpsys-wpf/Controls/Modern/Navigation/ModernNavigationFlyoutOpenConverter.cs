#nullable enable
using System.Globalization;
using System.Windows.Data;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>仅在当前 Pane 呈现方式使用 Flyout 时打开子菜单；关闭写回展开状态。</summary>
public sealed class ModernNavigationFlyoutOpenConverter : IMultiValueConverter
{
    /// <inheritdoc />
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.Length >= 2 && values.All(value => value is true);

    /// <inheritdoc />
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        targetTypes.Select((_, index) => index == 0 ? value : Binding.DoNothing).ToArray();
}
