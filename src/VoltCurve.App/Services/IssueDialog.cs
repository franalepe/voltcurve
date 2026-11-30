using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace VoltCurve.App.Services;

/// <summary>Checklist of the problems a user can see during a test; the code cannot detect artifacts reliably.</summary>
public sealed class IssueDialog : ContentDialog
{
    private static readonly string[] SymptomKeys =
    [
        "Issue_Flicker",
        "Issue_Artifacts",
        "Issue_Textures",
        "Issue_Freeze",
        "Issue_Other",
    ];

    private readonly List<(string Key, CheckBox Box)> boxes = [];
    private readonly TextBlock error;

    public IssueDialog(double voltageMv)
    {
        Title = Loc.Get("Issue_Title");
        PrimaryButtonText = Loc.Get("Issue_Submit");
        CloseButtonText = Loc.Get("Dialog_Cancel");
        DefaultButton = ContentDialogButton.Primary;

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = Loc.Format("Issue_Intro", Fmt.Mv(voltageMv)),
            TextWrapping = TextWrapping.Wrap,
        });
        foreach (var key in SymptomKeys)
        {
            var box = new CheckBox { Content = Loc.Get(key) };
            boxes.Add((key, box));
            panel.Children.Add(box);
        }

        NoteBox = new TextBox
        {
            Header = Loc.Get("Issue_NoteHeader"),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 72,
        };
        panel.Children.Add(NoteBox);

        error = new TextBlock
        {
            Text = Loc.Get("Issue_NoneSelected"),
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 196, 43, 28)),
            Visibility = Visibility.Collapsed,
        };
        panel.Children.Add(error);
        Content = panel;

        PrimaryButtonClick += (_, args) =>
        {
            if (SelectedSymptoms.Count > 0) return;
            args.Cancel = true;
            error.Visibility = Visibility.Visible;
        };
    }

    public TextBox NoteBox { get; }

    public IReadOnlyList<string> SelectedSymptoms => [.. boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Key)];

    public string? Note => string.IsNullOrWhiteSpace(NoteBox.Text) ? null : NoteBox.Text.Trim();
}
