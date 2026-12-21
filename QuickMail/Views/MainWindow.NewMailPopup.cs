using System.Windows;
using System.Windows.Controls;
using QuickMail.Models;
using QuickMail.Services;

namespace QuickMail.Views;

public partial class MainWindow
{
    private void UpdateNewMailPopupMenu(ContextMenu menu, IReadOnlyList<MailMessageSummary> selected)
    {
        var senderItem = menu.Items.OfType<MenuItem>().First(i => Equals(i.Tag, "popup-sender"));
        var domainItem = menu.Items.OfType<MenuItem>().First(i => Equals(i.Tag, "popup-domain"));
        var enableItem = menu.Items.OfType<MenuItem>().First(i => Equals(i.Tag, "popup-enable"));
        var preferences = (Application.Current as App)?.NewMailPopupPreferences;
        var message = selected.Count == 1 ? selected[0] : null;
        var address = message is { IsOutgoing: false } ? SpamPolicy.Address(message.From) : string.Empty;
        var valid = address.Length > 0 && preferences != null;
        var blocked = valid && preferences!.IsSuppressed(address);
        senderItem.Visibility = valid && !blocked ? Visibility.Visible : Visibility.Collapsed;
        domainItem.Visibility = valid && !blocked &&
            NewMailPopupPreferenceService.CanSuppressDomain(SpamPolicy.Domain(address))
            ? Visibility.Visible : Visibility.Collapsed;
        enableItem.Visibility = blocked ? Visibility.Visible : Visibility.Collapsed;
        if (blocked)
        {
            var scope = preferences!.GetSuppression(address);
            enableItem.ToolTip = scope switch
            {
                { Sender: true, Domain: true } => "Removes both sender and domain exclusions.",
                { Domain: true } => $"Removes the exclusion for {SpamPolicy.Domain(address)}.",
                _ => $"Removes the exclusion for {address}."
            };
        }
    }

    private void MessageContextMenu_PopupSender_Click(object sender, RoutedEventArgs e) =>
        ChangeNewMailPopupPreference((service, from) => service.SuppressSender(from), "sender");

    private void MessageContextMenu_PopupDomain_Click(object sender, RoutedEventArgs e) =>
        ChangeNewMailPopupPreference((service, from) => service.SuppressDomain(from), "domain");

    private void MessageContextMenu_PopupEnable_Click(object sender, RoutedEventArgs e) =>
        ChangeNewMailPopupPreference((service, from) => service.Enable(from), "enabled");

    private void MenuManageNewMailPopups_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App { NewMailPopupPreferences: { } preferences })
            new NewMailPopupPreferencesWindow(preferences) { Owner = this }.ShowDialog();
    }

    private void ChangeNewMailPopupPreference(Action<NewMailPopupPreferenceService, string> action, string result)
    {
        if (GetSelectedMessages() is not { Count: 1 } selected || selected[0].IsOutgoing ||
            Application.Current is not App { NewMailPopupPreferences: { } preferences }) return;
        var address = SpamPolicy.Address(selected[0].From);
        if (address.Length == 0) return;
        try
        {
            var previous = result == "enabled" ? preferences.GetSuppression(address) : default;
            action(preferences, address);
            var target = result == "domain" ? SpamPolicy.Domain(address) : address;
            _vm.StatusText = result == "enabled"
                ? previous.Domain
                    ? $"New-mail pop-ups enabled for domain {SpamPolicy.Domain(address)}."
                    : $"New-mail pop-ups enabled for {address}."
                : $"New-mail pop-ups disabled for this {result}: {target}.";
        }
        catch (Exception ex)
        {
            LogService.Log("Update new-mail pop-up preference", ex);
            MessageBox.Show(this, ex.Message, "Pop-up preference could not be saved",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
