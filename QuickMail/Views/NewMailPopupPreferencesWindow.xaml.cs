using System.Windows;
using System.Windows.Controls;
using QuickMail.Services;

namespace QuickMail.Views;

public partial class NewMailPopupPreferencesWindow : Window
{
    private readonly NewMailPopupPreferenceService _preferences;

    public NewMailPopupPreferencesWindow(NewMailPopupPreferenceService preferences)
    {
        _preferences = preferences;
        InitializeComponent();
        RefreshLists();
    }

    private void RefreshLists()
    {
        SendersList.ItemsSource = _preferences.SuppressedSenders;
        DomainsList.ItemsSource = _preferences.SuppressedDomains;
        EnableSenderButton.IsEnabled = EnableDomainButton.IsEnabled = false;
    }

    private void SendersList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        EnableSenderButton.IsEnabled = SendersList.SelectedItem is string;

    private void DomainsList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        EnableDomainButton.IsEnabled = DomainsList.SelectedItem is string;

    private void EnableSender_Click(object sender, RoutedEventArgs e)
    {
        if (SendersList.SelectedItem is not string address) return;
        try { _preferences.EnableSender(address); RefreshLists(); }
        catch (Exception ex) { ShowError(ex); }
    }

    private void EnableDomain_Click(object sender, RoutedEventArgs e)
    {
        if (DomainsList.SelectedItem is not string domain) return;
        try { _preferences.EnableDomain(domain); RefreshLists(); }
        catch (Exception ex) { ShowError(ex); }
    }

    private void ShowError(Exception ex)
    {
        LogService.Log("Update new-mail pop-up exclusion", ex);
        MessageBox.Show(this, ex.Message, "Pop-up preference could not be saved",
            MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
