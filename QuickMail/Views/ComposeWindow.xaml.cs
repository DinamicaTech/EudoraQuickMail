using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using QuickMail.Controls;
using QuickMail.Helpers;
using QuickMail.Models;
using QuickMail.Services;
using QuickMail.ViewModels;

namespace QuickMail.Views;

/// <summary>
/// A single item in the autocomplete suggestion list. Wraps either a
/// <see cref="ContactModel"/> (one address) or a <see cref="GroupModel"/>
/// (expands to all member addresses on accept).
/// </summary>
internal sealed class AddressSuggestion
{
    public ContactModel? Contact { get; }
    public GroupModel?   Group   { get; }
    public bool IsGroup => Group is not null;

    /// <summary>Bold first line shown in the popup row.</summary>
    public string PrimaryText => IsGroup
        ? Group!.Name
        : string.IsNullOrWhiteSpace(Contact!.DisplayName) ? Contact.EmailAddress : Contact.DisplayName;

    /// <summary>Dimmed second line shown below the primary text.</summary>
    public string SecondaryText => IsGroup
        ? $"{Group!.ResolvedMemberCount} member{(Group!.ResolvedMemberCount == 1 ? "" : "s")} — group"
        : Contact!.EmailAddress;

    /// <summary>Full accessible name read by the screen reader for the list item.</summary>
    public string Display => IsGroup
        ? $"{Group!.Name}, group, {Group!.ResolvedMemberCount} member{(Group!.ResolvedMemberCount == 1 ? "" : "s")}"
        : string.IsNullOrWhiteSpace(Contact!.DisplayName)
            ? Contact.EmailAddress
            : $"{Contact.DisplayName} {Contact.EmailAddress}";

    public AddressSuggestion(ContactModel c) { Contact = c; }
    public AddressSuggestion(GroupModel g)   { Group   = g; }
}

[SuppressMessage("Design", "CA1001", Justification = "_autocompleteCts is cancelled and disposed in OnClosed; WPF never calls Dispose on a Window, so implementing IDisposable would be dead code.")]
public partial class ComposeWindow : Window
{
    private RepeatedSendWindow? _repeatedSendDialog;
    internal const string HtmlEditorBridgeResourceName = "QuickMail.Assets.HugeRte.editor.html";
    // WebView2 runs this before any page script, including HugeRTE's iframe listeners.  Handling
    // external files here is intentionally redundant with editor.html: the early bridge wins the
    // event-order race that otherwise lets HugeRTE display "Dropped file type is not supported"
    // before QuickMail's normal editor-init handler sees a PDF/Office/ZIP file.
    internal const string EarlyAttachmentDropBridgeScript = """
        (() => {
          if (window.__quickMailEarlyAttachmentDropBridge) return;
          window.__quickMailEarlyAttachmentDropBridge = true;

          const isFileDrag = event => {
            const transfer = event.dataTransfer;
            return !!transfer &&
              (Array.from(transfer.types || []).includes('Files') || transfer.files?.length > 0);
          };
          const consume = event => {
            event.preventDefault();
            event.stopPropagation();
            event.stopImmediatePropagation();
          };
          const send = message => {
            const payload = JSON.stringify(message);
            // CoreWebView2.WebMessageReceived only receives messages from the top-level
            // document.  HugeRTE edits in a child iframe, so relay its payload to the host page.
            if (window.top !== window) {
              window.top.postMessage({ quickMailAttachmentDrop: payload }, '*');
              return;
            }
            window.chrome?.webview?.postMessage(payload);
          };

          if (window.top === window) {
            window.addEventListener('message', event => {
              const payload = event.data?.quickMailAttachmentDrop;
              if (typeof payload === 'string') window.chrome?.webview?.postMessage(payload);
            });
          }

          document.addEventListener('dragover', event => {
            if (!isFileDrag(event)) return;
            consume(event);
            event.dataTransfer.dropEffect = 'copy';
          }, true);

          document.addEventListener('drop', event => {
            if (!isFileDrag(event)) return;
            const files = Array.from(event.dataTransfer?.files || []);
            consume(event);
            for (const file of files) {
              const reader = new FileReader();
              reader.onload = () => {
                const dataUrl = String(reader.result || '');
                const separator = dataUrl.indexOf(',');
                if (separator < 0) {
                  send({ type: 'attachment-drop-error', message: `Could not read ${file.name}.` });
                  return;
                }
                send({
                  type: 'attachment-drop',
                  name: file.name,
                  contentType: file.type || '',
                  size: file.size,
                  contentBase64: dataUrl.slice(separator + 1)
                });
              };
              reader.onerror = () => send({
                type: 'attachment-drop-error',
                message: `Could not read ${file.name}.`
              });
              reader.readAsDataURL(file);
            }
          }, true);
        })();
        """;

    private readonly ComposeViewModel   _vm;
    private readonly IContactService    _contactService;
    private readonly ITemplateService   _templateService;
    private readonly IConfigService     _configService;
    private readonly IRecipientValidationService? _recipientValidationService;
    private readonly ICustomDictionaryService? _customDictionary;
    private readonly CatalanSpellCheckService _catalanSpellCheck;
    private readonly LanguageToolService _languageTool;
    private readonly IThemeService? _themeService;
    private readonly CommandRegistry    _registry = new();
    private TokenizedAddressBox? _activeAddressControl;
    private CancellationTokenSource? _autocompleteCts;
    // Suppresses the chip-list announcement on the next focus-arrived event.
    // Set before moving focus into the autocomplete popup so the return trip
    // doesn't re-announce addresses the user is actively editing.
    private bool _suppressNextFocusAnnouncement;
    private int _lastAnnouncedSpellingIndex = -1;
    private TextPointer? _richSpellingWordStart;
    private TextPointer? _richSpellingWordEnd;
    private bool _htmlEditorReady;
    private string _htmlEnvironmentLanguage = string.Empty;
    private bool _htmlEditorRecreating;
    private string? _pendingHtml;
    private RichBodySnapshot _htmlSnapshot = RichBodySnapshot.Empty;
    private readonly Dictionary<string, TaskCompletionSource> _htmlCaptureRequests = new();
    private long _htmlSnapshotRevision;

    // Track the current spelling error so Alt+1/2/3 can replace it with a suggestion.
    private int _currentSpellingWordStart = -1;
    private int _currentSpellingWordEnd = -1;
    private List<string>? _currentSpellingSuggestions;

    // Suppress spelling announcements during programmatic text changes (e.g. Alt+1 replacement).
    private bool _suppressSpellingAnnouncement;

    // Set when we handle an Alt+key shortcut in PreviewKeyDown. Cleared by the WndProc hook
    // after suppressing the SC_KEYMENU message that WPF's AccessKeyManager would otherwise
    // use to steal focus to the menu bar after our handler returns.
    private bool _suppressNextMenuActivation;
    private bool _closeAfterDraftSave;
    private bool _languageDetectionAttempted;
    private bool _applyingDetectedLanguage;
    private DispatcherTimer? _detectedLanguageReloadTimer;
    private string? _detectedLanguagePendingReload;
    private Window? _dockedOwner;
    private bool _dockedDisposed;
    private bool _isDocked;

    private Window DialogOwner => _dockedOwner ?? this;

    private ProfileContext TranslationProfile =>
        Application.Current is App app ? app.Profile ?? ProfileContext.Default() : ProfileContext.Default();

    private void TranslateSelectionShortcut_Executed(object sender, ExecutedRoutedEventArgs e) =>
        MenuTranslateSelection_Click(sender, new RoutedEventArgs());

