using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using QuickMail.Services;

namespace QuickMail.Views;

public partial class MainWindow
{
    internal void ApplyRemoteMessageRead(Guid accountId, string folderName, string messageId) =>
        _vm.ApplyRemoteMessageRead(accountId, folderName, messageId);

    private void PrivateWebAccess_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        var service = (Application.Current as App)?.PrivateRemoteAccess;
        ActivateRemoteClientMenuItem.IsEnabled = service != null;
        PrivateWebAccessEnabledMenuItem.IsEnabled = service != null;
        PrivateWebAccessEnabledMenuItem.IsChecked = service?.IsRunning == true;
    }

    private async void ActivateRemoteClient_Click(object sender, RoutedEventArgs e)
    {
        var service = (Application.Current as App)?.PrivateRemoteAccess;
        if (service == null) return;
        var approved = MessageBox.Show(this,
            "EQM will enable its private web companion, install Tailscale with Windows Package Manager if needed, " +
            "ask you to sign in to Tailscale, and create a private HTTPS endpoint on port 8443. " +
            "It will not use public Funnel. Continue?",
            "Activate remote client", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (approved != MessageBoxResult.Yes) return;
        ActivateRemoteClientMenuItem.IsEnabled = false;
        var stage = "Preparing private access…";
        var indicator = new SlowOperationWindow("Activating remote client", () => stage) { Owner = this };
        indicator.Show();
        try
        {
            await service.StartAsync();
            var url = await new TailscaleRemoteSetupService().ActivateAsync(value => stage = value);
            indicator.Close();
            ShowRemoteClientReady(url, service);
        }
        catch (Exception ex)
        {
            LogService.Log("Activate remote client", ex);
            indicator.Close();
            MessageBox.Show(this, "Remote activation was not completed. " + ex.Message,
                "Activate remote client", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (indicator.IsVisible) indicator.Close();
            ActivateRemoteClientMenuItem.IsEnabled = true;
            PrivateWebAccessEnabledMenuItem.IsChecked = service.IsRunning;
        }
    }

    private void ShowRemoteClientReady(string privateUrl, PrivateRemoteAccessService service)
    {
        const string clientUrl = "https://dinamicatech.github.io/EudoraQuickMail/remote/";
        var previousFocus = Keyboard.FocusedElement;
        var window = new Window
        {
            Title = "Remote client active",
            Owner = this,
            Width = 560,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false
        };
        window.SetResourceReference(Control.BackgroundProperty, "Theme.WindowBackground");
        window.SetResourceReference(Control.ForegroundProperty, "Theme.TextPrimary");

        var content = new StackPanel { Margin = new Thickness(20) };
        content.Children.Add(new TextBlock
        {
            Text = "Private access is ready.",
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 12)
        });
        content.Children.Add(new TextBlock
        {
            Text = "Copy the private web access URL, open the remote client web, then enter the URL and your access code there. Both devices must be connected to the same Tailscale network.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });
        content.Children.Add(new TextBlock
        {
            Text = privateUrl,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        });

        var copyUrl = new Button { Content = "Copy private web access URL", Margin = new Thickness(0, 0, 0, 8), Padding = new Thickness(10, 6, 10, 6) };
        var openClient = new Button { Content = "Open remote client web", Margin = new Thickness(0, 0, 0, 8), Padding = new Thickness(10, 6, 10, 6) };
        var copyCode = new Button { Content = "Copy access code", Padding = new Thickness(10, 6, 10, 6) };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
        status.SetResourceReference(TextBlock.ForegroundProperty, "Theme.TextSecondary");

        copyUrl.Click += (_, _) =>
        {
            try { Clipboard.SetText(privateUrl); status.Text = "Private web access URL copied."; }
            catch (Exception ex) { status.Text = "Could not copy the URL: " + ex.Message; }
        };
        openClient.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(clientUrl) { UseShellExecute = true });
                status.Text = "Enter the private URL and access code in the remote client web.";
            }
            catch (Exception ex) { status.Text = "Could not open the remote client web: " + ex.Message; }
        };
        copyCode.Click += (_, _) =>
        {
            try { Clipboard.SetText(service.GetAccessCode()); status.Text = "Access code copied. Treat it like a password."; }
            catch (Exception ex) { status.Text = "Could not copy the access code: " + ex.Message; }
        };
        content.Children.Add(copyUrl);
        content.Children.Add(openClient);
        content.Children.Add(copyCode);
        content.Children.Add(status);
        window.Content = content;

        var actions = new[] { copyUrl, openClient, copyCode };
        window.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape) { window.Close(); args.Handled = true; }
            else if (args.Key == Key.F6)
            {
                var current = Array.FindIndex(actions, button => button.IsKeyboardFocused);
                var direction = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1;
                actions[(current + direction + actions.Length) % actions.Length].Focus();
                args.Handled = true;
            }
        };
        window.Closed += (_, _) =>
        {
            Activate();
            if (previousFocus is IInputElement focusTarget) Keyboard.Focus(focusTarget);
        };
        window.Show();
        copyUrl.Focus();
    }

    private async void PrivateWebAccessEnabled_Click(object sender, RoutedEventArgs e)
    {
        var service = (Application.Current as App)?.PrivateRemoteAccess;
        if (service == null) return;
        PrivateWebAccessEnabledMenuItem.IsEnabled = false;
        try
        {
            if (PrivateWebAccessEnabledMenuItem.IsChecked) await service.StartAsync();
            else await service.StopAsync();
            MessageBox.Show(this, service.IsRunning
                ? "Private web access is active on this computer only. Open " + PrivateRemoteAccessService.LocalUrl +
                  " locally, or configure Tailscale Serve to reach it from your private tailnet."
                : "Private web access is off.",
                "Private web access", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            LogService.Log("Toggle private web access", ex);
            MessageBox.Show(this, "Could not change private web access: " + ex.Message,
                "Private web access", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            PrivateWebAccessEnabledMenuItem.IsEnabled = true;
            PrivateWebAccessEnabledMenuItem.IsChecked = service.IsRunning;
        }
    }

    private void PrivateWebAccessCopyAddress_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(PrivateRemoteAccessService.LocalUrl);
        MessageBox.Show(this, "Local address copied. This address works on this computer. " +
            "For another device, configure Tailscale Serve and use its private HTTPS address.",
            "Private web access", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void PrivateWebAccessCopyCode_Click(object sender, RoutedEventArgs e)
    {
        var service = (Application.Current as App)?.PrivateRemoteAccess;
        if (service == null) return;
        try
        {
            Clipboard.SetText(service.GetAccessCode());
            MessageBox.Show(this, "Access code copied. Treat it like a password and clear your clipboard after use.",
                "Private web access", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            LogService.Log("Copy private web access code", ex);
            MessageBox.Show(this, "Could not load the access code: " + ex.Message,
                "Private web access", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void PrivateWebAccessCopyMcpAddress_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(PrivateRemoteAccessService.LocalUrl + "mcp");
        MessageBox.Show(this,
            "Local read-only MCP address copied. Enable private web access first. " +
            "For a client on another device in your Tailscale network, append /mcp to its private HTTPS address. " +
            "The MCP client must send the separate MCP read token as an Authorization: Bearer header.",
            "EQM MCP", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void PrivateWebAccessCopyMcpToken_Click(object sender, RoutedEventArgs e)
    {
        var service = (Application.Current as App)?.PrivateRemoteAccess;
        if (service == null) return;
        try
        {
            Clipboard.SetText(service.GetMcpReadToken());
            MessageBox.Show(this,
                "Read-only MCP token copied. It grants access to messages in all active accounts. " +
                "Treat it like a password and clear your clipboard after use. " +
                "It is separate from the remote web access code.",
                "EQM MCP", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            LogService.Log("Copy MCP read token", ex);
            MessageBox.Show(this, "Could not load the MCP token: " + ex.Message,
                "EQM MCP", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void PrivateWebAccessRotateMcpToken_Click(object sender, RoutedEventArgs e)
    {
        var service = (Application.Current as App)?.PrivateRemoteAccess;
        if (service == null) return;
        if (MessageBox.Show(this,
            "Replace the MCP read token? Existing AI clients will lose access until configured with the new token.",
            "Rotate MCP read token", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            Clipboard.SetText(service.RotateMcpReadToken());
            MessageBox.Show(this, "New MCP read token copied. Update your MCP clients and clear the clipboard after use.",
                "EQM MCP", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            LogService.Log("Rotate MCP read token", ex);
            MessageBox.Show(this, "Could not rotate the MCP token: " + ex.Message,
                "EQM MCP", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
