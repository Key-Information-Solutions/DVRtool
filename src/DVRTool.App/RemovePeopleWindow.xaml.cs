using System.Windows;
using DVRTool.Core.Site;

namespace DVRTool.App;

/// <summary>
/// The question before people are removed from every door and panel: who goes and which fobs
/// and codes stop working (<see cref="PersonRemoval.Heading"/> / <see cref="PersonRemoval.Lines"/>).
/// Only Confirm says yes; Cancel, Enter, Esc and the window's X all say no.
/// </summary>
public partial class RemovePeopleWindow : Window
{
    /// <param name="warning">What could not be checked (a panel that did not answer), or null.</param>
    /// <param name="footer">What will be written, in words.</param>
    public RemovePeopleWindow(IReadOnlyList<RemovalTarget> targets, string? warning, string footer)
    {
        InitializeComponent();
        HeadingText.Text = PersonRemoval.Heading(targets);
        if (targets.Count > 1)
        {
            LinesList.ItemsSource = PersonRemoval.Lines(targets);
            ListBorder.Visibility = Visibility.Visible;
        }
        if (warning is { Length: > 0 })
        {
            WarningText.Text = warning;
            WarningText.Visibility = Visibility.Visible;
        }
        FooterText.Text = footer;
        Title = targets.Count == 1 ? $"DVRTool — remove {targets[0].Label}" : $"DVRTool — remove {targets.Count}";
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    /// <summary>True only for Confirm.</summary>
    public static bool Ask(Window owner, IReadOnlyList<RemovalTarget> targets, string? warning, string footer) =>
        new RemovePeopleWindow(targets, warning, footer) { Owner = owner }.ShowDialog() == true;
}
