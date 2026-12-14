using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace VoltCurve.App.Services;

/// <summary>Simple dialog to name a curve before saving it into VoltCurve's profile library.</summary>
public sealed class NameProfileDialog : ContentDialog
{
    private readonly TextBox nameBox;
    private readonly TextBlock error;

    public NameProfileDialog(string suggestedName, string summary)
    {
        Title = Loc.Get("SaveLibrary_Title");
        PrimaryButtonText = Loc.Get("SaveLibrary_Save");
        CloseButtonText = Loc.Get("Dialog_Cancel");
        DefaultButton = ContentDialogButton.Primary;

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = summary,
            TextWrapping = TextWrapping.Wrap,
        });

        nameBox = new TextBox
        {
            Header = Loc.Get("SaveLibrary_NameHeader"),
            Text = suggestedName,
            MaxLength = 60,
        };
        nameBox.SelectAll();
        panel.Children.Add(nameBox);

        error = new TextBlock
        {
            Text = Loc.Get("SaveLibrary_EmptyError"),
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 196, 43, 28)),
            Visibility = Visibility.Collapsed,
        };
        panel.Children.Add(error);
        Content = panel;

        PrimaryButtonClick += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(nameBox.Text)) return;
            args.Cancel = true;
            error.Visibility = Visibility.Visible;
        };
    }

    public string ProfileName => nameBox.Text.Trim();
}
