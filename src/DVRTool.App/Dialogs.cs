using System.Windows;
using System.Windows.Controls;

namespace DVRTool.App;

/// <summary>
/// The small questions the access pages ask — a name, a name and a fob number, "which of these
/// people" — built in code so each is one call instead of a XAML file of its own.
/// </summary>
/// <remarks>
/// Every one of them is a plain modal dialog with OK as the default button and Esc as cancel,
/// and returns null when the operator backs out. None of them touches a device or the site data:
/// the caller does that with what comes back.
/// </remarks>
internal static class Dialogs
{
    /// <summary>Asks for one line of text. Null = canceled; the result is trimmed.</summary>
    public static string? AskText(Window owner, string title, string message, string initial = "",
        string okText = "OK", bool allowBlank = false)
    {
        var box = new TextBox { Text = initial, MinWidth = 320, Margin = new Thickness(0, 8, 0, 0) };
        var window = Shell(owner, title, message, okText, out var ok, box);
        ok.IsEnabled = allowBlank || initial.Trim().Length > 0;
        box.TextChanged += (_, _) => ok.IsEnabled = allowBlank || box.Text.Trim().Length > 0;
        window.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
        return window.ShowDialog() == true ? box.Text.Trim() : null;
    }

    /// <summary>Asks for two lines (a person's name and their fob number). Null = canceled.</summary>
    public static (string First, string Second)? AskTwo(Window owner, string title, string message,
        string firstLabel, string secondLabel, string okText = "OK")
    {
        var first = new TextBox { MinWidth = 320 };
        var second = new TextBox { MinWidth = 320 };
        var grid = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        grid.Children.Add(new TextBlock { Text = firstLabel });
        grid.Children.Add(first);
        grid.Children.Add(new TextBlock { Text = secondLabel, Margin = new Thickness(0, 8, 0, 0) });
        grid.Children.Add(second);

        var window = Shell(owner, title, message, okText, out var ok, grid);
        ok.IsEnabled = false;
        void Check(object? s, TextChangedEventArgs e) =>
            ok.IsEnabled = first.Text.Trim().Length > 0 && second.Text.Trim().Length > 0;
        first.TextChanged += Check;
        second.TextChanged += Check;
        window.Loaded += (_, _) => first.Focus();
        return window.ShowDialog() == true ? (first.Text.Trim(), second.Text.Trim()) : null;
    }

    /// <summary>One row of <see cref="PickMany{T}"/>.</summary>
    public sealed record Pick<T>(string Label, T Value);

    /// <summary>
    /// Shows a list to tick several from, with a box that narrows it. Null = canceled; an empty
    /// list = OK with nothing chosen.
    /// </summary>
    public static IReadOnlyList<T>? PickMany<T>(Window owner, string title, string message,
        IReadOnlyList<Pick<T>> choices, string okText = "Add")
    {
        var filter = new TextBox { Margin = new Thickness(0, 8, 0, 4) };
        var list = new ListBox
        {
            SelectionMode = SelectionMode.Extended,
            Height = 300,
            MinWidth = 380,
            DisplayMemberPath = nameof(Pick<T>.Label),
        };
        var hint = new TextBlock
        {
            Foreground = System.Windows.Media.Brushes.Gray,
            Margin = new Thickness(0, 4, 0, 0),
            Text = "Type to narrow the list. Ctrl+click or Shift+click picks several.",
        };

        // The chosen set outlives the filter: narrowing the list must not un-pick somebody
        // who has scrolled out of it.
        var chosen = new HashSet<Pick<T>>();
        bool refilling = false;
        void Fill()
        {
            refilling = true;
            string needle = filter.Text.Trim();
            list.ItemsSource = needle.Length == 0
                ? choices
                : choices.Where(c => c.Label.Contains(needle, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var item in list.Items.OfType<Pick<T>>().Where(chosen.Contains))
                list.SelectedItems.Add(item);
            refilling = false;
        }

        var body = new StackPanel();
        body.Children.Add(filter);
        body.Children.Add(list);
        body.Children.Add(hint);
        var window = Shell(owner, title, message, okText, out var ok, body);
        ok.IsEnabled = false;
        list.SelectionChanged += (_, e) =>
        {
            if (refilling)
                return;
            foreach (var added in e.AddedItems.OfType<Pick<T>>())
                chosen.Add(added);
            foreach (var removed in e.RemovedItems.OfType<Pick<T>>())
                chosen.Remove(removed);
            ok.IsEnabled = chosen.Count > 0;
            ok.Content = chosen.Count > 1 ? $"{okText} {chosen.Count}" : okText;
        };
        filter.TextChanged += (_, _) => Fill();
        list.MouseDoubleClick += (_, _) =>
        {
            if (chosen.Count > 0)
                window.DialogResult = true;
        };
        window.Loaded += (_, _) => filter.Focus();
        Fill();
        return window.ShowDialog() == true ? chosen.Select(c => c.Value).ToList() : null;
    }

    /// <summary>The window every dialog here shares: a message, the body, OK and Cancel.</summary>
    private static Window Shell(Window owner, string title, string message, string okText,
        out Button ok, UIElement body)
    {
        var okButton = new Button
        {
            Content = okText, IsDefault = true, MinWidth = 86, Padding = new Thickness(12, 4, 12, 4),
        };
        var cancel = new Button
        {
            Content = "Cancel", IsCancel = true, MinWidth = 86, Padding = new Thickness(12, 4, 12, 4),
            Margin = new Thickness(8, 0, 0, 0),
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        buttons.Children.Add(okButton);
        buttons.Children.Add(cancel);

        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 });
        panel.Children.Add(body);
        panel.Children.Add(buttons);

        var window = new Window
        {
            Title = title,
            Owner = owner,
            Content = panel,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
        };
        // Cancel is IsCancel, which is also what Esc presses.
        okButton.Click += (_, _) => window.DialogResult = true;
        ok = okButton;
        return window;
    }
}
