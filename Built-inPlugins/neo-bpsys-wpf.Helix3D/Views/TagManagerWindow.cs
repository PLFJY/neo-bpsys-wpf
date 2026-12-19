using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace neo_bpsys_wpf.Helix3D.Views;

/// <summary>Small tag catalog and checkbox editor shared by model tags and shader node scopes.</summary>
public sealed class TagManagerWindow : Window
{
    private readonly SceneConfig _scene;
    private readonly HashSet<string> _selected;
    private readonly StackPanel _rows = new();
    private readonly TextBox _name = new() { Margin = new Thickness(0, 0, 6, 0), MinWidth = 150 };
    private string? _current;

    /// <summary>Tags checked when the dialog is accepted.</summary>
    public IReadOnlyList<string> SelectedTags => _selected.ToList();

    /// <summary>Adds the default built-in role tags to the catalog when missing.</summary>
    public static void EnsureCatalog(SceneConfig scene)
    {
        foreach (var tag in new[] { "人物", "求生者", "监管者" })
            if (!scene.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) scene.Tags.Add(tag);
        foreach (var tag in scene.Models.SelectMany(m => m.Tags).Concat(scene.Shaders.SelectMany(s => s.Nodes).SelectMany(n => n.TargetTags)))
            if (!string.IsNullOrWhiteSpace(tag) && !scene.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) scene.Tags.Add(tag.Trim());
    }

    /// <summary>Create a modal tag manager for the given current checks.</summary>
    public TagManagerWindow(SceneConfig scene, IEnumerable<string> selected, string? title = null)
    {
        _scene = scene;
        EnsureCatalog(scene);
        _selected = new HashSet<string>(selected.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()), StringComparer.OrdinalIgnoreCase);
        Title = title ?? "标签管理";
        Width = 420;
        Height = 520;
        MinWidth = 360;
        MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        SetResourceReference(BackgroundProperty, "ApplicationBackgroundBrush");
        SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var toolbar = new Grid();
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.Children.Add(_name);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(MakeButton("添加", OnAdd));
        buttons.Children.Add(MakeButton("重命名", OnRename));
        buttons.Children.Add(MakeButton("删除", OnDelete));
        Grid.SetColumn(buttons, 1);
        toolbar.Children.Add(buttons);
        root.Children.Add(toolbar);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 12, 0, 12) };
        scroll.Content = _rows;
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        var done = new Button { Content = "完成", HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(22, 5, 22, 5), IsDefault = true };
        done.Click += (_, _) => DialogResult = true;
        Grid.SetRow(done, 2);
        root.Children.Add(done);
        Content = root;
        RebuildRows();
    }

    private static Button MakeButton(string text, RoutedEventHandler click)
    {
        var button = new Button { Content = text, Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 4, 0) };
        button.Click += click;
        return button;
    }

    private void RebuildRows()
    {
        _rows.Children.Clear();
        foreach (var tag in _scene.Tags.Distinct(StringComparer.OrdinalIgnoreCase).ToList())
        {
            var check = new CheckBox { Content = tag, IsChecked = _selected.Contains(tag), Margin = new Thickness(2, 6, 2, 6), Tag = tag };
            check.Checked += (_, _) => { _selected.Add(tag); _current = tag; _name.Text = tag; };
            check.Unchecked += (_, _) => { _selected.Remove(tag); _current = tag; _name.Text = tag; };
            _rows.Children.Add(check);
        }
    }

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        var tag = _name.Text.Trim();
        if (tag.Length == 0) return;
        if (!_scene.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) _scene.Tags.Add(tag);
        _current = tag;
        _selected.Add(tag);
        RebuildRows();
    }

    private void OnRename(object sender, RoutedEventArgs e)
    {
        var next = _name.Text.Trim();
        if (string.IsNullOrWhiteSpace(_current) || next.Length == 0 || next.Equals(_current, StringComparison.OrdinalIgnoreCase)) return;
        var old = _current;
        if (_scene.Tags.Contains(next, StringComparer.OrdinalIgnoreCase)) return;
        var i = _scene.Tags.FindIndex(t => t.Equals(old, StringComparison.OrdinalIgnoreCase));
        if (i >= 0) _scene.Tags[i] = next;
        foreach (var list in AllTagLists())
        {
            for (var j = 0; j < list.Count; j++) if (list[j].Equals(old, StringComparison.OrdinalIgnoreCase)) list[j] = next;
        }
        if (_selected.Remove(old)) _selected.Add(next);
        _current = next;
        RebuildRows();
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        var tag = _current;
        if (string.IsNullOrWhiteSpace(tag)) return;
        _scene.Tags.RemoveAll(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase));
        foreach (var list in AllTagLists())
            list.RemoveAll(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase));
        _selected.Remove(tag);
        _current = null;
        _name.Text = "";
        RebuildRows();
    }

    private IEnumerable<List<string>> AllTagLists()
    {
        foreach (var model in _scene.Models) yield return model.Tags;
        foreach (var shader in _scene.Shaders)
            foreach (var node in shader.Nodes)
                yield return node.TargetTags;
    }
}
