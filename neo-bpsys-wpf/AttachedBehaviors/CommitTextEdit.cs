using System.ComponentModel;
using System.Globalization;
using neo_bpsys_wpf.Helpers;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace neo_bpsys_wpf.AttachedBehaviors;

/// <summary>编辑期间隔离源值刷新，失焦时提交文本；编辑对象或会话改变后丢弃过时输入。</summary>
public static class CommitTextEdit
{
    /// <summary>是否启用失焦提交行为。</summary>
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(CommitTextEdit), new PropertyMetadata(false, OnEnabledChanged));
    /// <summary>源值所属的编辑对象或会话；改变后禁止提交旧输入。</summary>
    public static readonly DependencyProperty ScopeProperty = DependencyProperty.RegisterAttached(
        "Scope", typeof(object), typeof(CommitTextEdit), new PropertyMetadata(null));
    private static readonly DependencyProperty SessionProperty = DependencyProperty.RegisterAttached(
        "Session", typeof(Session), typeof(CommitTextEdit), new PropertyMetadata(null));
    private sealed record Session(Binding Binding, object? Scope, object? DataContext, Type? ValueType);

    /// <summary>获取是否启用文本编辑隔离。</summary>
    /// <param name="target">文本框。</param>
    /// <returns>是否启用。</returns>
    public static bool GetIsEnabled(DependencyObject target) => (bool)target.GetValue(IsEnabledProperty);
    /// <summary>设置是否启用文本编辑隔离。</summary>
    /// <param name="target">文本框。</param>
    /// <param name="value">是否启用。</param>
    public static void SetIsEnabled(DependencyObject target, bool value) => target.SetValue(IsEnabledProperty, value);
    /// <summary>获取当前编辑范围。</summary>
    /// <param name="target">文本框。</param>
    /// <returns>编辑对象或会话标识。</returns>
    public static object? GetScope(DependencyObject target) => target.GetValue(ScopeProperty);
    /// <summary>设置当前编辑范围。</summary>
    /// <param name="target">文本框。</param>
    /// <param name="value">编辑对象或会话标识。</param>
    public static void SetScope(DependencyObject target, object? value) => target.SetValue(ScopeProperty, value);

    private static void OnEnabledChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not TextBox box) return;
        box.RemoveHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnGotFocus));
        box.RemoveHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnLostFocus));
        box.PreviewKeyDown -= OnKeyDown; box.Unloaded -= OnUnloaded;
        if ((bool)e.NewValue)
        {
            box.AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnGotFocus), true);
            box.AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnLostFocus), true);
            box.PreviewKeyDown += OnKeyDown; box.Unloaded += OnUnloaded;
        }
        else Restore(box, false);
    }
    private static void Begin(TextBox box)
    {
        if (box.IsReadOnly || box.GetValue(SessionProperty) != null || BindingOperations.GetBinding(box, TextBox.TextProperty) is not { } binding || binding.Mode is BindingMode.OneWay or BindingMode.OneTime) return;
        if (!TryCurrentScope(box, out var scope)) return;
        var text = box.Text;
        var expression = BindingOperations.GetBindingExpression(box, TextBox.TextProperty);
        var source = expression?.ResolvedSource;
        var property = source == null || expression == null || string.IsNullOrEmpty(expression.ResolvedSourcePropertyName) ? null : TypeDescriptor.GetProperties(source)[expression.ResolvedSourcePropertyName];
        box.SetValue(SessionProperty, new Session(binding, scope, box.DataContext, property?.PropertyType));
        BindingOperations.ClearBinding(box, TextBox.TextProperty);
        box.Text = text;
    }
    private static void Restore(TextBox box, bool commit)
    {
        if (box.GetValue(SessionProperty) is not Session session) return;
        box.ClearValue(SessionProperty);
        var text = box.Text;
        var sameTarget = ReferenceEquals(session.DataContext, box.DataContext) && TryCurrentScope(box, out var scope) && Equals(session.Scope, scope);
        BindingOperations.SetBinding(box, TextBox.TextProperty, session.Binding);
        if (!commit || !sameTarget || !box.IsLoaded) return;
        var expression = BindingOperations.GetBindingExpression(box, TextBox.TextProperty);
        var nullableType = Nullable.GetUnderlyingType(session.ValueType ?? typeof(object));
        var valueType = nullableType ?? session.ValueType;
        var culture = session.Binding.ConverterCulture ?? CultureInfo.CurrentCulture;
        var finite = nullableType != null && string.IsNullOrWhiteSpace(text) || (valueType == typeof(double)
            ? double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, culture, out var number) && double.IsFinite(number)
            : valueType != typeof(float) || float.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, culture, out var single) && float.IsFinite(single));
        if (!finite)
        {
            if (expression != null) Validation.MarkInvalid(expression, new ValidationError(new ExceptionValidationRule(), expression,
                I18nHelper.GetLocalizedString(AppI18nDictionaries.Scene3D, "Scene3DFiniteNumberRequired"), null));
            return;
        }
        box.SetCurrentValue(TextBox.TextProperty, text);
        expression?.UpdateSource();
        if (expression?.HasValidationError == false) expression.UpdateTarget();
    }
    // 直接读取 Scope 绑定的公开源属性，避免失焦时 DataBind 队列尚未投递新会话值。
    private static bool TryCurrentScope(TextBox box, out object? value)
    {
        if (BindingOperations.GetBindingExpression(box, ScopeProperty) is { } expression)
        {
            var source = expression.ResolvedSource;
            var propertyName = expression.ResolvedSourcePropertyName;
            var property = source == null || string.IsNullOrEmpty(propertyName) ? null : TypeDescriptor.GetProperties(source)[propertyName];
            value = property?.GetValue(source);
            return property != null;
        }
        value = GetScope(box);
        return true;
    }
    private static void OnGotFocus(object sender, KeyboardFocusChangedEventArgs e) => Begin((TextBox)sender);
    private static void OnLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        var box = (TextBox)sender;
        if (!box.IsKeyboardFocusWithin) Restore(box, true);
    }
    private static void OnUnloaded(object sender, RoutedEventArgs e) => Restore((TextBox)sender, false);
    private static void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        var box = (TextBox)sender;
        Restore(box, false); Begin(box); e.Handled = true;
    }
}
