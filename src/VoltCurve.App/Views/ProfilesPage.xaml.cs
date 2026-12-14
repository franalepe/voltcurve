using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using VoltCurve.App.Services;
using VoltCurve.App.ViewModels;

namespace VoltCurve.App.Views;

/// <summary>Profiles page: lets the user see the active curve and switch between saved profiles in one click.</summary>
public sealed partial class ProfilesPage : Page
{
    public ProfilesPage()
    {
        InitializeComponent();
    }

    public ProfilesViewModel ViewModel { get; } = AppViewModels.Current.Profiles;

    protected override void OnNavigatedTo(NavigationEventArgs e) => _ = ViewModel.RefreshAsync();

    private void GoResults_Click(object sender, RoutedEventArgs e) => AppNavigation.Go("results");
}