    private async void MenuTranslateSelection_Click(object sender, RoutedEventArgs e)
    {
        string selected;
        if (_vm.CurrentMode == ComposeMode.Html)
        {
            if (!_htmlEditorReady || HtmlBodyEditor.CoreWebView2 is null) return;
            var json = await HtmlBodyEditor.CoreWebView2.ExecuteScriptAsync("window.quickmailGetSelection()");
            selected = JsonSerializer.Deserialize<string>(json) ?? string.Empty;
        }
        else selected = BodyBox.SelectedText;

        if (string.IsNullOrWhiteSpace(selected))
        {
            MessageBox.Show(DialogOwner, "Select the text you want to translate first.", "Translate Selection",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new TranslateSelectionWindow(TranslationProfile, selected) { Owner = DialogOwner };
        if (dialog.ShowDialog() != true) return;
        if (_vm.CurrentMode == ComposeMode.Html)
            await HtmlBodyEditor.CoreWebView2.ExecuteScriptAsync(
                $"window.quickmailReplaceSelection({JsonSerializer.Serialize(dialog.Translation)})");
        else BodyBox.SelectedText = dialog.Translation;
    }

    private void MenuTranslationProviders_Click(object sender, RoutedEventArgs e) =>
        new TranslationProvidersWindow(TranslationProfile) { Owner = DialogOwner }.ShowDialog();

    private async Task TranslateHtmlContextSelectionAsync(string selected, string target)
    {
        if (string.IsNullOrWhiteSpace(selected)) return;
        var source = _vm.SpellLanguage switch
        {
            "es-ES" => "es",
            "ca-ES" => "ca",
            "en-US" => "en",
            _ => string.Empty,
        };
        if (string.IsNullOrEmpty(source))
        {
            MessageBox.Show(DialogOwner, "Select a correction language before translating.", "Translate Selection",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            _vm.StatusText = "Translating selected text…";
            var store = new TranslationSettingsStore(TranslationProfile);
            var provider = store.Load().DefaultProvider;
            // DeepL does not expose Catalan; use the installed offline provider whenever
            // Catalan is either side of the requested translation.
            if (source == "ca" || target == "ca") provider = TranslationProviderKind.Argos;
            var translated = await new TranslationService(store).TranslateAsync(selected, source, target, provider);
            if (HtmlBodyEditor.CoreWebView2 is not null)
                await HtmlBodyEditor.CoreWebView2.ExecuteScriptAsync(
                    $"window.quickmailReplaceSelection({JsonSerializer.Serialize(translated)})");
            _vm.StatusText = "Selected text translated.";
        }
        catch (Exception ex)
        {
            LogService.Log("Compose context translation failed", ex);
            _vm.StatusText = "Translation failed.";
            MessageBox.Show(DialogOwner, ex.Message, "Translate Selection", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task CheckHtmlContextGrammarAsync(string selected)
    {
        if (string.IsNullOrWhiteSpace(selected)) return;
        var language = _vm.SpellLanguage switch
        {
            "es-ES" => "es",
            "ca-ES" => "ca-ES",
            "en-US" => "en-US",
            _ => string.Empty,
        };
        if (string.IsNullOrEmpty(language))
        {
            MessageBox.Show(DialogOwner, "Select a correction language before checking grammar.", "Grammar Check",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!_languageTool.IsInstalled)
        {
            var answer = MessageBox.Show(DialogOwner,
                "Grammar checking needs the local LanguageTool component (approximately 252 MB to download). " +
                "It is installed once in this QuickMail profile and no message text is sent to the Internet. Install it now?",
                "Install LanguageTool", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
            try
            {
                var progress = new Progress<string>(message => _vm.StatusText = message);
                await _languageTool.InstallAsync(progress);
            }
            catch (Exception ex)
            {
                LogService.Log("LanguageTool installation failed", ex);
                MessageBox.Show(DialogOwner, ex.Message, "LanguageTool Installation",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
        }

        var previousCursor = Cursor;
        try
        {
            Cursor = Cursors.Wait;
            IsEnabled = false;
            _vm.StatusText = "Checking grammar…";
            var issues = await _languageTool.CheckAsync(selected, language);
            if (issues.Count == 0)
            {
                _vm.StatusText = "Grammar check complete. No issues found.";
                MessageBox.Show(DialogOwner, "No grammar issues were found in the selected text.", "Grammar Check",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var dialog = new GrammarCheckWindow(selected, issues) { Owner = DialogOwner };
            if (dialog.ShowDialog() == true && HtmlBodyEditor.CoreWebView2 is not null)
                await HtmlBodyEditor.CoreWebView2.ExecuteScriptAsync(
                    $"window.quickmailReplaceSelection({JsonSerializer.Serialize(dialog.CorrectedText)})");
            _vm.StatusText = $"Grammar check complete. {issues.Count} possible issue{(issues.Count == 1 ? "" : "s")} found.";
        }
        catch (Exception ex)
        {
            LogService.Log("LanguageTool grammar check failed", ex);
            _vm.StatusText = "Grammar check failed.";
            MessageBox.Show(DialogOwner, ex.Message, "Grammar Check", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsEnabled = true;
            Cursor = previousCursor;
        }
    }

    // Last block type announced while navigating in HTML mode (e.g. "Heading 2", "Normal text").
    // Used to suppress repeat announcements when the caret stays on the same paragraph type.
    private string? _lastAnnouncedBlockType;

    // Suppress formatting-while-navigating announcements during mode switches and programmatic loads.
    private bool _suppressFormattingAnnouncement;

    // Set to true in PreviewKeyDown when a character-generating key is pressed (typing).
    // BodyBox_SelectionChanged skips spelling announcements while this is true; if the
    // AnnounceSpellingWhileTyping setting is on, a debounce timer fires instead after
    // the user pauses so the full word (not a partial) is what gets announced.
    private bool _caretMovedByTyping;

    // Debounce timer for spelling announcements while typing. Resets on every character
    // keystroke; fires ~500 ms after the user pauses, by which point the word is complete.
    private DispatcherTimer? _spellingTypingTimer;
    private static readonly TimeSpan SpellingTypingDelay = TimeSpan.FromMilliseconds(500);

    // True once the WPF speller has been enabled on the editors. Enabling is deferred
    // off the construction path (issue #181); EnsureSpellCheckEnabled flips this exactly
    // once, from either the deferred pre-warm or a spell-check entry point.
    private bool _spellCheckEnabled;

    public ComposeWindow(ComposeViewModel vm, IContactService contactService, ITemplateService templateService, IConfigService configService, ICustomDictionaryService? customDictionary = null, IThemeService? themeService = null, IRecipientValidationService? recipientValidationService = null)
    {
        _vm = vm;
        _contactService = contactService;
        _templateService = templateService;
        _configService = configService;
        _recipientValidationService = recipientValidationService;
        _customDictionary = customDictionary;
        _catalanSpellCheck = new CatalanSpellCheckService(customDictionary);
        _languageTool = new LanguageToolService(TranslationProfile);
        _themeService = themeService;
        // Decide the real initial editor before XAML is displayed. This includes reopened
        // drafts/scheduled mail and rich replies, so the plain TextBox is never rendered first.
        vm.CurrentMode = ResolveInitialComposeMode();
        InitializeComponent();
        foreach (var box in new[] { ToBox, CcBox, BccBox })
            box.ValidateAddressRequested = ValidateRecipientAsync;
        DataContext = vm;
        ConfigureStoredMessageEditMode();
        ApplyComposeMode();
        Closed += (_, _) => _languageTool.Dispose();

        // Spell-check is turned on in code (not via SpellCheck.IsEnabled in XAML) and
        // deferred to Background priority — see EnableSpellCheckDeferred for why (#181).
        EnableSpellCheckDeferred();

        // Keep the custom-dictionary registration fresh when words are added (WPF only
        // re-reads a lexicon on remove + re-add of its Uri). The initial registration
        // runs inside EnableSpellCheckDeferred, after the speller is enabled. Paired
        // unsubscribe is in Closed.
        if (_customDictionary != null)
        {
            _customDictionary.DictionaryChanged += RegisterCustomDictionary;
            Closed += (_, _) => _customDictionary.DictionaryChanged -= RegisterCustomDictionary;
        }

        // ── Compose command palette ──────────────────────────────────────────────
        RegisterComposeCommands();

        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.StatusText) && !string.IsNullOrEmpty(vm.StatusText))
                // The VM classifies its own status text: progress as Status, the outcome of a
                // command as Result. An outcome also interrupts, because "Send failed" arriving
                // behind a queued "Sending…" is heard after the user has already moved on. (#396)
                AccessibilityHelper.Announce(this, vm.StatusText,
                    interrupt: vm.StatusCategory == AnnouncementCategory.Result,
                    category: vm.StatusCategory);
            else if (e.PropertyName == nameof(vm.CurrentMode))
                ApplyComposeMode();
        };

        WireRichCompose();
        // Queue the seeded document before WebView2 starts. InitializeHtmlEditorAsync consumes
        // it as its first document instead of briefly loading an empty HTML editor and reloading.
        if (vm.CurrentMode == ComposeMode.Html)
            vm.LoadSeededHtmlBody();

        // Wire the View confirmation callback so the VM stays out of System.Windows.
        vm.RecipientPrivacyRequested = assessment =>
        {
            var answer = MessageBox.Show(DialogOwner,
                $"TO and CC expose {assessment.VisibleCount} recipients across {assessment.DomainCount} different domains. " +
                "They may not expect their addresses to be shared.\n\n" +
                "Yes: put your own address in TO and move all TO/CC recipients to BCC, retaining existing BCC recipients, then continue.\n" +
                "No: continue with the addresses visible.\nCancel: return to editing without sending.",
                "Protect recipients' privacy", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
            return answer switch
            {
                MessageBoxResult.Yes => RecipientPrivacyChoice.ProtectWithBcc,
                MessageBoxResult.No => RecipientPrivacyChoice.KeepVisible,
                _ => RecipientPrivacyChoice.Cancel
            };
        };
        vm.ConfirmationRequested = (message, title) =>
            MessageBox.Show(DialogOwner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning)
            == MessageBoxResult.Yes;
        vm.ErrorDialogRequested += (title, message) =>
            MessageBox.Show(DialogOwner, message, title, MessageBoxButton.OK, MessageBoxImage.Error);
        vm.WarningDialogRequested += (message, title) =>
            MessageBox.Show(DialogOwner, message, title, MessageBoxButton.OK, MessageBoxImage.Warning);

        // Win32 file dialogs are View-layer (CLAUDE.md MVVM rules); the VM requests
        // paths and the View owns the dialog.
        vm.OpenFilePathsRequested = () =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Add Attachments" };
            return dlg.ShowDialog(DialogOwner) == true ? dlg.FileNames : null;
        };

        vm.PromptTemplateNameRequested = suggested =>
        {
            var dialog = new TextPromptWindow("Save as Template", "Template name:", suggested) { Owner = DialogOwner };
            return dialog.ShowDialog() == true ? dialog.Value : null;
        };
        vm.PromptScheduleTimeRequested = suggested =>
        {
            var dialog = new TextPromptWindow("Send Later", "Local date and time (date only = 09:00):", suggested.ToString("g"))
            { Owner = DialogOwner };
            if (dialog.ShowDialog() != true) return null;
            if (ScheduledDateParser.TryParse(dialog.Value, System.Globalization.CultureInfo.CurrentCulture,
                    out var value)) return value;
            MessageBox.Show(DialogOwner, "Enter a valid local date and time.", "Send Later",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        };

        vm.PromptRepetitionRequested = suggested =>
        {
            var dialog = new RepeatedSendWindow(suggested) { Owner = DialogOwner };
            _repeatedSendDialog = dialog;
            var completion = new TaskCompletionSource<RepeatedSendRequest?>(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.Closed += (_, _) =>
            {
                _repeatedSendDialog = null;
                completion.TrySetResult(dialog.Request);
            };
            dialog.Show();
            return completion.Task;
        };

        // Wire the template picker so the VM stays out of System.Windows.
        vm.InsertTemplateRequested += () =>
        {
            var pickerVm = new TemplatePickerViewModel(_templateService);
            var dialog = new TemplatePickerWindow(pickerVm) { Owner = DialogOwner };
            if (dialog.ShowDialog() == true)
                return Task.FromResult(dialog.SelectedTemplate);
            return Task.FromResult<MessageTemplate?>(null);
        };

        foreach (var box in new[] { ToBox, CcBox, BccBox })
        {
            box.InputTextChanged             += AddressBox_InputTextChanged;
            box.PreviewKeyDown               += AddressBox_PreviewKeyDown;
            box.IsKeyboardFocusWithinChanged += AddressBox_IsKeyboardFocusWithinChanged;
            box.AddToContactsRequested       =  AddChipToContacts;
        }

        // Commit any typing left in address boxes before the VM's Send check runs.
        SendButton.Click += (_, _) => CommitAllAddressInputs();

        // When the autocomplete popup closes for any reason, restore the suppress flag
        // so the address box will commit normally on the next LostKeyboardFocus.
        AutoCompletePopup.Closed += (_, _) =>
        {
            if (_activeAddressControl != null)
                _activeAddressControl.SuppressLostFocusCommit = false;
        };

        // Reply / Reply-All: To is already filled in, so land in the body at the top.
        // New compose / Forward: To is empty, so land in the To field.
        // Announce the sending account once the choice has settled, not on every arrow
        // press — the screen reader already reads each account name as you pass it.
        FromCombo.DropDownClosed    += (_, _) => AnnounceSenderAccount(onlyIfChanged: true);
        FromCombo.LostKeyboardFocus += (_, _) => AnnounceSenderAccount(onlyIfChanged: true);

        Loaded += async (_, _) => await InitializeEditorOnLoadedAsync();
        BodyBox.SelectionChanged += BodyBox_SelectionChanged;
        RichBodyBox.SelectionChanged += RichBodyBox_SelectionChanged;
        RichBodyBox.PreviewKeyDown += RichBodyBox_PreviewKeyDown;
        Closing += OnWindowClosing;
        ConfirmSaveOnClose = () =>
        {
            var editingStored = vm.IsEditingStoredMessage;
            var r = MessageBox.Show(DialogOwner,
                editingStored
                    ? "Do you want to save the changes to this locally stored message before closing?"
                    : "Do you want to save this message as a draft before closing?",
                editingStored ? "Save Message?" : "Save Draft?",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);
            return Task.FromResult<bool?>(r switch
            {
                MessageBoxResult.Yes => true,
                MessageBoxResult.No  => false,
                _                    => null,
            });
        };

        // Auto-save: quiet periodic draft saves. Success shows in the status row
        // only; a failure is announced once (Status category) by the VM event.
        vm.AutoSaveFailed += message =>
            AccessibilityHelper.Announce(this, message, category: AnnouncementCategory.Status);
        var cfg = _configService.Load();
        if (cfg.AutoSaveDrafts && !vm.IsEditingStoredMessage)
        {
            _autoSaveTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(Math.Clamp(cfg.AutoSaveIntervalSeconds, 30, 600)),
            };
            _autoSaveTimer.Tick += (_, _) => _ = _vm.AutoSaveAsync();
            _autoSaveTimer.Start();
            Closed += (_, _) => _autoSaveTimer.Stop();
        }
    }

    private DispatcherTimer? _autoSaveTimer;
    private MarkdownPreviewWindow? _previewWindow;

    /// <summary>
    /// Invoked when a dirty window is closing to ask whether to save the draft.
    /// Returns true = save, false = discard, null = cancel (keep open).
    /// Set to null in headless/test contexts to skip the dialog and discard.
    /// </summary>
    internal Func<Task<bool?>>? ConfirmSaveOnClose { get; set; }

    private void ConfigureStoredMessageEditMode()
    {
        if (!_vm.IsEditingStoredMessage) return;

        FromCombo.IsEnabled = false;
        ToBox.IsEnabled = false;
        CcBox.IsEnabled = false;
        BccBox.IsEnabled = false;
        AddFilesButton.Visibility = Visibility.Collapsed;
        AttachmentList.Visibility = Visibility.Collapsed;

        NormalComposeButtons.Visibility = Visibility.Collapsed;
        StoredMessageEditButtons.Visibility = Visibility.Visible;
        MenuSend.Visibility = Visibility.Collapsed;
        MenuSendLater.Visibility = Visibility.Collapsed;
        MenuSendRepeatedly.Visibility = Visibility.Collapsed;
        MenuSaveDraft.Visibility = Visibility.Collapsed;
        MenuSaveStoredMessage.Visibility = Visibility.Visible;
        MenuInsertTemplate.Visibility = Visibility.Collapsed;
        MenuSaveTemplate.Visibility = Visibility.Collapsed;
        MenuAddAttachments.Visibility = Visibility.Collapsed;
        MenuComposeSeparator1.Visibility = Visibility.Collapsed;
        MenuComposeSeparator2.Visibility = Visibility.Collapsed;
        MenuComposeSeparator3.Visibility = Visibility.Collapsed;

        foreach (var binding in InputBindings.OfType<KeyBinding>())
            if (binding.Key == Key.S && binding.Modifiers == ModifierKeys.Control)
                binding.Command = _vm.SaveStoredMessageCommand;
        foreach (var binding in InputBindings.OfType<KeyBinding>()
                     .Where(item => item.Key == Key.S && item.Modifiers == ModifierKeys.Alt).ToList())
            InputBindings.Remove(binding);
    }

    // ── Autocomplete ─────────────────────────────────────────────────────────

    private async void AddressBox_InputTextChanged(object? sender, TextChangedEventArgs e)
    {
        _activeAddressControl = (TokenizedAddressBox)sender!;
        var searchToken = _activeAddressControl.CurrentInputText.Trim();
        if (searchToken.Length < 1) { AutoCompletePopup.IsOpen = false; return; }

        // Cancel and dispose the superseded CTS (its token was already captured by the
        // in-flight search, which unwinds via OperationCanceledException).
        var previous = _autocompleteCts;
        _autocompleteCts = new CancellationTokenSource();
        try { previous?.Cancel(); previous?.Dispose(); } catch { /* best effort */ }

        try
        {
            var ct = _autocompleteCts.Token;
            // Run both searches concurrently (both are cache-backed so fast).
            var contactTask = _contactService.SearchContactsAsync(searchToken, ct);
            var groupTask   = _contactService.SearchGroupsAsync(searchToken, ct);
            await Task.WhenAll(contactTask, groupTask);

            // Groups appear first: picking a group is more efficient than picking
            // many individuals. Empty groups are already excluded by SearchGroupsAsync.
            var combined = groupTask.Result.Select(g => new AddressSuggestion(g))
                .Concat(contactTask.Result.Select(c => new AddressSuggestion(c)))
                .ToList();

            if (combined.Count == 0) { AutoCompletePopup.IsOpen = false; return; }

            SuggestionList.ItemsSource        = combined;
            AutoCompletePopup.PlacementTarget = _activeAddressControl;
            AutoCompletePopup.Placement       = PlacementMode.Bottom;
            AutoCompletePopup.IsOpen          = true;

            AccessibilityHelper.Announce(this,
                combined.Count == 1 ? "1 suggestion" : $"{combined.Count} suggestions",
                category: AnnouncementCategory.Result);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer keystroke
        }
        catch (Exception ex)
        {
            // Autocomplete is a convenience feature; corrupt legacy contact data or an I/O error
            // must never escape an async-void text event and take down the compose window.
            AutoCompletePopup.IsOpen = false;
            LogService.Log("Address autocomplete failed", ex);
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is System.Windows.Interop.HwndSource src)
            src.AddHook(SuppressMenuActivationHook);
    }

    private IntPtr SuppressMenuActivationHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_KEYUP      = 0x0101;
        const int WM_SYSKEYUP   = 0x0105;
        const int WM_SYSCOMMAND = 0x0112;
        const int VK_MENU       = 0x12;   // Alt key
        const int SC_KEYMENU    = 0xF100;

        // WM_KEYUP(VK_MENU): Alt released. Eat it before DefWindowProc generates
        // WM_SYSCOMMAND/SC_KEYMENU AND before WPF's AccessKeyManager/Menu can respond
        // to the key-up event. Without this interception, both paths can activate the
        // menu bar regardless of WPF-level e.Handled flags.
        if ((msg == WM_KEYUP || msg == WM_SYSKEYUP) && wParam.ToInt32() == VK_MENU)
        {
            LogService.Debug($"[AltMenu] hook saw {(msg == WM_KEYUP ? "WM_KEYUP" : "WM_SYSKEYUP")}(VK_MENU), suppress={_suppressNextMenuActivation}");
            if (_suppressNextMenuActivation)
            {
                _suppressNextMenuActivation = false;
                handled = true;
                return IntPtr.Zero;
            }
        }

        // Belt-and-suspenders: catch SC_KEYMENU in case DefWindowProc generated it
        // via a path the above didn't intercept (e.g. WM_SYSKEYUP from Alt itself).
        if (msg == WM_SYSCOMMAND && (wParam.ToInt32() & 0xFFF0) == SC_KEYMENU)
        {
            LogService.Debug($"[AltMenu] hook saw WM_SYSCOMMAND/SC_KEYMENU wParam=0x{wParam.ToInt32():X}, suppress={_suppressNextMenuActivation}");
            if (_suppressNextMenuActivation)
            {
                _suppressNextMenuActivation = false;
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void AddressBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ReferenceEquals(sender, ToBox) && e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None)
        {
            ToBox.CommitPendingInput();
            e.Handled = true;
            SubjectBox.Focus();
            return;
        }
        if (!AutoCompletePopup.IsOpen) return;
        if (e.Key == Key.Down)
        {
            // Suppress the LostKeyboardFocus commit before moving focus into the popup.
            // The popup lives in a separate HwndSource so IsKeyboardFocusWithin on the
            // address box becomes false the moment SuggestionList gets focus, which
            // would otherwise cause CommitPendingInput to run on the partial input.
            ((TokenizedAddressBox)sender).SuppressLostFocusCommit = true;
            // Also suppress the chip-list announcement for the return trip — the user
            // is actively editing this field and doesn't need it read back to them.
            _suppressNextFocusAnnouncement = true;
            SuggestionList.Focus();
            SuggestionList.SelectedIndex = 0;
            (SuggestionList.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            AutoCompletePopup.IsOpen = false;
            e.Handled = true;
        }
    }

    private void AddressBox_IsKeyboardFocusWithinChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue)
        {
            // Focus arrived in this address box.  If there are already chips, announce
            // them so the user knows the field isn't empty — without this, a screen
            // reader lands on the edit cursor after all the chips and just says "Edit".
            if (!_suppressNextFocusAnnouncement)
            {
                var box = (TokenizedAddressBox)sender;
                var chips = box.GetChips();
                if (chips.Count > 0)
                {
                    var text = chips.Count <= 5
                        ? string.Join(", ", chips.Select(c => c.Label))
                        : $"{chips.Count} addresses";
                    AccessibilityHelper.Announce(this, text, category: AnnouncementCategory.Result);
                }
            }
            _suppressNextFocusAnnouncement = false;
            return;
        }

        // Focus left — close the autocomplete popup unless it's the popup that took focus.
        Dispatcher.InvokeAsync(() =>
        {
            if (!SuggestionList.IsKeyboardFocusWithin)
                AutoCompletePopup.IsOpen = false;
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Swallows Enter on the From combo when its dropdown is closed, and confirms the
    /// chosen account out loud instead. Arrowing through a closed combo already changes
    /// the selected account, so Enter has nothing left to select — but WPF lets an
    /// unhandled Enter travel on to any default button, which used to send the message
    /// (issue #201). The Send button is no longer IsDefault; this keeps the reported
    /// gesture inert even if a default button is reintroduced.
    /// Enter with the dropdown open is left alone so the combo can commit the highlighted
    /// item and close normally — DropDownClosed does the announcing on that path.
    /// </summary>
    private void FromCombo_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Return && Keyboard.Modifiers == ModifierKeys.None && !FromCombo.IsDropDownOpen)
        {
            e.Handled = true;
            // Enter here is an explicit "use this account", so confirm it even when the
            // account did not change — the user asked, so answer.
            AnnounceSenderAccount(onlyIfChanged: false);
        }
    }

    /// <summary>The account last announced as the From address, so a settled choice is announced once.</summary>
    private Guid? _announcedSenderAccountId;

    /// <summary>
    /// Announces the sending account as a Result — it is the outcome of an action the user
    /// just took, not background progress. Called when the choice settles: Enter on the
    /// closed combo, the dropdown closing, or focus leaving the combo. Announcing on every
    /// SelectionChanged would speak over the screen reader's own reading of each account
    /// name while arrowing through the closed combo.
    /// </summary>
    private void AnnounceSenderAccount(bool onlyIfChanged)
    {
        var account = _vm.SenderAccount;
        if (account is null) return;
        if (onlyIfChanged && account.Id == _announcedSenderAccountId) return;

        _announcedSenderAccountId = account.Id;
        AccessibilityHelper.Announce(this,
            $"{account.AccountLabel} used as From address",
            category: AnnouncementCategory.Result);
    }

    internal void SuggestionList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter || e.Key == Key.Tab)
        {
            // Mark handled immediately so the Enter key does not reach the IsDefault
            // Send button.  AcceptSuggestion is deferred so focus does not transition
            // from the popup's HwndSource to the main window while the key event is
            // still routing — that mid-event transition is what triggers the default
            // button.
            e.Handled = true;
            if (SuggestionList.SelectedItem is AddressSuggestion s)
                Dispatcher.InvokeAsync(() => AcceptSuggestion(s), DispatcherPriority.Input);
        }
        else if (e.Key == Key.Escape)
        {
            AutoCompletePopup.IsOpen = false;
            _activeAddressControl?.FocusInput();
            e.Handled = true;
        }
        else if (e.Key == Key.Up && SuggestionList.SelectedIndex <= 0)
        {
            AutoCompletePopup.IsOpen = false;
            _activeAddressControl?.FocusInput();
            e.Handled = true;
        }
    }

    internal void SuggestionList_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (SuggestionList.SelectedItem is AddressSuggestion s) AcceptSuggestion(s);
    }

    private void AcceptSuggestion(AddressSuggestion suggestion)
    {
        if (_activeAddressControl == null) return;
        if (suggestion.IsGroup)
            AcceptGroupSuggestion(suggestion.Group!);
        else
            AcceptContactSuggestion(suggestion.Contact!);
        AutoCompletePopup.IsOpen = false;
    }

    private void AcceptContactSuggestion(ContactModel contact)
    {
        _activeAddressControl!.AcceptSuggestion(contact.DisplayName ?? string.Empty, contact.EmailAddress);
    }

    /// <summary>
    /// Expands a group suggestion into individual address chips — one per resolved
    /// member. The input text is cleared on the first chip (via AcceptSuggestion on
    /// TokenizedAddressBox) and subsequent members are added via AddAddress. Async
    /// because loading the contact list is cache-backed but needs to be awaited.
    /// </summary>
    private async void AcceptGroupSuggestion(GroupModel group)
    {
        // Capture the target box before any await so it cannot change out from under us.
        var targetBox = _activeAddressControl;
        if (targetBox == null) return;

        var allContacts = await _contactService.LoadAllContactsAsync();
        var byId = allContacts.ToDictionary(c => c.Id);
        var members = group.MemberContactIds
            .Where(id => byId.ContainsKey(id))
            .Select(id => byId[id])
            .OrderByDescending(c => c.LastUsedTicks)
            .ThenBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (members.Count == 0) return;

        // First member clears the partial input text; remaining just add chips.
        targetBox.AcceptSuggestion(members[0].DisplayName ?? string.Empty, members[0].EmailAddress);
        for (int i = 1; i < members.Count; i++)
            targetBox.AddAddress(members[i].DisplayName ?? string.Empty, members[i].EmailAddress);

        _ = _contactService.TouchGroupAsync(group.Id);

        AccessibilityHelper.Announce(this,
            members.Count == 1
                ? $"Inserted 1 address from group '{group.Name}'"
                : $"Inserted {members.Count} addresses from group '{group.Name}'",
            category: AnnouncementCategory.Result);
    }

    // ── Address helpers ───────────────────────────────────────────────────────

    private void CommitAllAddressInputs()
    {
        foreach (var box in new[] { ToBox, CcBox, BccBox })
            box.CommitPendingInput();
    }

    private async Task AddChipToContacts(string displayName, string email)
    {
        if (string.IsNullOrWhiteSpace(email)) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var existing = await _contactService.SearchContactsAsync(email, cts.Token);
        var dup = existing.FirstOrDefault(c =>
            c.EmailAddress.Equals(email, StringComparison.OrdinalIgnoreCase));
        if (dup != null)
        {
            // SetStatusOutcome, not StatusText plus a separate Announce: assigning StatusText
            // already announces it through the binding above, so announcing again here queued the
            // same sentence twice under one activity id.
            _vm.SetStatusOutcome($"{email} is already in your address book.");
        }
        else
        {
            await _contactService.UpsertContactAsync(new Models.ContactModel
            {
                DisplayName = displayName,
                EmailAddress = email
            });
            var label = string.IsNullOrWhiteSpace(displayName) ? email : $"{displayName} ({email})";
            _vm.SetStatusOutcome($"Added {label} to address book.");
        }
    }

    // ── Ctrl+K: Check Addresses ───────────────────────────────────────────────

    private async Task<RecipientValidationResult> ValidateRecipientAsync(string address, bool smtpProbe)
    {
        if (!IsValidEmailAddress(address))
            return new(RecipientValidationState.Invalid,
                "Invalid email address syntax. Check the recipient before sending.");

        if (_recipientValidationService is null)
            return new(RecipientValidationState.Indeterminate,
                "The address syntax is valid, but the mailbox has not been verified.");

        if (Application.Current is App { MailActivityPolicy.Mode: MailActivityMode.Offline })
        {
            var offline = new RecipientValidationResult(RecipientValidationState.Indeterminate,
                "QuickMail is offline. Go online to verify this recipient.", CanProbe: true);
            if (smtpProbe) _vm.SetStatusOutcome(offline.Detail);
            return offline;
        }

        if (smtpProbe) _vm.SetStatusOutcome($"Checking {address} with the destination SMTP server…");
        var result = smtpProbe
            ? await _recipientValidationService.ProbeAsync(address, _vm.SenderAccount?.Username)
            : await _recipientValidationService.ClassifyAsync(address);
        if (smtpProbe) _vm.SetStatusOutcome(result.Detail);
        return result;
    }

    private async void CheckAddresses()
    {
        int total = ToBox.GetChips().Count + CcBox.GetChips().Count + BccBox.GetChips().Count;
        if (total == 0)
        {
            AccessibilityHelper.Announce(this, "No addresses to check.", category: AnnouncementCategory.Result);
            return;
        }

        int resolved = 0, invalid = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        foreach (var box in new[] { ToBox, CcBox, BccBox })
        {
            var chips = box.GetChips().ToList();
            for (int i = 0; i < chips.Count; i++)
            {
                if (cts.IsCancellationRequested) break;
                var chip = chips[i];

                if (!IsValidEmailAddress(chip.EmailAddress))
                {
                    if (!chip.EmailAddress.Contains('@'))
                    {
                        // Might be a bare name — try contact lookup
                        var results = await _contactService.SearchContactsAsync(chip.EmailAddress, cts.Token);
                        if (results.Count == 1)
                        {
                            box.UpdateChip(i, results[0].DisplayName ?? string.Empty, results[0].EmailAddress, isInvalid: false);
                            resolved++;
                        }
                        else
                        {
                            box.UpdateChip(i, chip.DisplayName, chip.EmailAddress, isInvalid: true);
                            invalid++;
                        }
                    }
                    else
                    {
                        box.UpdateChip(i, chip.DisplayName, chip.EmailAddress, isInvalid: true);
                        invalid++;
                    }
                }
                else if (string.IsNullOrWhiteSpace(chip.DisplayName))
                {
                    // Valid email — try to enrich with a contact display name
                    var results = await _contactService.SearchContactsAsync(chip.EmailAddress, cts.Token);
                    var match = results.FirstOrDefault(r =>
                        r.EmailAddress.Equals(chip.EmailAddress, StringComparison.OrdinalIgnoreCase));
                    if (match != null && !string.IsNullOrEmpty(match.DisplayName))
                    {
                        box.UpdateChip(i, match.DisplayName, chip.EmailAddress, isInvalid: false);
                        resolved++;
                    }
                }
            }
        }

        string summary;
        if (invalid > 0)
            summary = $"{total} address{(total == 1 ? "" : "es")} checked. {invalid} unrecognized.";
        else if (resolved > 0)
            summary = $"{total} address{(total == 1 ? "" : "es")} checked. {resolved} resolved from contacts.";
        else
            summary = $"{total} address{(total == 1 ? "" : "es")} checked. All valid.";

        _vm.SetStatusOutcome(summary);
    }

    private static bool IsValidEmailAddress(string email)
    {
        if (!EmailAddressValidator.TryNormalize(email, out var normalized)) return false;
        var at = normalized.LastIndexOf('@');
        if (at < 0 || at == normalized.Length - 1) return false;
        var domain = normalized[(at + 1)..];
        if (domain.StartsWith('[') && domain.EndsWith(']'))
        {
            var literal = domain[1..^1];
            if (literal.StartsWith("IPv6:", StringComparison.OrdinalIgnoreCase)) literal = literal[5..];
            return IPAddress.TryParse(literal, out _);
        }
        return domain.Contains('.', StringComparison.Ordinal);
    }

    protected override void OnClosed(EventArgs e)
    {
        _detectedLanguageReloadTimer?.Stop();
        // Belt-and-suspenders: OnWindowClosing already closed the Spelling
        // dialog silently, but close paths that bypass it must not leave the
        // owned dialog to fire its completion UI against this dead window.
        CloseSpellCheckDialogSilently();
        // Cancel before Dispose so a still-running autocomplete search unwinds via
        // OperationCanceledException rather than ObjectDisposedException.
        try { _autocompleteCts?.Cancel(); _autocompleteCts?.Dispose(); } catch { /* best effort */ }
        _autocompleteCts = null;
        _vm.Dispose();
        _repeatedSendDialog?.Close();
        base.OnClosed(e);
    }

    internal async Task<bool> PrepareForBackupAsync()
    {
        if (_vm.IsBusy) return false;
        CommitAllAddressInputs();
        await CaptureDurableHtmlAsync();
        if (_vm.IsSent || !_vm.IsDirty) return true;
        await _vm.AutoSaveAsync();
        return !_vm.IsDirty;
    }

    private async void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_closeAfterDraftSave)
            return;
        _vm.CancelAutoSave();
        _previewWindow?.Close();
        CloseSpellCheckDialogSilently();

        // If the message was sent, or nothing was edited, let the window close freely.
        if (_vm.IsSent || !_vm.IsDirty)
            return;

        // Prevent the window from closing until the user decides.
        e.Cancel = true;

        // ConfirmSaveOnClose is null in headless/test contexts — discard without asking.
        var confirm = ConfirmSaveOnClose;
        var decision = confirm != null ? await confirm() : false;

        if (decision == null)
            return; // cancelled — keep window open

        if (decision == false)
        {
            Closing -= OnWindowClosing;
            e.Cancel = false;
            return;
        }

        // decision == true: save either the local annotation or a draft first.
        if (_vm.IsEditingStoredMessage)
            await _vm.SaveStoredMessageCommand.ExecuteAsync(null);
        else
            await _vm.SaveDraftCommand.ExecuteAsync(null);
        if (_vm.StatusText.Contains("failed", StringComparison.OrdinalIgnoreCase))
            return;

        // WPF forbids calling Close while an asynchronous Closing handler from the
        // same close request is still unwinding. Queue a fresh close operation.
        _closeAfterDraftSave = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(Close));
    }

    // Alt+A (compose.focusAttachments, issue #439): move focus to this draft's attachment list,
    // the same gesture that reaches the attachment list of an open message. Selects the first
    // item so the screen reader lands on an attachment rather than the empty list shell. The
    // list is collapsed when the draft has no attachments, so announce that instead of moving
    // focus to a hidden control. Ctrl+Shift+A remains "Add Attachments…".
    private void FocusAttachmentList()
    {
        if (AttachmentList.Visibility == Visibility.Visible && AttachmentList.Items.Count > 0)
            AttachmentList.Focus();
        else
            AccessibilityHelper.Announce(this, "No attachments.",
                interrupt: true, category: AnnouncementCategory.Result);
    }

    // Selecting the first item lives here rather than in FocusAttachmentList so Tab (TabIndex 6)
    // and Alt+A land in the same place — on an attachment, not on the empty list shell. Same
    // pattern as the reading pane and MessageWindow.
    private void AttachmentList_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // GotKeyboardFocus bubbles; only act when focus landed on the ListBox itself, not on a
        // child ListBoxItem that already has it.
        if (!ReferenceEquals(e.OriginalSource, AttachmentList)) return;
        if (AttachmentList.Items.Count == 0) return;

        if (AttachmentList.SelectedIndex < 0)
            AttachmentList.SelectedIndex = 0;

        var container = AttachmentList.ItemContainerGenerator
            .ContainerFromIndex(AttachmentList.SelectedIndex);
        if (container is ListBoxItem item)
            item.Focus();
    }

    // Delete key removes selected attachment from the compose list.
    private void AttachmentList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && AttachmentList.SelectedItem is AttachmentModel a)
        {
            _vm.RemoveAttachmentCommand.Execute(a);
            e.Handled = true;
        }
    }

    // Drag-and-drop: accept file drops anywhere on the compose window.
    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            var validFiles = files.Where(f => f != null).ToList();
            if (validFiles.Count > 0)
            {
                int before = _vm.Attachments.Count;
                foreach (var f in validFiles)
                    await _vm.AddAttachmentFromPathAsync(f);
                int added = _vm.Attachments.Count - before;
                if (added > 0)
                    AccessibilityHelper.Announce(this,
                        added == 1 ? "1 file attached" : $"{added} files attached",
                        category: AnnouncementCategory.Result);
            }
        }
    }

