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
    /// <param name="lead">Set when the question comes from somewhere other than a Delete command
    /// (a Save with every group unticked): it opens the text, and the buttons become Yes / No.</param>
    public RemovePeopleWindow(IReadOnlyList<RemovalTarget> targets, string? warning, string footer, string? lead = null)
    {
        InitializeComponent();
        HeadingText.Text = PersonRemoval.Heading(targets);
        if (lead is { Length: > 0 })
        {
            HeadingText.Text = $"{lead}\n\n{HeadingText.Text}\n\nDelete this person?";
            ConfirmButton.Content = "Yes";
            CancelButton.Content = "No";
        }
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
    public static bool Ask(Window owner, IReadOnlyList<RemovalTarget> targets, string? warning, string footer,
        string? lead = null) =>
        new RemovePeopleWindow(targets, warning, footer, lead) { Owner = owner }.ShowDialog() == true;
}
