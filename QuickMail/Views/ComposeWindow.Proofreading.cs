using System.Text;
using System.Text.Json;
using System.Windows;
using QuickMail.Services;

namespace QuickMail.Views;

public partial class ComposeWindow
{
    private bool _proofreadingInProgress;

    private void MenuProofreadingProvider_Click(object sender, RoutedEventArgs e)
    {
        var settings = new ProofreadingSettingsStore(TranslationProfile);
        var dialog = new ProofreadingProviderWindow(settings.Load()) { Owner = DialogOwner };
        if (dialog.ShowDialog() == true) settings.Save(dialog.Provider);
    }

    private async void MenuReviewText_Click(object sender, RoutedEventArgs e) => await ReviewTextAsync();

    private async Task ReviewTextAsync()
    {
        if (_proofreadingInProgress) return;
        if (string.IsNullOrWhiteSpace(_vm.SpellLanguage))
        {
            var languageDialog = new ProofreadingLanguageWindow { Owner = DialogOwner };
            if (languageDialog.ShowDialog() != true) return;
            _vm.SpellLanguage = languageDialog.SelectedLanguage;
        }

        var language = _vm.SpellLanguage;
        var html = _vm.CurrentMode == QuickMail.Models.ComposeMode.Html;
        string body;
        try
        {
            if (html)
            {
                for (var attempt = 0; attempt < 150 && (_htmlEditorRecreating || !_htmlEditorReady); attempt++)
                    await Task.Delay(100);
                if (!_htmlEditorReady || HtmlBodyEditor.CoreWebView2 is null)
                    throw new InvalidOperationException("The HTML editor is not ready yet.");
                var response = await HtmlBodyEditor.CoreWebView2.ExecuteScriptAsync(
                    "window.quickmailProofreadGetText()");
                body = JsonSerializer.Deserialize<string>(response) ?? string.Empty;
            }
            else
            {
                var text = BodyBox.Text;
                var quote = SpellScan.QuoteBoundaryIndex(text);
                var signature = text.LastIndexOf("\n-- \n", StringComparison.Ordinal);
                if (signature < 0 && text.StartsWith("-- \n", StringComparison.Ordinal)) signature = 0;
                var end = text.Length;
                if (quote >= 0) end = Math.Min(end, quote);
                if (signature >= 0) end = Math.Min(end, signature);
                body = text[..end];
            }
        }
        catch (Exception ex)
        {
            LogService.Log("Read text for proofreading", ex);
            MessageBox.Show(DialogOwner, ex.Message, "Review text", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            _vm.StatusText = "There is no message text to review.";
            return;
        }

        var provider = new ProofreadingSettingsStore(TranslationProfile).Load();
        var proofreadingSettings = new ProofreadingSettingsStore(TranslationProfile);
        if (provider == ProofreadingProviderKind.Online)
        {
            var size = Encoding.UTF8.GetByteCount(body);
            if (size > 20_000)
            {
                MessageBox.Show(DialogOwner,
                    $"This message is {size:N0} bytes; the public LanguageTool API accepts at most 20,000 bytes. " +
                    "Choose the local provider or shorten the text.", "Review text",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!proofreadingSettings.HasOnlineConsent())
            {
                if (MessageBox.Show(DialogOwner,
                        "The message body text will be sent to LanguageTool over HTTPS " +
                        "for this and future online reviews. The signature and attachments are not sent. " +
                        "Continue and don't show this notice again?",
                        "Online proofreading", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
                proofreadingSettings.SaveOnlineConsent();
            }
        }
        else if (!_languageTool.IsInstalled)
        {
            if (MessageBox.Show(DialogOwner,
                    "The local LanguageTool component is not installed (approximately 252 MB). " +
                    "Install it now? Message text will remain on this computer.",
                    "Install LanguageTool", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            try
            {
                await _languageTool.InstallAsync(new Progress<string>(message => _vm.StatusText = message));
            }
            catch (Exception ex)
            {
                LogService.Log("Install LanguageTool for proofreading", ex);
                MessageBox.Show(DialogOwner, ex.Message, "LanguageTool installation",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
        }

        _proofreadingInProgress = true;
        ReviewTextButton.IsEnabled = false;
        try
        {
            _vm.StatusText = "Reviewing spelling, grammar and style…";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var issues = provider == ProofreadingProviderKind.Online
                ? await _languageTool.CheckOnlineAsync(body, language, timeout.Token)
                : await _languageTool.CheckAsync(body, language, timeout.Token);
            if (issues.Count == 0)
            {
                _vm.StatusText = "Review complete. No issues found.";
                MessageBox.Show(DialogOwner, "No issues were found in the message text.", "Review text",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dialog = new GrammarCheckWindow(body, issues) { Owner = DialogOwner };
            if (dialog.ShowDialog() != true) return;
            var selected = dialog.ChosenIssues.Where(issue => issue.Replacements.Count > 0).ToArray();
            var ordered = selected.OrderBy(issue => issue.Offset).ToArray();
            for (var index = 1; index < ordered.Length; index++)
                if (ordered[index].Offset < ordered[index - 1].Offset + ordered[index - 1].Length ||
                    ordered[index].Offset == ordered[index - 1].Offset)
                    throw new InvalidOperationException("Two selected corrections overlap. " +
                        "Select one of them and try again.");
            var bodyChanges = selected;
            if (html)
            {
                var current = JsonSerializer.Deserialize<string>(
                    await HtmlBodyEditor.CoreWebView2!.ExecuteScriptAsync("window.quickmailProofreadGetText()"));
                if (!string.Equals(current, body, StringComparison.Ordinal))
                    throw new InvalidOperationException("The body changed after review. Review it again before applying corrections.");
            }
            else if (!BodyBox.Text.StartsWith(body, StringComparison.Ordinal))
                throw new InvalidOperationException("The body changed after review. Review it again before applying corrections.");

            if (html && bodyChanges.Length > 0)
            {
                var changes = bodyChanges.Select(issue => new
                {
                    offset = issue.Offset,
                    length = issue.Length,
                    replacement = issue.Replacements[0]
                });
                var script = $"window.quickmailApplyProofreadingCorrections({JsonSerializer.Serialize(body)},{JsonSerializer.Serialize(changes)})";
                var response = await HtmlBodyEditor.CoreWebView2!.ExecuteScriptAsync(script);
                using var result = JsonDocument.Parse(response);
                if (!result.RootElement.GetProperty("ok").GetBoolean())
                    throw new InvalidOperationException(result.RootElement.GetProperty("reason").GetString());
            }
            else if (bodyChanges.Length > 0)
            {
                BodyBox.Text = LanguageToolService.ApplyPreferredReplacements(body, bodyChanges) +
                    BodyBox.Text[body.Length..];
            }
            _vm.StatusText = $"Applied {selected.Length} proofreading correction{(selected.Length == 1 ? "" : "s")}.";
        }
        catch (Exception ex)
        {
            LogService.Log("Review message text", ex);
            _vm.StatusText = "Proofreading could not be completed.";
            MessageBox.Show(DialogOwner, ex.Message, "Review text", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _proofreadingInProgress = false;
            ReviewTextButton.IsEnabled = true;
        }
    }

}