    // Alt+U → Subject field; Alt+M → From combo; Alt+Y → Body; Ctrl+V with files → add attachments; Escape → cancel.
    // Ctrl+Shift+P → Command Palette; F7 → Check Spelling dialog; Ctrl+F7 / Ctrl+Shift+F7 → inline misspelling navigation.
    // Ctrl+Enter → Send message (secondary shortcut alongside Alt+S).
    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // On many European layouts AltGr is reported by WPF as Ctrl+Alt. It is a
        // character modifier (not a QuickMail shortcut), so leave @ and similar
        // characters to the focused text editor/address field.
        var pressedModifiers = Keyboard.Modifiers;
        if ((pressedModifiers & (ModifierKeys.Control | ModifierKeys.Alt)) ==
            (ModifierKeys.Control | ModifierKeys.Alt))
            return;
        if (e.Key == Key.F4 && pressedModifiers == ModifierKeys.Control)
        {
            _vm.CancelCommand.Execute(null);
            e.Handled = true;
            return;
        }
        // Ctrl+Shift+P: open the command palette
        if (e.Key == Key.P && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            OpenCommandPalette();
            e.Handled = true;
            return;
        }

        // Ctrl+Enter: send the message (secondary shortcut alongside Alt+S)
        if (e.Key == Key.Return && Keyboard.Modifiers == ModifierKeys.Control)
        {
            CommitAllAddressInputs();
            _vm.SendCommand.Execute(null);
            e.Handled = true;
            return;
        }

        // Ctrl+V: if the clipboard contains files, paste them as attachments
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && Clipboard.ContainsFileDropList())
        {
            var files = Clipboard.GetFileDropList().Cast<string>().Where(f => f != null).ToList();
            if (files.Count > 0)
            {
                int before = _vm.Attachments.Count;
                foreach (string f in files)
                    await _vm.AddAttachmentFromPathAsync(f);
                int added = _vm.Attachments.Count - before;
                if (added > 0)
                    AccessibilityHelper.Announce(this,
                        added == 1 ? "1 file attached" : $"{added} files attached",
                        category: AnnouncementCategory.Result);
            }
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            // Transient UI consumes Escape itself: an open menu (focus sits on a
            // MenuItem) or an open combo dropdown must close without closing the
            // whole compose window. This preview handler tunnels ahead of them,
            // so step aside instead of cancelling.
            if (Keyboard.FocusedElement is MenuItem
                || FromCombo.IsDropDownOpen
                || ModeSelector.IsDropDownOpen
                || AutoCompletePopup.IsOpen
                || _previewWindow != null)
            {
                _previewWindow?.Close();
                return;
            }
            _vm.CancelCommand.Execute(null);
            e.Handled = true;
            return;
        }
        else if (e.SystemKey == Key.U && (Keyboard.Modifiers & ModifierKeys.Alt) != 0)
        {
            SubjectBox.Focus();
            SubjectBox.SelectAll();
            e.Handled = true;
            _suppressNextMenuActivation = true;
            LogService.Debug("[AltMenu] Alt+U handled; arming suppress");
        }
        else if (e.SystemKey == Key.M && (Keyboard.Modifiers & ModifierKeys.Alt) != 0)
        {
            FromCombo.Focus();
            FromCombo.IsDropDownOpen = true;
            e.Handled = true;
            _suppressNextMenuActivation = true;
            LogService.Debug("[AltMenu] Alt+M handled; arming suppress");
        }
        else if (e.SystemKey == Key.Y && (Keyboard.Modifiers & ModifierKeys.Alt) != 0)
        {
            FocusActiveEditor();
            e.Handled = true;
            _suppressNextMenuActivation = true;
            LogService.Debug("[AltMenu] Alt+Y handled; arming suppress");
        }

        // ── Registry-based compose commands ──────────────────────────────────
        if (e.Handled) return;  // already dispatched above — don't double-execute
        var key = e.Key == Key.System ? e.SystemKey
            : e.Key == Key.ImeProcessed ? e.ImeProcessedKey
            : e.Key;
        var modifiers = Keyboard.Modifiers;
        var cmd = _registry.FindByGesture(key, modifiers);
        if (cmd != null && (cmd.IsAvailable?.Invoke() ?? true))
        {
            LogService.Debug($"[AltMenu] registry cmd '{cmd.Id}' (modifiers={modifiers}) handled; arming suppress={((modifiers & ModifierKeys.Alt) != 0)}");
            cmd.Execute();
            e.Handled = true;
            if ((modifiers & ModifierKeys.Alt) != 0)
                _suppressNextMenuActivation = true;
        }
    }

    // Belt-and-suspenders: if the WndProc hook above didn't eat the Alt key release
    // (e.g. the window is closing so the hook is gone), handle the WPF-level event
    // here. Note: Alt release arrives as e.Key=Key.LeftAlt (WM_KEYUP, not WM_SYSKEYUP),
    // so do NOT check Key.System — that condition never fires for the Alt key UP.
    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (!_suppressNextMenuActivation) return;
        if (e.Key == Key.LeftAlt || e.Key == Key.RightAlt)
        {
            LogService.Debug($"[AltMenu] Window_PreviewKeyUp suppressing Key={e.Key}");
            _suppressNextMenuActivation = false;
            e.Handled = true;
        }
    }

    /// <summary>
    /// When the caret moves into a misspelled word during normal cursor navigation,
    /// announce it to screen readers so users hear about spelling errors without
    /// needing to press F7.
    /// </summary>
    private void BodyBox_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressSpellingAnnouncement) return;
        if (_caretMovedByTyping) return;
        if (!_configService.Load().AnnounceSpellingWhileNavigating) return;
        AnnounceSpellingAtCurrentPosition();
    }

    private void RichBodyBox_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressFormattingAnnouncement) return;
        if (_vm.CurrentMode != ComposeMode.Html) return;

        var config = _configService.Load();

        if (config.AnnounceFormattingWhileNavigating)
        {
            var paragraph = RichBodyBox.Selection.Start.Paragraph;
            var blockType = BlockTypeLabel(paragraph);
            if (blockType != _lastAnnouncedBlockType)
            {
                _lastAnnouncedBlockType = blockType;
                AccessibilityHelper.Announce(this, blockType, category: AnnouncementCategory.Result);
            }
        }

        if (!_caretMovedByTyping && config.AnnounceSpellingWhileNavigating)
            AnnounceSpellingAtCurrentPosition();
    }

    /// <summary>
    /// Pre-warms spell-checking at Background dispatcher priority so it runs after the
    /// window has shown.
    ///
    /// Enabling <see cref="SpellCheck"/> spins up WPF's Natural-Language speller,
    /// whose COM class-object activation (<c>NLGSpellerInterop.NlGetClassObject</c>)
    /// is a synchronous, pump-waiting call on the STA UI thread. When it ran during
    /// <c>InitializeComponent()</c> — while the window's control tree was being built
    /// — it could intermittently never return and freeze the whole app (AppHangB1,
    /// issue #181), a window badly widened by x64-on-ARM64 emulation. Deferring to
    /// Background priority moves the activation off the construction path to a point
    /// where the dispatcher is already pumping normally, so it no longer blocks the
    /// window from opening.
    /// </summary>
    private void EnableSpellCheckDeferred()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            // The window may have closed before this queued op ran; nothing to enable.
            if (!IsLoaded) return;
            EnsureSpellCheckEnabled();
        }));
    }

    /// <summary>
    /// Enables spell-check on the three editors and registers the custom dictionary,
    /// exactly once. Idempotent. Called from the deferred pre-warm
    /// (<see cref="EnableSpellCheckDeferred"/>) and, as a safety net, from every
    /// spell-check entry point (F7 dialog, Next/Previous misspelling, navigation
    /// announcement) so a spell action taken in the brief window before the deferred
    /// callback fires never runs against a disabled speller — which would silently
    /// return no errors and falsely report "no misspellings" (#181 follow-up). The
    /// custom dictionary is registered after enabling, since it also touches the
    /// speller.
    /// </summary>
    private void EnsureSpellCheckEnabled()
    {
        if (_spellCheckEnabled) return;
        if (string.IsNullOrEmpty(_vm.SpellLanguage)) return;
        _spellCheckEnabled = true;
        foreach (var editor in new TextBoxBase[] { SubjectBox, BodyBox, RichBodyBox })
            SpellCheck.SetIsEnabled(editor, true);
        RegisterCustomDictionary();
    }

    /// <summary>
    /// (Re-)registers the custom dictionary lexicon on every spell-checked editor.
    /// Remove-then-add forces WPF to re-read the file, which is how a word added
    /// mid-session stops being flagged without reopening the window.
    /// </summary>
    private void RegisterCustomDictionary()
    {
        if (_customDictionary == null) return;
        if (!System.IO.File.Exists(_customDictionary.DictionaryPath)) return;

        var uri = new Uri(_customDictionary.DictionaryPath);
        foreach (var editor in new TextBoxBase[] { BodyBox, RichBodyBox, SubjectBox })
        {
            var dictionaries = SpellCheck.GetCustomDictionaries(editor);
            dictionaries.Remove(uri);
            dictionaries.Add(uri);
        }
    }

    private void ClearSpellingContext()
    {
        _lastAnnouncedSpellingIndex = -1;
        _richSpellingWordStart = null;
        _richSpellingWordEnd = null;
        _currentSpellingWordStart = -1;
        _currentSpellingWordEnd = -1;
        _currentSpellingSuggestions = null;
    }

    private void AnnounceSpellingAtCurrentPosition()
    {
        EnsureSpellCheckEnabled();
        if (_vm.CurrentMode == ComposeMode.Html)
        {
            AnnounceSpellingAtRichPosition();
            return;
        }

        var text = BodyBox.Text;
        if (string.IsNullOrEmpty(text)) return;

        int caret = BodyBox.CaretIndex;
        int checkIndex = (caret > 0 && caret == text.Length) ? caret - 1 : caret;
        if (checkIndex < 0 || checkIndex >= text.Length)
        {
            ClearSpellingContext();
            return;
        }

        var error = BodyBox.GetSpellingError(checkIndex);
        if (error == null)
        {
            ClearSpellingContext();
            return;
        }

        int wordStart = checkIndex;
        while (wordStart > 0 && !char.IsWhiteSpace(text[wordStart - 1]))
            wordStart--;
        int wordEnd = checkIndex;
        while (wordEnd < text.Length && !char.IsWhiteSpace(text[wordEnd]))
            wordEnd++;

        if (wordStart == _lastAnnouncedSpellingIndex) return;
        _lastAnnouncedSpellingIndex = wordStart;

        var word = text.Substring(wordStart, wordEnd - wordStart);
        var suggestions = error.Suggestions.Take(3).ToList();

        _currentSpellingWordStart = wordStart;
        _currentSpellingWordEnd = wordEnd;
        _currentSpellingSuggestions = suggestions;

        AccessibilityHelper.Announce(this, BuildSpellingAnnouncement(word, suggestions),
            category: AnnouncementCategory.Result);
    }

    private void AnnounceSpellingAtRichPosition()
    {
        var pos = RichBodyBox.CaretPosition;
        var error = RichBodyBox.GetSpellingError(pos);
        if (error == null)
        {
            // CaretPosition may be at the end of a selected word (one position past the
            // error boundary), so check one insertion position back before giving up.
            var prev = pos.GetNextInsertionPosition(LogicalDirection.Backward);
            if (prev != null) error = RichBodyBox.GetSpellingError(prev);
            if (error == null) { ClearSpellingContext(); return; }
            pos = prev!;
        }

        var wordRange = RichBodyBox.GetSpellingErrorRange(pos);
        if (wordRange == null) { ClearSpellingContext(); return; }

        if (_richSpellingWordStart != null &&
            _richSpellingWordStart.CompareTo(wordRange.Start) == 0)
            return;

        _richSpellingWordStart = wordRange.Start;
        _richSpellingWordEnd   = wordRange.End;

        var suggestions = error.Suggestions.Take(3).ToList();
        _currentSpellingSuggestions = suggestions;

        AccessibilityHelper.Announce(this, BuildSpellingAnnouncement(wordRange.Text, suggestions),
            category: AnnouncementCategory.Result);
    }

    private void ResetSpellingTypingTimer()
    {
        if (_spellingTypingTimer == null)
        {
            _spellingTypingTimer = new DispatcherTimer { Interval = SpellingTypingDelay };
            _spellingTypingTimer.Tick += (_, _) =>
            {
                _spellingTypingTimer!.Stop();
                AnnounceSpellingAtCurrentPosition();
            };
        }
        _spellingTypingTimer.Stop();
        _spellingTypingTimer.Start();
    }

    private string BuildSpellingAnnouncement(string word, List<string> suggestions)
    {
        var cfg = _configService.Load();
        if (!cfg.AnnounceSpellingSuggestions || suggestions.Count == 0)
            return $"Misspelling: {word}.";
        if (cfg.SpellingSuggestionsVerbosity == "justSuggestions")
            return $"Misspelling: {word}. {string.Join(", ", suggestions)}.";
        var numbered = string.Join(", ", suggestions.Select((s, i) => $"{i + 1}: {s}"));
        return $"Misspelling: {word}. {numbered}.";
    }

    private static bool IsTypingKey(Key key, ModifierKeys modifiers)
    {
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != ModifierKeys.None)
            return false;

        return key switch
        {
            Key.Back or Key.Delete or Key.Return or Key.Tab or Key.Escape or Key.Space or
            Key.Left or Key.Right or Key.Up or Key.Down or
            Key.Home or Key.End or Key.PageUp or Key.PageDown or
            Key.F1  or Key.F2  or Key.F3  or Key.F4  or Key.F5  or Key.F6  or
            Key.F7  or Key.F8  or Key.F9  or Key.F10 or Key.F11 or Key.F12 or
            Key.Insert or Key.PrintScreen or Key.Pause or Key.Scroll or
            Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or
            Key.LeftAlt   or Key.RightAlt   or Key.LWin or Key.RWin or
            Key.CapsLock  or Key.NumLock    or Key.Apps or Key.Sleep => false,
            _ => true
        };
    }

    /// <summary>
    /// Typing detection for spelling announcements, Alt+1/2/3 quick replace,
    /// and Markdown list indent/dedent on Tab.
    /// </summary>
    private void BodyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        _caretMovedByTyping = IsTypingKey(e.Key, e.KeyboardDevice.Modifiers);
        if (_caretMovedByTyping && _configService.Load().AnnounceSpellingWhileTyping)
            ResetSpellingTypingTimer();
        else if (!_caretMovedByTyping)
            _spellingTypingTimer?.Stop();

        // Alt+1/2/3: replace the current misspelled word with the corresponding suggestion.
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0
            && _currentSpellingSuggestions is { Count: > 0 }
            && _currentSpellingWordStart >= 0
            && _currentSpellingWordEnd > _currentSpellingWordStart)
        {
            int suggestionIndex = e.SystemKey switch
            {
                Key.D1 => 0,
                Key.D2 => 1,
                Key.D3 => 2,
                _ => -1
            };
            if (suggestionIndex >= 0 && suggestionIndex < _currentSpellingSuggestions.Count)
            {
                var replacement = _currentSpellingSuggestions[suggestionIndex];
                var text = BodyBox.Text;
                var before = text[.._currentSpellingWordStart];
                var after = text[_currentSpellingWordEnd..];

                _suppressSpellingAnnouncement = true;
                BodyBox.Text = before + replacement + after;
                BodyBox.CaretIndex = _currentSpellingWordStart + replacement.Length;
                _suppressSpellingAnnouncement = false;

                BodyBox.Focus();
                AccessibilityHelper.Announce(this, $"Replaced with {replacement}.",
                    category: AnnouncementCategory.Result);
                ClearSpellingContext();
                e.Handled = true;
                // Arm Alt-menu suppression so the Alt key release that follows this
                // Alt+digit shortcut does not activate the menu bar (focus stealing).
                _suppressNextMenuActivation = true;
                return;
            }
        }

        // Tab/Shift+Tab on a list line in Markdown mode: indent or dedent.
        if (e.Key == Key.Tab && _vm.CurrentMode == ComposeMode.Markdown
            && (Keyboard.Modifiers == ModifierKeys.None || Keyboard.Modifiers == ModifierKeys.Shift))
        {
            var isShift = Keyboard.Modifiers == ModifierKeys.Shift;
            var edit = isShift
                ? MarkdownEditing.DedentListItem(BodyBox.Text, BodyBox.CaretIndex)
                : MarkdownEditing.IndentListItem(BodyBox.Text, BodyBox.CaretIndex);
            if (edit.HasValue)
            {
                ApplyMarkdownEdit(edit.Value);
                e.Handled = true;
                return;
            }
        }

        // Shift+Tab when not consumed by list dedent above: move focus back to the
        // previous header field. AcceptsTab=True blocks WPF's natural tab-navigation
        // for Shift+Tab just as it does for forward Tab.
        if (e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.Shift)
        {
            ((UIElement)sender).MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
            e.Handled = true;
            return;
        }

        // Spelling keys (F7 dialog, Ctrl+F7 / Ctrl+Shift+F7 inline) dispatch
        // through the command registry in Window_PreviewKeyDown — no hardcoded
        // branch here, so user rebinds always win.
    }

    private void RichBodyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        _caretMovedByTyping = IsTypingKey(e.Key, e.KeyboardDevice.Modifiers);
        if (_caretMovedByTyping && _configService.Load().AnnounceSpellingWhileTyping)
            ResetSpellingTypingTimer();
        else if (!_caretMovedByTyping)
            _spellingTypingTimer?.Stop();

        // Alt+1/2/3: replace the current misspelled word with the corresponding suggestion.
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0
            && _currentSpellingSuggestions is { Count: > 0 }
            && _richSpellingWordStart != null && _richSpellingWordEnd != null)
        {
            int suggestionIndex = e.SystemKey switch
            {
                Key.D1 => 0,
                Key.D2 => 1,
                Key.D3 => 2,
                _ => -1
            };
            if (suggestionIndex >= 0 && suggestionIndex < _currentSpellingSuggestions.Count)
            {
                var replacement = _currentSpellingSuggestions[suggestionIndex];
                // Use the stored TextPointers directly — re-fetching via GetSpellingErrorRange
                // can return null when the word is selected or the caret is past its boundary.
                var wordRange = new TextRange(_richSpellingWordStart, _richSpellingWordEnd);

                _suppressFormattingAnnouncement = true;
                wordRange.Text = replacement;
                RichBodyBox.Selection.Select(wordRange.End, wordRange.End);
                _suppressFormattingAnnouncement = false;

                AccessibilityHelper.Announce(this, $"Replaced with {replacement}.",
                    category: AnnouncementCategory.Result);
                ClearSpellingContext();
                e.Handled = true;
                // Arm Alt-menu suppression so the Alt key release that follows this
                // Alt+digit shortcut does not activate the menu bar (focus stealing).
                _suppressNextMenuActivation = true;
                return;
            }
        }

        if (e.Key != Key.Tab) return;
        if (Keyboard.Modifiers != ModifierKeys.None && Keyboard.Modifiers != ModifierKeys.Shift) return;

        var para = RichBodyBox.CaretPosition.Paragraph;
        if (para?.Parent is not ListItem)
        {
            // Shift+Tab from a non-list paragraph: move focus back to the previous
            // header field. AcceptsTab=True blocks the natural WPF focus navigation
            // for both Tab and Shift+Tab, so we have to do it explicitly.
            if (Keyboard.Modifiers == ModifierKeys.Shift)
            {
                ((UIElement)sender).MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
                e.Handled = true;
            }
            return;
        }

        _suppressFormattingAnnouncement = true;
        if (Keyboard.Modifiers == ModifierKeys.Shift)
            EditingCommands.DecreaseIndentation.Execute(null, RichBodyBox);
        else
            EditingCommands.IncreaseIndentation.Execute(null, RichBodyBox);
        _suppressFormattingAnnouncement = false;

        e.Handled = true;
        _vm.MarkBodyDirty();

        var newPara = RichBodyBox.CaretPosition.Paragraph;
        var label = BlockTypeLabel(newPara);
        _lastAnnouncedBlockType = label;
        AccessibilityHelper.Announce(this, label, category: AnnouncementCategory.Result);
    }

    // ── Command Palette ──────────────────────────────────────────────────────

    private void RegisterComposeCommands()
    {
        _registry.Register(new CommandDefinition(
            id: "compose.send", category: "Compose", title: "Send Message",
            execute: () => { CommitAllAddressInputs(); _vm.SendCommand.Execute(null); },
            defaultKey: Key.S, defaultModifiers: ModifierKeys.Alt,
            isAvailable: () => !_vm.IsEditingStoredMessage));

        _registry.Register(new CommandDefinition(
            id: "compose.saveDraft", category: "Compose", title: "Save Draft",
            execute: () => _vm.SaveDraftCommand.Execute(null),
            defaultKey: Key.S, defaultModifiers: ModifierKeys.Control,
            isAvailable: () => !_vm.IsEditingStoredMessage));

        _registry.Register(new CommandDefinition(
            id: "compose.saveStoredMessage", category: "Compose", title: "Save Message",
            execute: () => _vm.SaveStoredMessageCommand.Execute(null),
            defaultKey: Key.S, defaultModifiers: ModifierKeys.Control,
            isAvailable: () => _vm.IsEditingStoredMessage));

        _registry.Register(new CommandDefinition(
            id: "compose.addAttachments", category: "Compose", title: "Add Attachments…",
            execute: () => _vm.AddAttachmentsCommand.Execute(null),
            defaultKey: Key.H, defaultModifiers: ModifierKeys.Control,
            isAvailable: () => !_vm.IsEditingStoredMessage));

        _registry.Register(new CommandDefinition(
            id: "compose.focusAttachments", category: "Compose", title: "Focus Attachment List",
            execute: FocusAttachmentList,
            defaultKey: Key.A, defaultModifiers: ModifierKeys.Alt));

        _registry.Register(new CommandDefinition(
            id: "compose.insertTemplate", category: "Compose", title: "Insert Template…",
            execute: () => _vm.InsertTemplateCommand.Execute(null)));

        _registry.Register(new CommandDefinition(
            id: "compose.saveAsTemplate", category: "Compose", title: "Save as Template",
            execute: () => _vm.SaveAsTemplateCommand.Execute(null)));

        _registry.Register(new CommandDefinition(
            id: "compose.cancel", category: "Compose", title: "Cancel / Close",
            execute: () => _vm.CancelCommand.Execute(null),
            defaultKey: Key.Escape, defaultModifiers: ModifierKeys.None));

        _registry.Register(new CommandDefinition(
            id: "compose.focusBody", category: "Compose", title: "Focus Message Body",
            execute: FocusActiveEditor,
            defaultKey: Key.Y, defaultModifiers: ModifierKeys.Alt));

        _registry.ApplyUserOverrides(_configService.Load().CustomHotkeys);

        _registry.Register(new CommandDefinition(
            id: "compose.checkAddresses", category: "Compose", title: "Check Addresses",
            execute: CheckAddresses,
            defaultKey: Key.K, defaultModifiers: ModifierKeys.Control));

        // F7 is the full Check Spelling dialog (classic word-processor binding);
        // inline navigation moved to Ctrl+F7 / Ctrl+Shift+F7. User overrides in
        // hotkeys.json take precedence over these defaults as always.
        _registry.Register(new CommandDefinition(
            id: "compose.checkSpelling", category: "Compose", title: "Check Spelling…",
            execute: CheckSpelling,
            defaultKey: Key.F7, defaultModifiers: ModifierKeys.None,
            isAvailable: () => _vm.IsSpellNavAvailable));

        _registry.Register(new CommandDefinition(
            id: "compose.nextMisspelling", category: "Compose", title: "Next Misspelling",
            execute: () => NavigateSpellingError(forward: true),
            defaultKey: Key.F7, defaultModifiers: ModifierKeys.Control));

        _registry.Register(new CommandDefinition(
            id: "compose.prevMisspelling", category: "Compose", title: "Previous Misspelling",
            execute: () => NavigateSpellingError(forward: false),
            defaultKey: Key.F7, defaultModifiers: ModifierKeys.Control | ModifierKeys.Shift));

        _registry.Register(new CommandDefinition(
            id: "compose.toggleSpellingAnnouncements", category: "Compose",
            title: "Toggle Spelling Announcements",
            execute: ToggleSpellingAnnouncements));

        _registry.Register(new CommandDefinition(
            id: "compose.repeatSpelling", category: "Compose",
            title: "Repeat Spelling Announcement",
            execute: RepeatSpellingAnnouncement,
            defaultKey: Key.F7, defaultModifiers: ModifierKeys.Alt));

        RegisterRichComposeCommands();

        _registry.Register(new CommandDefinition(
            id: "compose.openAddressBook", category: "Compose", title: "Address Book",
            execute: OpenAddressBook,
            defaultKey: Key.B, defaultModifiers: ModifierKeys.Control | ModifierKeys.Shift));

        _registry.Register(new CommandDefinition(
            id: "compose.announceAutoSave", category: "Compose", title: "Announce Last Auto-Save",
            execute: () => AccessibilityHelper.Announce(this,
                string.IsNullOrEmpty(_vm.AutoSaveText) ? "Not auto-saved yet." : _vm.AutoSaveText + ".",
                category: AnnouncementCategory.Result)));
    }

    private void OpenAddressBook()
    {
        var vm = new AddressBookViewModel(_contactService, contactSync: null, accountService: _vm.AccountService, configService: _configService);
        vm.SetInsertActions(
            toAction:  c => ToBox.AddAddress(c.DisplayName ?? string.Empty, c.EmailAddress),
            ccAction:  c => CcBox.AddAddress(c.DisplayName ?? string.Empty, c.EmailAddress),
            bccAction: c => BccBox.AddAddress(c.DisplayName ?? string.Empty, c.EmailAddress));
        var win = new AddressBookWindow(vm) { Owner = DialogOwner };
        win.ShowDialog();
    }

    /// <summary>
    /// Adds an address token to the To field. Called by <c>MainWindow</c> when
    /// the address book is opened standalone and the user picks a contact or group.
    /// </summary>
    public void AddToAddress(string name, string email)  => ToBox.AddAddress(name, email);
    public void AddCcAddress(string name, string email)  => CcBox.AddAddress(name, email);
    public void AddBccAddress(string name, string email) => BccBox.AddAddress(name, email);

    private void RepeatSpellingAnnouncement()
    {
        _lastAnnouncedSpellingIndex = -1;
        AnnounceSpellingAtCurrentPosition();
    }

    private void ToggleSpellingAnnouncements()
    {
        var cfg = _configService.Load();
        cfg.AnnounceSpellingWhileNavigating = !cfg.AnnounceSpellingWhileNavigating;
        _configService.Save(cfg);
        var state = cfg.AnnounceSpellingWhileNavigating ? "on" : "off";
        AccessibilityHelper.Announce(this, $"Spelling announcements while navigating {state}.",
            interrupt: true, category: AnnouncementCategory.Result, force: true);
    }

    private void OpenCommandPalette()
    {
        var previousFocus = Keyboard.FocusedElement as IInputElement;
        var palette = new CommandPaletteWindow(_registry) { Owner = DialogOwner };
        palette.ShowDialog();
        (previousFocus ?? BodyBox).Focus();
    }

    private void OpenPreview()
    {
        if (_previewWindow != null)
        {
            _previewWindow.Close();
            return;
        }
        var fragment = _vm.GetBodyHtml();
        _previewWindow = new MarkdownPreviewWindow(_vm.Subject, fragment,
            _themeService?.BuildMessageCss(forceOnContent: false)) { Owner = DialogOwner };
        _previewWindow.Closed += (_, _) => { _previewWindow = null; FocusActiveEditor(); };
        _previewWindow.Show();
    }

    // ── Check Spelling (full dialog) ─────────────────────────────────────────

    private SpellCheckDialog? _spellCheckDialog;

    /// <summary>
    /// F7 / Tools → Check Spelling…: runs the full dialog-based spelling review.
    /// Body first (whichever editor the current mode uses), then the subject,
    /// then a completion confirmation. The dialog is modeless per the Modal
    /// Dialog Rules — it live-updates this window's editors while open.
    /// </summary>
    // True while this window's close is proceeding (or when the Spelling dialog
    // is being closed programmatically as part of it). The dialog's Closed
    // handler must not announce, show a MessageBox, or move focus on a window
    // that is tearing down.
    private bool _spellCheckDialogClosingSilently;

    private void CheckSpelling()
    {
        EnsureSpellCheckEnabled();

        // One session at a time: a second F7 returns to the open dialog.
        if (_spellCheckDialog != null)
        {
            _spellCheckDialog.Activate();
            return;
        }

        // Bound the body scan to the user's own text, stopping before the quoted/forwarded original
        // that Reply/Forward seeds below it (issue #228). Recomputed each session from the live
        // editor, so user edits above the quote don't invalidate it.
        ISpellCheckSource bodySource;
        if (_vm.CurrentMode == ComposeMode.Html)
        {
            var quoteStart = SpellScan.QuoteBoundaryPointer(RichBodyBox.Document);
            bodySource = new RichTextBoxSpellSource(RichBodyBox, "body", quoteStart);
        }
        else
        {
            var quoteIdx = SpellScan.QuoteBoundaryIndex(BodyBox.Text);
            bodySource = new TextBoxSpellSource(BodyBox, "body", quoteIdx >= 0 ? quoteIdx : null);
        }
        var sources = new List<ISpellCheckSource>
        {
            bodySource,
            new TextBoxSpellSource(SubjectBox, "subject"),
        };
        var vm = new SpellCheckDialogViewModel(sources, _customDictionary);
        var previousFocus = Keyboard.FocusedElement as IInputElement;

        // The session drives editor selection programmatically; keep the inline
        // navigating/formatting announcements quiet until it ends. The finally
        // restores them if the scan or dialog setup throws, so a spell-engine
        // failure cannot leave announcements suppressed for the window's lifetime.
        _suppressSpellingAnnouncement = true;
        _suppressFormattingAnnouncement = true;
        var sessionStarted = false;
        try
        {
            if (!vm.MoveNext())
            {
                FinishSpellCheckSession(vm, () => previousFocus?.Focus());
                return;
            }

            var dialog = new SpellCheckDialog(vm) { Owner = DialogOwner };
            _spellCheckDialog = dialog;
            dialog.Closed += (_, _) =>
            {
                _spellCheckDialog = null;
                if (_spellCheckDialogClosingSilently)
                    return;

                FinishSpellCheckSession(vm, () =>
                {
                    // The last word worked on is still selected in its editor;
                    // land focus there.
                    if (vm.LastPresentedSourceName == "subject")
                        SubjectBox.Focus();
                    else
                        FocusActiveEditor();
                });
            };
            dialog.Show();
            sessionStarted = true;
        }
        finally
        {
            if (!sessionStarted)
            {
                _spellCheckDialog = null;
                _suppressSpellingAnnouncement = false;
                _suppressFormattingAnnouncement = false;
            }
        }
    }

    /// <summary>
    /// Common teardown for a spelling session: restore the suppressed inline
    /// announcements, clear stale inline spelling offsets, report the outcome
    /// (completed or canceled — corrections already applied are ordinary editor
    /// edits and are kept either way), then restore focus.
    /// </summary>
    private void FinishSpellCheckSession(SpellCheckDialogViewModel vm, Action restoreFocus)
    {
        _suppressSpellingAnnouncement = false;
        _suppressFormattingAnnouncement = false;
        ClearSpellingContext();

        if (vm.IsCompleted)
        {
            AccessibilityHelper.Announce(this, vm.CompletionAnnouncement,
                category: AnnouncementCategory.Result);
            MessageBox.Show(DialogOwner, vm.CompletionText, "Spelling",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            AccessibilityHelper.Announce(this, vm.CancelAnnouncement,
                category: AnnouncementCategory.Result);
        }

        restoreFocus();
    }

    /// <summary>
    /// Closes an open Spelling dialog without its usual completion/cancel UI.
    /// Used when the compose window itself is closing: announcing, popping a
    /// MessageBox, or moving focus on a tearing-down window is wrong (and the
    /// WPF owned-window auto-close would do exactly that via the Closed handler).
    /// </summary>
    private void CloseSpellCheckDialogSilently()
    {
        if (_spellCheckDialog == null) return;
        _spellCheckDialogClosingSilently = true;
        try { _spellCheckDialog.Close(); }
        finally { _spellCheckDialogClosingSilently = false; }
        _suppressSpellingAnnouncement = false;
        _suppressFormattingAnnouncement = false;
    }

    private void NavigateSpellingError(bool forward)
    {
        EnsureSpellCheckEnabled();
        if (_vm.CurrentMode == ComposeMode.Html)
        {
            NavigateSpellingErrorInRichBox(forward);
            return;
        }

        var text = BodyBox.Text;
        if (string.IsNullOrEmpty(text)) return;

        int foundIndex = SpellScan.FindErrorIndex(BodyBox, BodyBox.CaretIndex, forward);

        if (foundIndex >= 0)
        {
            var (wordStart, wordEnd) = SpellScan.ExpandWord(text, foundIndex);

            BodyBox.SelectionStart = wordStart;
            BodyBox.SelectionLength = wordEnd - wordStart;
            BodyBox.Focus();

            _lastAnnouncedSpellingIndex = wordStart;

            var word = text.Substring(wordStart, wordEnd - wordStart);
            var suggestions = BodyBox.GetSpellingError(foundIndex)
                ?.Suggestions.Take(3).ToList() ?? new List<string>();

            _currentSpellingWordStart = wordStart;
            _currentSpellingWordEnd = wordEnd;
            _currentSpellingSuggestions = suggestions;

            AccessibilityHelper.Announce(this, BuildSpellingAnnouncement(word, suggestions),
                category: AnnouncementCategory.Result);
        }
        else
        {
            ClearSpellingContext();
            AccessibilityHelper.Announce(this, "No misspellings found.",
                category: AnnouncementCategory.Result);
        }
    }

    private void NavigateSpellingErrorInRichBox(bool forward)
    {
        if (SpellScan.FindErrorRange(RichBodyBox, forward) is ({ } errorPos, { } wordRange))
        {
            RichBodyBox.Selection.Select(wordRange.Start, wordRange.End);
            RichBodyBox.Focus();

            var error = RichBodyBox.GetSpellingError(errorPos);
            var suggestions = error?.Suggestions.Take(3).ToList() ?? new List<string>();
            _currentSpellingSuggestions = suggestions;
            _richSpellingWordStart = wordRange.Start;
            _richSpellingWordEnd   = wordRange.End;

            AccessibilityHelper.Announce(this, BuildSpellingAnnouncement(wordRange.Text, suggestions),
                category: AnnouncementCategory.Result);
        }
        else
        {
            ClearSpellingContext();
            AccessibilityHelper.Announce(this, "No misspellings found.", category: AnnouncementCategory.Result);
        }
    }

    // ── Rich compose: modes, formatting, preview ─────────────────────────────
    //
    // Three editing modes share the body area. Plain Text and Markdown use
    // BodyBox (TextBox); HTML mode uses RichBodyBox — a native RichTextBox, so
    // screen readers stay in their normal edit cursor (no embedded browser, no
    // virtual cursor). Conversions run through the ViewModel; this code-behind
    // only swaps visibility, serializes the FlowDocument, and announces state.

    private bool _suppressRichTextChanged;
    private bool _syncingModeSelector;

    private void SendOptionsButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private async Task CaptureDurableHtmlAsync()
    {
        if (_vm.CurrentMode != ComposeMode.Html) return;
        if (!_htmlEditorReady || HtmlBodyEditor.CoreWebView2 == null)
            throw new InvalidOperationException("The HTML editor is not ready. Please try again in a moment.");
        var id = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _htmlCaptureRequests.Add(id, completion);
        try
        {
            await HtmlBodyEditor.CoreWebView2.ExecuteScriptAsync($"window.quickmailCaptureSnapshot({JsonSerializer.Serialize(id)})");
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { _htmlCaptureRequests.Remove(id); }
    }

    private void WireRichCompose()
    {
        _vm.EmbeddedImages = new EmbeddedImageStore(TranslationProfile);
        _vm.PrepareRichBodyAsync = CaptureDurableHtmlAsync;
        _vm.RichBodyProvider = () => _vm.CurrentMode == ComposeMode.Html
            ? _htmlSnapshot
            : RichTextDocumentConverter.Snapshot(RichBodyBox.Document);

        // The editor keeps its original FlowDocument for the window's lifetime.
        // Replacing RichTextBox.Document breaks UIA: the automation peer stays
        // bound to the first document's text container, so screen readers would
        // permanently read the stale (empty) document. All loads mutate Blocks
        // in place via LoadInto instead.
        RichBodyBox.Document.FontFamily = new FontFamily("Segoe UI");
        RichBodyBox.Document.FontSize = 13;
        RichBodyBox.Document.PagePadding = new Thickness(4);

        _vm.LoadHtmlIntoEditorRequested += html => _ = LoadHtmlIntoWebEditorAsync(html);
        _vm.ReplaceHtmlSignatureRequested += html => _ = ReplaceHtmlSignatureAsync(html);

        _vm.InsertTextIntoEditorRequested += text =>
        {
            if (_vm.CurrentMode == ComposeMode.Html)
            {
                _ = ExecuteHtmlEditorCommandAsync("insertText", text);
                return;
            }
            RichBodyBox.Selection.Select(RichBodyBox.CaretPosition, RichBodyBox.CaretPosition);
            RichBodyBox.Selection.Text = text;
            RichBodyBox.Selection.Select(RichBodyBox.Selection.End, RichBodyBox.Selection.End);
        };

        // Compose is modeless and can stay open across a theme switch. The rich
        // editor reads theme brushes (blockquote foreground, table borders, code
        // font) once at build time, so those go stale on a switch — rebuild from
        // the document's own HTML with fresh tokens. Paired unsubscribe in Closed.
        if (_themeService != null)
        {
            _themeService.ThemeChanged += OnThemeChangedRefreshRichBody;
            Closed += (_, _) => _themeService.ThemeChanged -= OnThemeChangedRefreshRichBody;
        }

        SyncModeSelector();
    }

    private async Task InitializeHtmlEditorAsync()
    {
        try
        {
            var environmentLanguage = EffectiveWebViewLanguage(_vm.SpellLanguage);
            var userDataFolder = Path.Combine(TranslationProfile.ProfileDir, "WebView2", "Compose", environmentLanguage);
            var options = new CoreWebView2EnvironmentOptions
            {
                Language = environmentLanguage,
                AdditionalBrowserArguments = $"--lang={environmentLanguage}",
            };
            var environment = await CoreWebView2Environment.CreateAsync(null, userDataFolder, options);
            await HtmlBodyEditor.EnsureCoreWebView2Async(environment);
            // Register before navigation so this listener precedes HugeRTE in both the host page
            // and the editable iframe.  AddScriptToExecuteOnDocumentCreatedAsync applies to future
            // child-frame documents as well as the top-level page.
            await HtmlBodyEditor.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                EarlyAttachmentDropBridgeScript);
            _htmlEnvironmentLanguage = environmentLanguage;
            var assetFolder = Path.Combine(AppContext.BaseDirectory, "Assets", "HugeRte");
            HtmlBodyEditor.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "quickmail.local", assetFolder, CoreWebView2HostResourceAccessKind.DenyCors);
            // editor.html is the bridge between HugeRTE and ComposeViewModel (file drop, content
            // snapshots, spelling, translation, and grammar).  Serve that one page from the EXE,
            // even though HugeRTE's library files remain loose assets.  Users commonly update a
            // portable installation by copying only EudoraQM.exe; allowing an old editor.html to
            // survive beside the new EXE silently restores HugeRTE's native "unsupported file"
            // blocker for PDF/Office/ZIP drops.
            HtmlBodyEditor.CoreWebView2.AddWebResourceRequestedFilter(
                "https://quickmail.local/editor.html*", CoreWebView2WebResourceContext.Document);
            HtmlBodyEditor.CoreWebView2.WebResourceRequested += (_, args) =>
            {
                if (!args.Request.Uri.StartsWith(
                        "https://quickmail.local/editor.html", StringComparison.OrdinalIgnoreCase))
                    return;

                var bridge = OpenBundledHtmlEditorBridge();
                args.Response = environment.CreateWebResourceResponse(
                    bridge,
                    200,
                    "OK",
                    "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
            };
            HtmlBodyEditor.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
            HtmlBodyEditor.CoreWebView2.Settings.AreDevToolsEnabled = false;
            HtmlBodyEditor.CoreWebView2.Settings.IsStatusBarEnabled = false;
            HtmlBodyEditor.CoreWebView2.NavigationStarting += (_, args) =>
            {
                if (!args.Uri.StartsWith("https://quickmail.local/", StringComparison.OrdinalIgnoreCase)
                    && !args.Uri.StartsWith("about:blank", StringComparison.OrdinalIgnoreCase))
                {
                    args.Cancel = true;
                    Helpers.ExternalUriPolicy.TryOpenExternal(args.Uri);
                }
            };
            HtmlBodyEditor.CoreWebView2.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                Helpers.ExternalUriPolicy.TryOpenExternal(args.Uri);
            };
            HtmlBodyEditor.CoreWebView2.WebMessageReceived += async (_, args) =>
            {
                string? captureRequest = null;
                try
                {
                    using var json = JsonDocument.Parse(args.TryGetWebMessageAsString());
                    var root = json.RootElement;
                    if (root.TryGetProperty("requestId", out var requestId) && requestId.ValueKind == JsonValueKind.String)
                        captureRequest = requestId.GetString();
                    if (root.TryGetProperty("type", out var messageType))
                    {
                        switch (messageType.GetString())
                        {
                            case "snapshot-error":
                                throw new InvalidOperationException(root.GetProperty("message").GetString());
                            case "catalan-spell":
                                var words = root.GetProperty("words").EnumerateArray()
                                    .Select(value => value.GetString() ?? string.Empty).ToArray();
                                var errors = await Task.Run(() => _catalanSpellCheck.FindMisspellings(words));
                                if (HtmlBodyEditor.CoreWebView2 is not null)
                                    await HtmlBodyEditor.CoreWebView2.ExecuteScriptAsync(
                                        $"window.quickmailApplyCatalanProofing({JsonSerializer.Serialize(errors)})");
                                return;
                            case "add-dictionary":
                                if (_customDictionary?.AddWord(root.GetProperty("word").GetString() ?? string.Empty) == true
                                    && HtmlBodyEditor.CoreWebView2 is not null)
                                    await HtmlBodyEditor.CoreWebView2.ExecuteScriptAsync("window.quickmailSetLanguage('ca-ES')");
                                return;
                            case "translate-selection":
                                await TranslateHtmlContextSelectionAsync(
                                    root.GetProperty("text").GetString() ?? string.Empty,
                                    root.GetProperty("target").GetString() ?? string.Empty);
                                return;
                            case "grammar-check":
                                await CheckHtmlContextGrammarAsync(
                                    root.GetProperty("text").GetString() ?? string.Empty);
                                return;
                            case "proofread-request":
                                await ReviewTextAsync();
                                return;
                            case "attachment-drop":
                                var fileName = root.GetProperty("name").GetString() ?? "attachment";
                                var contentBase64 = root.GetProperty("contentBase64").GetString() ?? string.Empty;
                                var content = Convert.FromBase64String(contentBase64);
                                var contentType = root.TryGetProperty("contentType", out var contentTypeElement)
                                    ? contentTypeElement.GetString()
                                    : null;
                                _vm.AddAttachmentFromContent(fileName, content, contentType);
                                _vm.StatusText = $"Attached {AttachmentSafety.SanitizeFileName(Path.GetFileName(fileName))}.";
                                AccessibilityHelper.Announce(this, "1 file attached",
                                    category: AnnouncementCategory.Result);
                                return;
                            case "attachment-drop-error":
                                _vm.StatusText = root.TryGetProperty("message", out var dropError)
                                    ? dropError.GetString() ?? "Could not attach the dropped file."
                                    : "Could not attach the dropped file.";
                                AccessibilityHelper.Announce(this, _vm.StatusText,
                                    interrupt: true, category: AnnouncementCategory.Result);
                                return;
                        }
                    }
                    var revision = root.TryGetProperty("revision", out var version) ? version.GetInt64() : 0;
                    if (revision >= _htmlSnapshotRevision)
                    {
                        var html = _vm.PersistEmbeddedHtml(root.GetProperty("html").GetString() ?? string.Empty);
                        var plain = root.GetProperty("plain").GetString() ?? string.Empty;
                        var changed = _htmlSnapshot.Html != html;
                        _htmlSnapshot = new RichBodySnapshot(html, plain, plain);
                        _htmlSnapshotRevision = revision;
                        if (changed) _vm.MarkBodyDirty();
                        TryAutoDetectLanguage(plain);
                    }
                    if (captureRequest != null && _htmlCaptureRequests.TryGetValue(captureRequest, out var captured))
                        captured.TrySetResult();
                }
                catch (Exception ex)
                {
                    LogService.Log("Compose HTML editor message failed", ex);
                    _vm.StatusText = "Could not preserve embedded image: " + ex.Message;
                    if (captureRequest != null && _htmlCaptureRequests.TryGetValue(captureRequest, out var captured))
                        captured.TrySetException(ex);
                }
            };
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            HtmlBodyEditor.CoreWebView2.NavigationCompleted += (_, args) =>
            {
                if (args.IsSuccess) ready.TrySetResult();
                else ready.TrySetException(new InvalidOperationException(
                    $"HugeRTE host navigation failed: {args.WebErrorStatus}"));
            };
            // Cache is disabled on the embedded bridge response, but retain a versioned URL to
            // invalidate any response left by an older QuickMail build/profile.
            var editorAssetVersion = typeof(ComposeWindow).Assembly.GetName().Version?.ToString()
                ?? "current";
            _htmlSnapshotRevision = 0;
            HtmlBodyEditor.CoreWebView2.Navigate(
                $"https://quickmail.local/editor.html?v={editorAssetVersion}");
            await ready.Task;
            _htmlEditorReady = true;
            if (_pendingHtml is not null)
            {
                var pending = _pendingHtml;
                _pendingHtml = null;
                await LoadHtmlIntoWebEditorAsync(pending);
            }
            else
            {
                // New messages already enter HTML mode before the Window is shown, so
                // there is no Plain Text -> HTML mode transition to raise the VM's load
                // event. Explicitly bootstrap HugeRTE instead of leaving its narrow raw
                // <textarea> visible (which also bypasses our context menu and content events).
                await LoadHtmlIntoWebEditorAsync(
                    "<!doctype html><html><head><meta charset=\"utf-8\"></head><body><p><br></p></body></html>");
            }
            await HtmlBodyEditor.CoreWebView2.ExecuteScriptAsync(
                $"window.quickmailSetLanguage({JsonSerializer.Serialize(_vm.SpellLanguage)})");
        }
        catch (Exception ex)
        {
            LogService.Log("Compose HTML editor initialization failed", ex);
        }
    }

    internal static Stream OpenBundledHtmlEditorBridge()
    {
        return typeof(ComposeWindow).Assembly.GetManifestResourceStream(HtmlEditorBridgeResourceName)
            ?? throw new InvalidOperationException(
                $"Embedded HTML editor bridge '{HtmlEditorBridgeResourceName}' was not found.");
    }

    private async Task InitializeEditorOnLoadedAsync()
    {
        _announcedSenderAccountId = _vm.SenderAccount?.Id;
        await InitializeHtmlEditorAsync();
        ApplyDefaultComposeMode();
        if (string.IsNullOrWhiteSpace(_vm.To))
        {
            if (_vm.ComposeKind == ComposeKind.Forward && _vm.CurrentMode != ComposeMode.Html)
                BodyBox.CaretIndex = 0;
            ToBox.FocusInput();
        }
        else
        {
            FocusActiveEditor();
            if (_vm.CurrentMode != ComposeMode.Html) BodyBox.CaretIndex = 0;
        }
    }

    public FrameworkElement DetachForDockedHost(Window owner)
    {
        _isDocked = true;
        _dockedOwner = owner;
        var root = (FrameworkElement)Content;
        Content = null;
        // Once detached from this Window the root would otherwise inherit MainWindow's
        // MainViewModel through the ContentControl. That makes compose bindings resolve against
        // the mail list (empty From picker, main status in the editor, no HTML initialization).
        root.DataContext = _vm;
        while (InputBindings.Count > 0)
        {
            var binding = InputBindings[0];
            InputBindings.RemoveAt(0);
            root.InputBindings.Add(binding);
        }
        while (CommandBindings.Count > 0)
        {
            var binding = CommandBindings[0];
            CommandBindings.RemoveAt(0);
            root.CommandBindings.Add(binding);
        }
        root.PreviewKeyDown += Window_PreviewKeyDown;
        root.PreviewKeyUp += Window_PreviewKeyUp;
        root.Loaded += async (_, _) => await InitializeEditorOnLoadedAsync();
        return root;
    }

    public async Task<bool> TryCloseDockedAsync()
    {
        _vm.CancelAutoSave();
        _previewWindow?.Close();
        CloseSpellCheckDialogSilently();
        if (!_vm.IsSent && _vm.IsDirty)
        {
            var decision = ConfirmSaveOnClose is null ? false : await ConfirmSaveOnClose();
            if (decision is null) return false;
            if (decision == true)
            {
                await _vm.SaveDraftCommand.ExecuteAsync(null);
                if (_vm.StatusText.Contains("failed", StringComparison.OrdinalIgnoreCase)) return false;
            }
        }
        DisposeDockedHost();
        return true;
    }

    private void DisposeDockedHost()
    {
        if (_dockedDisposed) return;
        _dockedDisposed = true;
        OnClosed(EventArgs.Empty);
    }

    public void ForceDisposeDockedHost() => DisposeDockedHost();

    public bool IsEditingDraft(Guid accountId, string folderName, string messageId) =>
        _vm.IsEditingDraft(accountId, folderName, messageId);

    public void DiscardDeletedDraft()
    {
        _vm.CancelAutoSave();
        if (_isDocked)
        {
            DisposeDockedHost();
            return;
        }

        Closing -= OnWindowClosing;
        Close();
    }

    private static string EffectiveWebViewLanguage(string? language) => language switch
    {
        "es-ES" => "es-ES",
        "ca-ES" => "ca-ES",
        "en-US" => "en-US",
        _ => System.Globalization.CultureInfo.CurrentUICulture.Name,
    };

    private async Task RecreateHtmlEditorForLanguageAsync(string language)
    {
        var effective = EffectiveWebViewLanguage(language);
        if (_htmlEditorRecreating || string.Equals(effective, _htmlEnvironmentLanguage, StringComparison.OrdinalIgnoreCase))
            return;

        _htmlEditorRecreating = true;
        try
        {
            var snapshot = _htmlSnapshot.Html;
            string? savedSelection = null;
            if (_htmlEditorReady && HtmlBodyEditor.CoreWebView2 is not null)
                savedSelection = await HtmlBodyEditor.CoreWebView2.ExecuteScriptAsync(
                    "window.quickmailCaptureTextSelection()");
            if (HtmlBodyEditor.Parent is not Grid host) return;
            var row = Grid.GetRow(HtmlBodyEditor);
            var column = Grid.GetColumn(HtmlBodyEditor);
            var visibility = HtmlBodyEditor.Visibility;
            var old = HtmlBodyEditor;
            var replacement = new Microsoft.Web.WebView2.Wpf.WebView2
            {
                Visibility = visibility,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            Grid.SetRow(replacement, row); Grid.SetColumn(replacement, column);
            var index = host.Children.IndexOf(old);
            host.Children.RemoveAt(index); host.Children.Insert(index, replacement);
            HtmlBodyEditor = replacement;
            _htmlEditorReady = false;
            _pendingHtml = string.IsNullOrWhiteSpace(snapshot) ? null : snapshot;
            old.Dispose();
            await InitializeHtmlEditorAsync();
            if (_htmlEditorReady && HtmlBodyEditor.CoreWebView2 is not null
                && !string.IsNullOrWhiteSpace(savedSelection) && savedSelection != "null")
                await HtmlBodyEditor.CoreWebView2.ExecuteScriptAsync(
                    $"window.quickmailRestoreTextSelection({savedSelection})");
        }
        finally { _htmlEditorRecreating = false; }
    }

    private async Task LoadHtmlIntoWebEditorAsync(string html)
    {
        if (!_htmlEditorReady || HtmlBodyEditor.CoreWebView2 is null)
        {
            _pendingHtml = html;
            return;
        }
        var detail = new MailMessageDetail { HtmlBody = html, Attachments = _vm.InlineImages.ToList() };
        var document = await Task.Run(() =>
            MessageBodyHtmlBuilder.BuildMessageHtml(detail, null, false, _themeService));
        _htmlSnapshot = new RichBodySnapshot(document, string.Empty,
            MessageBodyHtmlBuilder.HtmlToText(document));
        var base64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(document));
        await HtmlBodyEditor.CoreWebView2.ExecuteScriptAsync(
            $"window.quickmailLoad({JsonSerializer.Serialize(base64)})");
    }

    private async Task ReplaceHtmlSignatureAsync(string? signatureHtml)
    {
        if (!_htmlEditorReady || HtmlBodyEditor.CoreWebView2 is null) return;
        var base64 = signatureHtml is null
            ? null
            : Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(signatureHtml));
        await HtmlBodyEditor.CoreWebView2.ExecuteScriptAsync(
            $"window.quickmailReplaceSignature({JsonSerializer.Serialize(base64)})");
    }

    /// <summary>
    /// Applies the initial editing mode after the View's event handlers are wired:
    /// drafts restore their saved mode; templates stay plain text; new composes use the configured default.
    /// </summary>
    private void ApplyDefaultComposeMode()
    {
        var targetMode = ResolveInitialComposeMode();
        if (targetMode == ComposeMode.PlainText) return;
        if (targetMode == ComposeMode.Html && _vm.CurrentMode == ComposeMode.Html)
        {
            _vm.LoadSeededHtmlBody();
            return;
        }
        _vm.SetMode(targetMode);
    }

    private ComposeMode ResolveInitialComposeMode()
    {
        if (_vm.ComposeKind == ComposeKind.NewMessage)
            return ComposeMode.Html;
        if (_vm.ComposeKind is ComposeKind.EditDraft or ComposeKind.NewDraft or ComposeKind.EditScheduled
            or ComposeKind.EditStoredMessage
            || (_vm.ComposeKind is ComposeKind.Reply or ComposeKind.ReplyAll or ComposeKind.Forward
                && _vm.SeededMode == ComposeMode.Html))
            return _vm.SeededMode; // restore saved mode or preserve rich reply/forward content
        if (_vm.ComposeKind is ComposeKind.EditTemplate)
            return ComposeMode.PlainText;
        return _configService.Load().DefaultComposeMode;
    }

    /// <summary>
    /// Rebuilds the rich editor's document from its own HTML so theme-dependent
    /// brushes (blockquote foreground, table borders, code font) pick up the new
    /// theme. Runs off ThemeChanged; not a user edit, so the draft stays clean and
    /// the caret is restored by offset. Same content ⇒ identical structure, so the
    /// offset round-trips.
    /// </summary>
    private void OnThemeChangedRefreshRichBody(object? sender, EventArgs e)
    {
        if (RichBodyBox.Document.Blocks.Count == 0) return;

        var html = RichTextDocumentConverter.ToHtml(RichBodyBox.Document);
        var caretOffset = RichBodyBox.Document.ContentStart.GetOffsetToPosition(RichBodyBox.CaretPosition);

        _suppressRichTextChanged = true;
        _suppressFormattingAnnouncement = true;
        _lastAnnouncedBlockType = null;
        try
        {
            RichTextDocumentConverter.LoadInto(RichBodyBox, html);
        }
        finally
        {
            _suppressRichTextChanged = false;
            _suppressFormattingAnnouncement = false;
        }

        RichBodyBox.CaretPosition =
            RichBodyBox.Document.ContentStart.GetPositionAtOffset(caretOffset) ?? RichBodyBox.Document.ContentEnd;
    }

    private void RichBodyBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_suppressRichTextChanged)
            _vm.MarkBodyDirty();
    }

    private void FocusActiveEditor()
    {
        if (_vm.CurrentMode == ComposeMode.Html)
            HtmlBodyEditor.Focus();
        else
            BodyBox.Focus();
    }

    private void SubjectBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Tab || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        if (NotesBox.IsEnabled) NotesBox.Focus();
        else FocusActiveEditor();
    }

    /// <summary>Reacts to a mode change: swaps editors, toolbar, fonts, and announces.</summary>
    private void ApplyComposeMode()
    {
        var mode = _vm.CurrentMode;
        var bodyHadFocus = BodyBox.IsKeyboardFocusWithin || RichBodyBox.IsKeyboardFocusWithin
                           || HtmlBodyEditor.IsKeyboardFocusWithin;
        _suppressFormattingAnnouncement = true;
        _lastAnnouncedBlockType = null;

        // HugeRTE owns the HTML toolbar inside WebView2. The WPF toolbar remains
        // available to the legacy converter but must not duplicate the active editor UI.
        FormattingToolbarTray.Visibility = Visibility.Collapsed;
        RichBodyBox.Visibility           = Visibility.Collapsed;
        HtmlBodyEditor.Visibility        = mode == ComposeMode.Html ? Visibility.Visible : Visibility.Collapsed;
        BodyBox.Visibility               = mode == ComposeMode.Html ? Visibility.Collapsed : Visibility.Visible;
        ReviewTextButton.Visibility      = mode == ComposeMode.Html ? Visibility.Collapsed : Visibility.Visible;
        BodyBox.FontFamily = mode == ComposeMode.Markdown ? new FontFamily("Consolas") : new FontFamily("Segoe UI");

        SyncModeSelector();
        if (bodyHadFocus)
            FocusActiveEditor();

        var name = mode switch
        {
            ComposeMode.Markdown => "Markdown",
            ComposeMode.Html     => "HTML",
            _                    => "Plain Text",
        };
        AccessibilityHelper.Announce(this, $"Switched to {name} mode.", category: AnnouncementCategory.Result);
        _suppressFormattingAnnouncement = false;
    }

    private void SyncModeSelector()
    {
        _syncingModeSelector = true;
        ModeSelector.SelectedIndex = _vm.CurrentMode switch
        {
            ComposeMode.Markdown => 1,
            ComposeMode.Html     => 2,
            _                    => 0,
        };
        _syncingModeSelector = false;

        // Radio-style check marks on the View menu's mode items.
        MenuModePlain.IsChecked    = _vm.CurrentMode == ComposeMode.PlainText;
        MenuModeMarkdown.IsChecked = _vm.CurrentMode == ComposeMode.Markdown;
        MenuModeHtml.IsChecked     = _vm.CurrentMode == ComposeMode.Html;
    }

    // ── Menu bar handlers (same dispatch as the equivalent shortcuts) ─────────

    private void MenuSend_Click(object sender, RoutedEventArgs e)
    {
        CommitAllAddressInputs();
        _vm.SendCommand.Execute(null);
    }

    private void MenuModePlain_Click(object sender, RoutedEventArgs e)    => _vm.SetMode(ComposeMode.PlainText);
    private void MenuModeMarkdown_Click(object sender, RoutedEventArgs e) => _vm.SetMode(ComposeMode.Markdown);
    private void MenuModeHtml_Click(object sender, RoutedEventArgs e)     => _vm.SetMode(ComposeMode.Html);

    /// <summary>
    /// WPF skips disabled menu items during arrow navigation, so when every
    /// Format item is grayed (Plain Text mode) an opened Format menu would be
    /// silent dead air. Announce why the items are unavailable instead.
    /// </summary>
    private void FormatMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (_vm.CurrentMode == ComposeMode.PlainText)
            AccessibilityHelper.Announce(this,
                "Formatting commands require Markdown or HTML mode.",
                category: AnnouncementCategory.Hint);
    }

    private void MenuCheckSpelling_Click(object sender, RoutedEventArgs e)   => CheckSpelling();
    private void MenuNextMisspelling_Click(object sender, RoutedEventArgs e) => NavigateSpellingError(forward: true);
    private void MenuPrevMisspelling_Click(object sender, RoutedEventArgs e) => NavigateSpellingError(forward: false);
    private void MenuAnnounceFormatting_Click(object sender, RoutedEventArgs e) => AnnounceFormattingState();
    private void MenuShowFormatting_Click(object sender, RoutedEventArgs e)     => ShowFormatting();
    private void MenuAddressBook_Click(object sender, RoutedEventArgs e)     => OpenAddressBook();
    private void MenuCheckAddresses_Click(object sender, RoutedEventArgs e)  => CheckAddresses();
    private void MenuToggleSpelling_Click(object sender, RoutedEventArgs e)  => ToggleSpellingAnnouncements();
    private void MenuCommandPalette_Click(object sender, RoutedEventArgs e)  => OpenCommandPalette();
    private void MenuOpenPreview_Click(object sender, RoutedEventArgs e) => OpenPreview();

    private async void SpellLanguageSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var automaticallyDetected = _applyingDetectedLanguage;
        if (!automaticallyDetected)
        {
            _detectedLanguagePendingReload = null;
            _detectedLanguageReloadTimer?.Stop();
        }
        if (SpellLanguageSelector.SelectedValue is not string language) language = string.Empty;
        if (SpellLanguageSelector.IsKeyboardFocusWithin && string.IsNullOrEmpty(language))
            _languageDetectionAttempted = true;
        var enabled = !string.IsNullOrEmpty(language);
        var xmlLanguage = XmlLanguage.GetLanguage(enabled ? language : "en-US");
        foreach (var editor in new TextBoxBase[] { SubjectBox, BodyBox, RichBodyBox })
        {
            // WPF caches the active proofing engine. Merely changing Language leaves
            // the first dictionary alive; disabling and re-enabling forces a reload.
            SpellCheck.SetIsEnabled(editor, false);
            editor.Language = xmlLanguage;
            if (enabled) SpellCheck.SetIsEnabled(editor, true);
        }
        _spellCheckEnabled = enabled;
        if (enabled) RegisterCustomDictionary();

        if (_htmlEditorReady && HtmlBodyEditor.CoreWebView2 is not null)
        {
            if (!automaticallyDetected && enabled && !string.Equals(EffectiveWebViewLanguage(language), _htmlEnvironmentLanguage,
                    StringComparison.OrdinalIgnoreCase))
            {
                await RecreateHtmlEditorForLanguageAsync(language);
                return;
            }
            await HtmlBodyEditor.CoreWebView2.ExecuteScriptAsync(
                $"window.quickmailSetLanguage({JsonSerializer.Serialize(language)})");
        }
    }

    private void BodyBox_TextChanged(object sender, TextChangedEventArgs e) => TryAutoDetectLanguage(BodyBox.Text);

    private void TryAutoDetectLanguage(string text)
    {
        if (_detectedLanguagePendingReload is not null)
        {
            ScheduleDetectedLanguageReload(_detectedLanguagePendingReload);
            return;
        }
        if (_languageDetectionAttempted || _vm.ComposeKind != ComposeKind.NewMessage
            || !string.IsNullOrEmpty(_vm.SpellLanguage)) return;
        var words = System.Text.RegularExpressions.Regex.Matches(text.ToLowerInvariant(), @"[\p{L}']+")
            .Select(m => m.Value).Take(40).ToArray();
        if (words.Length < 5) return;
        var detected = DetectComposeLanguage(words);
        if (detected is null) return;
        _languageDetectionAttempted = true; // freeze after the first confident result
        _applyingDetectedLanguage = true;
        try { _vm.SpellLanguage = detected; }
        finally { _applyingDetectedLanguage = false; }
        ScheduleDetectedLanguageReload(detected);
        AccessibilityHelper.Announce(this, $"Language detected: {LanguageDisplayName(detected)}.",
            category: AnnouncementCategory.Result);
    }

    private void ScheduleDetectedLanguageReload(string language)
    {
        _detectedLanguagePendingReload = language;
        if (_detectedLanguageReloadTimer is null)
        {
            _detectedLanguageReloadTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(900),
            };
            _detectedLanguageReloadTimer.Tick += async (_, _) =>
            {
                _detectedLanguageReloadTimer.Stop();
                var pending = _detectedLanguagePendingReload;
                _detectedLanguagePendingReload = null;
                if (pending is null || !_htmlEditorReady || HtmlBodyEditor.CoreWebView2 is null) return;
                if (!string.Equals(EffectiveWebViewLanguage(pending), _htmlEnvironmentLanguage,
                        StringComparison.OrdinalIgnoreCase))
                    await RecreateHtmlEditorForLanguageAsync(pending);
            };
        }
        _detectedLanguageReloadTimer.Stop();
        _detectedLanguageReloadTimer.Start();
    }

    internal static string? DetectComposeLanguage(IEnumerable<string> words)
    {
        var sets = new Dictionary<string, HashSet<string>>
        {
            ["es-ES"] = new(StringComparer.OrdinalIgnoreCase) { "el","la","los","las","de","que","y","en","un","una","para","por","con","como","pero","gracias","hola","este","esta","esto","es","del","al","correo","mensaje","envío","buenos","días","hemos","tiene","no","se","lo","le","te","su","más","vamos","hacer","prueba","quiero","puedo","ser","está","son","muy","también" },
            ["ca-ES"] = new(StringComparer.OrdinalIgnoreCase) { "el","la","els","les","de","que","i","en","un","una","per","amb","com","però","gràcies","hola","aquest","aquesta","això","és","del","al","correu","missatge","bon","dia","hem","hi","ho","li","et","seu","més","anem","fer","prova","vull","puc","ser","està","són","molt","també","aquí","avui","aquesta","aquestes","nostre","nostra" },
            ["en-US"] = new(StringComparer.OrdinalIgnoreCase) { "the","a","an","of","that","and","in","to","for","with","as","but","thanks","hello","this","is","are","we","you","message","email","send","sending","good","morning","have","has","not","it","on","at","from","my","your","will","can","would","should","please","test","want","very","also" },
        };
        var distinctive = new Dictionary<string, HashSet<string>>
        {
            ["es-ES"] = new(StringComparer.OrdinalIgnoreCase) { "los","las","y","para","pero","gracias","este","esta","esto","correo","mensaje","envío","buenos","días","hemos","vamos","hacer","prueba","quiero","también" },
            ["ca-ES"] = new(StringComparer.OrdinalIgnoreCase) { "els","les","i","per","amb","però","gràcies","aquest","aquesta","això","és","correu","missatge","hem","anem","fer","prova","vull","també","són" },
            ["en-US"] = new(StringComparer.OrdinalIgnoreCase) { "the","and","that","with","but","thanks","this","email","sending","we","you","have","from","your","will","would","should","please" },
        };
        var list = words.ToArray();
        // Distinctive words count twice. This prevents shared short words such as
        // "a" and "una" from outweighing clear evidence such as "anem" and "fer".
        var ordered = sets.Select(k => new
            {
                Language = k.Key,
                Score = list.Count(k.Value.Contains) + list.Count(distinctive[k.Key].Contains),
            })
            .OrderByDescending(x => x.Score).ToArray();
        return ordered[0].Score >= 3 && ordered[0].Score >= ordered[1].Score + 2 ? ordered[0].Language : null;
    }

    private static string LanguageDisplayName(string language) => language switch
    { "es-ES" => "Spanish", "ca-ES" => "Catalan", "en-US" => "English", _ => language };

    private void ModeSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingModeSelector) return;
        var requested = ModeSelector.SelectedIndex switch
        {
            1 => ComposeMode.Markdown,
            2 => ComposeMode.Html,
            _ => ComposeMode.PlainText,
        };
        if (requested == _vm.CurrentMode) return;
        if (!_vm.SetMode(requested))
            SyncModeSelector();   // user declined the confirmation — revert the selector
    }

    private void RegisterRichComposeCommands()
    {
        // Formatting works in both rich modes: HTML applies real formatting,
        // Markdown inserts the equivalent syntax.
        bool InRichMode() => _vm.CurrentMode != ComposeMode.PlainText;

        _registry.Register(new CommandDefinition(
            id: "compose.setModePlain", category: "Compose", title: "Switch to Plain Text Mode",
            execute: () => _vm.SetMode(ComposeMode.PlainText),
            defaultKey: Key.D1, defaultModifiers: ModifierKeys.Control | ModifierKeys.Shift));

        _registry.Register(new CommandDefinition(
            id: "compose.setModeMarkdown", category: "Compose", title: "Switch to Markdown Mode",
            execute: () => _vm.SetMode(ComposeMode.Markdown),
            defaultKey: Key.D2, defaultModifiers: ModifierKeys.Control | ModifierKeys.Shift));

        _registry.Register(new CommandDefinition(
            id: "compose.setModeHtml", category: "Compose", title: "Switch to HTML Mode",
            execute: () => _vm.SetMode(ComposeMode.Html),
            defaultKey: Key.D3, defaultModifiers: ModifierKeys.Control | ModifierKeys.Shift));

        _registry.Register(new CommandDefinition(
            id: "compose.toggleBold", category: "Compose", title: "Bold",
            execute: ToggleBold,
            defaultKey: Key.B, defaultModifiers: ModifierKeys.Control,
            isAvailable: InRichMode));

        _registry.Register(new CommandDefinition(
            id: "compose.toggleItalic", category: "Compose", title: "Italic",
            execute: ToggleItalic,
            defaultKey: Key.I, defaultModifiers: ModifierKeys.Control,
            isAvailable: InRichMode));

        _registry.Register(new CommandDefinition(
            id: "compose.toggleUnderline", category: "Compose", title: "Underline",
            execute: ToggleUnderline,
            defaultKey: Key.U, defaultModifiers: ModifierKeys.Control,
            isAvailable: InRichMode));

        _registry.Register(new CommandDefinition(
            id: "compose.toggleStrikethrough", category: "Compose", title: "Strikethrough",
            execute: ToggleStrikethrough,
            defaultKey: Key.X, defaultModifiers: ModifierKeys.Control | ModifierKeys.Shift,
            isAvailable: InRichMode));

        _registry.Register(new CommandDefinition(
            id: "compose.heading1", category: "Compose", title: "Heading 1",
            execute: () => ApplyHeading(1),
            defaultKey: Key.D1, defaultModifiers: ModifierKeys.Control | ModifierKeys.Alt,
            isAvailable: InRichMode));

        _registry.Register(new CommandDefinition(
            id: "compose.heading2", category: "Compose", title: "Heading 2",
            execute: () => ApplyHeading(2),
            defaultKey: Key.D2, defaultModifiers: ModifierKeys.Control | ModifierKeys.Alt,
            isAvailable: InRichMode));

        _registry.Register(new CommandDefinition(
            id: "compose.heading3", category: "Compose", title: "Heading 3",
            execute: () => ApplyHeading(3),
            defaultKey: Key.D3, defaultModifiers: ModifierKeys.Control | ModifierKeys.Alt,
            isAvailable: InRichMode));

        _registry.Register(new CommandDefinition(
            id: "compose.bulletList", category: "Compose", title: "Bullet List",
            execute: () => ToggleList(ordered: false),
            defaultKey: Key.L, defaultModifiers: ModifierKeys.Control | ModifierKeys.Shift,
            isAvailable: InRichMode));

        _registry.Register(new CommandDefinition(
            id: "compose.numberedList", category: "Compose", title: "Numbered List",
            execute: () => ToggleList(ordered: true),
            defaultKey: Key.N, defaultModifiers: ModifierKeys.Control | ModifierKeys.Shift,
            isAvailable: InRichMode));

        _registry.Register(new CommandDefinition(
            id: "compose.insertLink", category: "Compose", title: "Insert Link…",
            execute: InsertLink,
            defaultKey: Key.L, defaultModifiers: ModifierKeys.Control,
            isAvailable: InRichMode));

        _registry.Register(new CommandDefinition(
            id: "compose.clearFormatting", category: "Compose", title: "Clear Formatting",
            execute: ClearFormatting,
            defaultKey: Key.Space, defaultModifiers: ModifierKeys.Control,
            isAvailable: InRichMode));

        _registry.Register(new CommandDefinition(
            id: "compose.queryFormatting", category: "Compose", title: "Announce Formatting State",
            execute: AnnounceFormattingState,
            defaultKey: Key.T, defaultModifiers: ModifierKeys.Control,
            isAvailable: InRichMode));

        _registry.Register(new CommandDefinition(
            id: "compose.showFormatting", category: "Compose", title: "Show Formatting…",
            execute: ShowFormatting,
            defaultKey: Key.T, defaultModifiers: ModifierKeys.Control | ModifierKeys.Shift,
            isAvailable: InRichMode));

        _registry.Register(new CommandDefinition(
            id: "compose.openPreview", category: "Compose", title: "Open Preview",
            execute: OpenPreview,
            defaultKey: Key.F8, defaultModifiers: ModifierKeys.None,
            isAvailable: () => _vm.IsPreviewAvailable));
    }

    // ── Formatting commands (HTML and Markdown modes) ─────────────────────────
    //
    // Every command dispatches by mode: HTML applies real formatting to the
    // RichTextBox; Markdown inserts the equivalent syntax into BodyBox through
    // MarkdownEditing (pure text operations, applied via SelectedText so each
    // toggle is one undo unit).

    /// <summary>
    /// Formatting feedback is announced deferred (ApplicationIdle) with
    /// interrupt. Menu invocations close the menu and restore focus to the
    /// editor, and the screen reader's focus speech ("Message body, edit")
    /// otherwise lands after — and silences — an immediate announcement.
    /// </summary>
    private void AnnounceFormatting(string text) =>
        Dispatcher.InvokeAsync(
            () => AccessibilityHelper.Announce(this, text, interrupt: true, category: AnnouncementCategory.Result),
            DispatcherPriority.ApplicationIdle);

    /// <summary>
    /// EditingCommands and selection formatting need the editor focused — palette
    /// and toolbar invocations arrive with focus elsewhere.
    /// </summary>
    private void EnsureRichEditorFocused()
    {
        if (!RichBodyBox.IsKeyboardFocusWithin)
            RichBodyBox.Focus();
    }

    private async Task ExecuteHtmlEditorCommandAsync(string command, string? value = null)
    {
        if (HtmlBodyEditor.CoreWebView2 is null) return;
        if (command == "insertText")
        {
            await HtmlBodyEditor.CoreWebView2.ExecuteScriptAsync(
                $"window.quickmailInsertText({JsonSerializer.Serialize(value ?? string.Empty)})");
            return;
        }
        var hugeCommand = command switch
        {
            "bold" => "Bold",
            "italic" => "Italic",
            "underline" => "Underline",
            "strikeThrough" => "Strikethrough",
            "formatBlock" => "FormatBlock",
            "insertOrderedList" => "InsertOrderedList",
            "insertUnorderedList" => "InsertUnorderedList",
            "insertHTML" => "mceInsertContent",
            "removeFormat" => "RemoveFormat",
            _ => command,
        };
        var commandJson = JsonSerializer.Serialize(hugeCommand);
        var valueJson = JsonSerializer.Serialize(value);
        await HtmlBodyEditor.CoreWebView2.ExecuteScriptAsync(
            $"window.quickmailExec({commandJson}, {valueJson})");
    }

    private void ApplyMarkdownEdit(MarkdownEdit edit)
    {
        _suppressSpellingAnnouncement = true;
        BodyBox.Select(edit.ReplaceStart, edit.ReplaceLength);
        BodyBox.SelectedText = edit.Replacement;
        BodyBox.Select(edit.SelectionStart, edit.SelectionLength);
        _suppressSpellingAnnouncement = false;
        if (!BodyBox.IsKeyboardFocusWithin)
            BodyBox.Focus();
    }

    private void ToggleMarkdownInline(string marker, string name)
    {
        var edit = MarkdownEditing.ToggleInline(
            BodyBox.Text, BodyBox.SelectionStart, BodyBox.SelectionLength, marker);
        ApplyMarkdownEdit(edit);
        AnnounceFormatting($"{name} {(edit.TurnedOn ? "on" : "off")}");
    }

    private void ToggleBold()
    {
        if (_vm.CurrentMode == ComposeMode.Markdown) { ToggleMarkdownInline("**", "Bold"); return; }
        if (_vm.CurrentMode == ComposeMode.Html) { _ = ExecuteHtmlEditorCommandAsync("bold"); AnnounceFormatting("Bold toggled"); return; }
        EnsureRichEditorFocused();
        EditingCommands.ToggleBold.Execute(null, RichBodyBox);
        var on = Equals(RichBodyBox.Selection.GetPropertyValue(TextElement.FontWeightProperty), FontWeights.Bold);
        AnnounceFormatting(on ? "Bold on" : "Bold off");
    }

    private void ToggleItalic()
    {
        if (_vm.CurrentMode == ComposeMode.Markdown) { ToggleMarkdownInline("*", "Italic"); return; }
        if (_vm.CurrentMode == ComposeMode.Html) { _ = ExecuteHtmlEditorCommandAsync("italic"); AnnounceFormatting("Italic toggled"); return; }
        EnsureRichEditorFocused();
        EditingCommands.ToggleItalic.Execute(null, RichBodyBox);
        var on = Equals(RichBodyBox.Selection.GetPropertyValue(TextElement.FontStyleProperty), FontStyles.Italic);
        AnnounceFormatting(on ? "Italic on" : "Italic off");
    }

    private void ToggleUnderline()
    {
        if (_vm.CurrentMode == ComposeMode.Markdown)
        {
            // Markdown has no underline and the pipeline blocks raw HTML.
            AnnounceFormatting("Underline is not available in Markdown. Use HTML mode for underline.");
            return;
        }
        if (_vm.CurrentMode == ComposeMode.Html) { _ = ExecuteHtmlEditorCommandAsync("underline"); AnnounceFormatting("Underline toggled"); return; }
        EnsureRichEditorFocused();
        EditingCommands.ToggleUnderline.Execute(null, RichBodyBox);
        var on = SelectionHasDecoration(TextDecorationLocation.Underline);
        AnnounceFormatting(on ? "Underline on" : "Underline off");
    }

    private void ToggleStrikethrough()
    {
        if (_vm.CurrentMode == ComposeMode.Markdown) { ToggleMarkdownInline("~~", "Strikethrough"); return; }
        if (_vm.CurrentMode == ComposeMode.Html) { _ = ExecuteHtmlEditorCommandAsync("strikeThrough"); AnnounceFormatting("Strikethrough toggled"); return; }
        EnsureRichEditorFocused();
        var selection = RichBodyBox.Selection;
        var current = selection.GetPropertyValue(Inline.TextDecorationsProperty) as TextDecorationCollection;
        var has = current?.Any(d => d.Location == TextDecorationLocation.Strikethrough) ?? false;

        TextDecorationCollection updated;
        if (has)
            updated = new TextDecorationCollection(current!.Where(d => d.Location != TextDecorationLocation.Strikethrough));
        else
        {
            updated = current == null ? new TextDecorationCollection() : new TextDecorationCollection(current);
            updated.Add(TextDecorations.Strikethrough[0]);
        }
        selection.ApplyPropertyValue(Inline.TextDecorationsProperty, updated);
        AnnounceFormatting(has ? "Strikethrough off" : "Strikethrough on");
    }

    private bool SelectionHasDecoration(TextDecorationLocation location)
    {
        var value = RichBodyBox.Selection.GetPropertyValue(Inline.TextDecorationsProperty);
        return value is TextDecorationCollection c && c.Any(d => d.Location == location);
    }

    /// <summary>Toggles a heading on all paragraphs touched by the current selection. Applying the same level again returns to normal text.</summary>
    private void ApplyHeading(int level)
    {
        if (_vm.CurrentMode == ComposeMode.Markdown)
        {
            var edit = MarkdownEditing.ToggleHeading(BodyBox.Text, BodyBox.CaretIndex, level);
            ApplyMarkdownEdit(edit);
            AnnounceFormatting(edit.TurnedOn ? $"Heading {level}" : "Normal text");
            return;
        }

        if (_vm.CurrentMode == ComposeMode.Html)
        {
            _ = ExecuteHtmlEditorCommandAsync("formatBlock", $"H{level}");
            AnnounceFormatting($"Heading {level}");
            return;
        }

        EnsureRichEditorFocused();
        var paragraphs = GetSelectedParagraphs();
        if (paragraphs.Count == 0) return;

        var tag = "H" + level;
        bool turnOff = paragraphs.All(p => p.Tag as string == tag);

        foreach (var paragraph in paragraphs)
        {
            if (turnOff)
            {
                paragraph.Tag = null;
                paragraph.ClearValue(TextElement.FontSizeProperty);
                paragraph.ClearValue(TextElement.FontWeightProperty);
            }
            else
            {
                paragraph.Tag = tag;
                paragraph.FontSize = RichTextDocumentConverter.HeadingFontSize(level);
                paragraph.FontWeight = FontWeights.Bold;
            }
        }

        AnnounceFormatting(turnOff ? "Normal text" : $"Heading {level}");
        _vm.MarkBodyDirty();
    }

    /// <summary>
    /// Returns all Paragraphs touched by the current RichBodyBox selection.
    /// When the caret has no selection this is the single caret paragraph.
    /// When the selection ends exactly at a paragraph boundary (e.g. Shift+End
    /// selected to the paragraph break but not into the next paragraph) that
    /// trailing paragraph is excluded.
    /// </summary>
    private List<Paragraph> GetSelectedParagraphs()
    {
        var sel = RichBodyBox.Selection;
        var startPara = sel.Start.Paragraph;
        if (startPara == null) return [];

        var endPara = sel.End.Paragraph;

        // Selection entirely within one paragraph, or no selection.
        if (endPara == null || startPara == endPara)
            return [startPara];

        // If the selection ends at or before the content start of the end paragraph,
        // the user selected up to the paragraph break but didn't intend to include
        // the next line. WPF places element-boundary positions between paragraphs,
        // so sel.End can land in that structural gap (< 0) rather than exactly at
        // ContentStart (== 0); both cases mean the end paragraph was not selected.
        if (sel.End.CompareTo(endPara.ContentStart) <= 0)
            return [startPara];

        // Collect all paragraphs from startPara through endPara in document order.
        var result = new List<Paragraph>();
        bool inRange = false;
        foreach (var block in EnumerateDocumentBlocks(RichBodyBox.Document))
        {
            if (block == startPara) inRange = true;
            if (inRange && block is Paragraph p) result.Add(p);
            if (block == endPara) break;
        }
        return result.Count > 0 ? result : [startPara];
    }

    /// <summary>Flattens top-level blocks and one level of List → ListItem → Block nesting.</summary>
    private static IEnumerable<Block> EnumerateDocumentBlocks(FlowDocument doc)
    {
        foreach (var block in doc.Blocks)
        {
            yield return block;
            if (block is System.Windows.Documents.List list)
                foreach (var item in list.ListItems)
                    foreach (var inner in item.Blocks)
                        yield return inner;
        }
    }

    private static int ListDepthOf(Paragraph? para)
    {
        int depth = 0;
        DependencyObject? el = para?.Parent;
        while (el != null)
        {
            if (el is System.Windows.Documents.List) depth++;
            el = (el as FrameworkContentElement)?.Parent;
        }
        return depth;
    }

    private static string BlockTypeLabel(Paragraph? para)
    {
        if (para?.Tag is string tag)
        {
            return tag switch
            {
                "H1" => "Heading 1",
                "H2" => "Heading 2",
                "H3" => "Heading 3",
                "H4" => "Heading 4",
                "H5" => "Heading 5",
                "H6" => "Heading 6",
                "BLOCKQUOTE" => "Quote",
                _ when RichTextDocumentConverter.IsPreTag(tag) => "Code block",
                _ => "Normal text",
            };
        }
        if (para?.Parent is ListItem item)
        {
            var kind = item.Parent is System.Windows.Documents.List { MarkerStyle: System.Windows.TextMarkerStyle.Decimal }
                ? "Numbered list item" : "Bullet list item";
            var depth = ListDepthOf(para);
            return depth > 1 ? $"{kind}, level {depth}" : kind;
        }
        return "Normal text";
    }

    private void ToggleList(bool ordered)
    {
        var name = ordered ? "Numbered list" : "Bullet list";
        if (_vm.CurrentMode == ComposeMode.Markdown)
        {
            var edit = MarkdownEditing.ToggleListPrefix(
                BodyBox.Text, BodyBox.SelectionStart, BodyBox.SelectionLength, ordered);
            ApplyMarkdownEdit(edit);
            AnnounceFormatting($"{name} {(edit.TurnedOn ? "on" : "off")}");
            return;
        }

        if (_vm.CurrentMode == ComposeMode.Html)
        {
            _ = ExecuteHtmlEditorCommandAsync(ordered ? "insertOrderedList" : "insertUnorderedList");
            AnnounceFormatting($"{name} toggled");
            return;
        }

        EnsureRichEditorFocused();
        var command = ordered ? EditingCommands.ToggleNumbering : EditingCommands.ToggleBullets;
        command.Execute(null, RichBodyBox);
        var inList = RichBodyBox.CaretPosition.Paragraph?.Parent is ListItem;
        AnnounceFormatting($"{name} {(inList ? "on" : "off")}");
    }

    private void InsertLink()
    {
        var inMarkdown = _vm.CurrentMode == ComposeMode.Markdown;
        var selectionText = inMarkdown
            ? BodyBox.SelectedText.Trim()
            : _vm.CurrentMode == ComposeMode.Html ? string.Empty : RichBodyBox.Selection.Text.Trim();
        var dialog = new InsertLinkDialog(selectionText) { Owner = DialogOwner };
        if (dialog.ShowDialog() != true)
        {
            FocusActiveEditor();
            return;
        }

        if (inMarkdown)
        {
            var edit = MarkdownEditing.InsertLink(
                BodyBox.Text, BodyBox.SelectionStart, BodyBox.SelectionLength,
                dialog.DisplayText, dialog.Url);
            ApplyMarkdownEdit(edit);
            AnnounceFormatting("Link inserted");
            return;
        }

        if (_vm.CurrentMode == ComposeMode.Html)
        {
            var display = WebUtility.HtmlEncode(dialog.DisplayText);
            var url = WebUtility.HtmlEncode(dialog.Url);
            _ = ExecuteHtmlEditorCommandAsync("insertHTML", $"<a href=\"{url}\">{display}</a>");
            AnnounceFormatting("Link inserted");
            return;
        }

        var selection = RichBodyBox.Selection;
        if (!selection.IsEmpty)
            selection.Text = string.Empty;

        var link = new Hyperlink(new Run(dialog.DisplayText), RichBodyBox.CaretPosition);
        if (Uri.TryCreate(dialog.Url, UriKind.Absolute, out var uri))
            link.NavigateUri = uri;
        RichBodyBox.CaretPosition = link.ElementEnd;

        FocusActiveEditor();
        _vm.MarkBodyDirty();
        AnnounceFormatting("Link inserted");
    }

    private void ClearFormatting()
    {
        if (_vm.CurrentMode == ComposeMode.Markdown)
        {
            var edit = MarkdownEditing.ClearFormatting(
                BodyBox.Text, BodyBox.SelectionStart, BodyBox.SelectionLength);
            ApplyMarkdownEdit(edit);
            AnnounceFormatting("Formatting cleared");
            return;
        }

        if (_vm.CurrentMode == ComposeMode.Html)
        {
            _ = ExecuteHtmlEditorCommandAsync("removeFormat");
            AnnounceFormatting("Formatting cleared");
            return;
        }

        EnsureRichEditorFocused();
        RichBodyBox.Selection.ClearAllProperties();
        // ClearAllProperties resets character/paragraph formatting but not our
        // heading tags — clear those on the paragraphs the selection touches.
        foreach (var paragraph in new[] { RichBodyBox.Selection.Start.Paragraph, RichBodyBox.Selection.End.Paragraph })
        {
            if (paragraph?.Tag is string)
            {
                paragraph.Tag = null;
                paragraph.ClearValue(TextElement.FontSizeProperty);
                paragraph.ClearValue(TextElement.FontWeightProperty);
            }
        }
        _vm.MarkBodyDirty();
        AnnounceFormatting("Formatting cleared");
    }

    /// <summary>
    /// The formatting at the cursor as one fact per entry — block type first,
    /// then each inline attribute. Shared by the spoken announcement
    /// (Ctrl+Shift+Space) and the Show Formatting list (Ctrl+Alt+Space).
    /// </summary>
    private System.Collections.Generic.List<string> GetFormattingParts()
    {
        if (_vm.CurrentMode == ComposeMode.Markdown)
            return MarkdownEditing.DescribeFormattingParts(BodyBox.Text, BodyBox.CaretIndex);
        if (_vm.CurrentMode == ComposeMode.Html)
            return ["HTML content", "Use the formatting toolbar to change the current selection"];

        var selection = RichBodyBox.Selection;

        string StateOf(object value, object onValue) =>
            value == DependencyProperty.UnsetValue ? "mixed" : Equals(value, onValue) ? "on" : "off";

        var bold   = StateOf(selection.GetPropertyValue(TextElement.FontWeightProperty), FontWeights.Bold);
        var italic = StateOf(selection.GetPropertyValue(TextElement.FontStyleProperty), FontStyles.Italic);
        var underline = SelectionHasDecoration(TextDecorationLocation.Underline) ? "on" : "off";
        var strike    = SelectionHasDecoration(TextDecorationLocation.Strikethrough) ? "on" : "off";

        var paragraph = selection.Start.Paragraph;
        var block = BlockTypeLabel(paragraph);

        return
        [
            block,
            $"Bold {bold}",
            $"Italic {italic}",
            $"Underline {underline}",
            $"Strikethrough {strike}",
        ];
    }

    /// <summary>Announces the formatting at the cursor, e.g. "Heading 2. Bold on, Italic off, …".</summary>
    private void AnnounceFormattingState()
    {
        var parts = GetFormattingParts();
        AnnounceFormatting($"{parts[0]}. {string.Join(", ", parts.Skip(1))}.");
    }

    /// <summary>
    /// Shows the same formatting facts in a modal list the user can arrow
    /// through at their own pace. Escape or Enter closes; focus returns to
    /// the editor.
    /// </summary>
    private void ShowFormatting()
    {
        var window = new FormattingListWindow(GetFormattingParts()) { Owner = DialogOwner };
        window.ShowDialog();
        FocusActiveEditor();
    }

    // ── Toolbar click handlers (mouse path for the same commands) ────────────

    private void ToolbarBold_Click(object sender, RoutedEventArgs e)          { ToggleBold(); FocusActiveEditor(); }
    private void ToolbarItalic_Click(object sender, RoutedEventArgs e)        { ToggleItalic(); FocusActiveEditor(); }
    private void ToolbarUnderline_Click(object sender, RoutedEventArgs e)     { ToggleUnderline(); FocusActiveEditor(); }
    private void ToolbarStrikethrough_Click(object sender, RoutedEventArgs e) { ToggleStrikethrough(); FocusActiveEditor(); }
    private void ToolbarHeading1_Click(object sender, RoutedEventArgs e)      { ApplyHeading(1); FocusActiveEditor(); }
    private void ToolbarHeading2_Click(object sender, RoutedEventArgs e)      { ApplyHeading(2); FocusActiveEditor(); }
    private void ToolbarHeading3_Click(object sender, RoutedEventArgs e)      { ApplyHeading(3); FocusActiveEditor(); }
    private void ToolbarBulletList_Click(object sender, RoutedEventArgs e)    { ToggleList(ordered: false); FocusActiveEditor(); }
    private void ToolbarNumberedList_Click(object sender, RoutedEventArgs e)  { ToggleList(ordered: true); FocusActiveEditor(); }
    private void ToolbarInsertLink_Click(object sender, RoutedEventArgs e)    => InsertLink();
    private void ToolbarClearFormatting_Click(object sender, RoutedEventArgs e) { ClearFormatting(); FocusActiveEditor(); }

}
