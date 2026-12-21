using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QuickMail.Models;
using QuickMail.Services;

namespace QuickMail.ViewModels;

public partial class RulesManagerViewModel : ObservableObject
{
    public ObservableCollection<MessageTemplate> ReplyTemplates { get; } = [];
    public ObservableCollection<RuleActionStep> Actions { get; } = [];
    public ObservableCollection<RuleFlagOption> FlagOptions { get; } =
        [new(null, "Remove flag"), new(FlagDefinition.BuiltInFlagId.ToString(), "Flagged")];
    [ObservableProperty] private RuleActionStep? _selectedAction;

    private void ActionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (SelectedRule == null || e.PropertyName == nameof(RuleActionStep.Description)) return;
        if (sender is RuleActionStep changed && e.PropertyName == nameof(RuleActionStep.Action))
        {
            if ((int)changed.Action == -1)
            {
                changed.PropertyChanged -= ActionChanged;
                Actions.Remove(changed);
                SelectedAction = Actions.FirstOrDefault();
                SynchronizeActions();
                return;
            }
            if (changed.Action == RuleAction.Autoresponse)
            {
                changed.AutoResponseSubject ??= "[SUBJECT]";
                changed.AutoResponseBody ??= "[BODY]";
            }
            var ordered = Actions.OrderBy(a => a.IsDestination).ToList();
            for (var i = 0; i < ordered.Count; i++)
                if (!ReferenceEquals(Actions[i], ordered[i])) Actions.Move(Actions.IndexOf(ordered[i]), i);
        }
        SynchronizeActions();
        OnPropertyChanged(nameof(IsMoveToFolderSelected));
    }

    private void SynchronizeActions()
    {
        if (SelectedRule == null) return;
        if (Actions.Count == 0)
        {
            SelectedRule.SetActionSteps([new RuleActionStep { Action = RuleAction.MarkAsRead }]);
            return;
        }
        SelectedRule.SetActionSteps(Actions);
    }

    [RelayCommand]
    private void AddAction()
    {
        if (SelectedRule == null || SelectedRule.IsSpamFilter) return;
        var action = new RuleActionStep { Action = RuleAction.SetFlag, FlagId = FlagDefinition.BuiltInFlagId.ToString() };
        action.PropertyChanged += ActionChanged;
        var destination = Actions.FirstOrDefault(a => a.IsDestination);
        Actions.Insert(destination == null ? Actions.Count : Actions.IndexOf(destination), action); SelectedAction = action;
        SelectedRule.SetActionSteps(Actions);
    }

    [RelayCommand]
    private void RemoveAction()
    {
        if (SelectedRule == null || SelectedAction == null || Actions.Count <= 1 || SelectedRule.IsSpamFilter) return;
        var action = SelectedAction; action.PropertyChanged -= ActionChanged;
        Actions.Remove(action); SelectedAction = Actions[0];
        SelectedRule.SetActionSteps(Actions);
    }
    public bool HasExpiration
    {
        get => SelectedRule?.ActiveUntil != null;
        set
        {
            if (SelectedRule == null) return;
            SelectedRule.ActiveUntil = value ? SelectedRule.ActiveUntil ?? DateTime.Today.AddDays(7) : null;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedRule));
        }
    }
    private const string CanonicalFolderPrefix = "\u0000LocalFolder:";
    private readonly IRuleService _ruleService;
    private readonly IEnumerable<AccountModel> _accounts;
    private readonly IEnumerable<MailMessageSummary>? _selectedMessagesForTest;
    private readonly Dictionary<Guid, string> _accountLabels = [];
    private readonly IReadOnlyDictionary<Guid, List<MailFolderModel>> _foldersByAccount;
    private readonly bool _showFieldLabels;
    private readonly bool _alsoFilterOutMailboxByDefault;
    private readonly List<MailRule> _originalRules;
    private readonly HashSet<Guid> _pendingRuleIds = [];
    private MailMessageSummary? _compatibilityMessage;
    private string? _compatibilityBody;
    private HashSet<string>? _targetFolderFilter;
    private bool _cancelRestored;

    public bool IsCommitted { get; private set; }

    // ── Events (View subscribes) ────────────────────────────────────────────

    /// <summary>Raised when the View should show a confirmation dialog.</summary>
    public event Func<string, string, bool>? ConfirmDeleteRequested;

    /// <summary>Raised when the dialog should close.</summary>
    public event Action? CloseRequested;

    /// <summary>Raised for screen-reader announcements.</summary>
    public event Action<string, AnnouncementCategory>? AnnouncementRequested;

    /// <summary>
    /// Raised when the View should open a folder picker for the target folder. Carries the rule's
    /// account — destinations are account-scoped, so the picker must not offer another account's
    /// folders — and its current target, which is where the picker opens.
    /// </summary>
    public event Func<Guid?, string?, string?>? PickFolderRequested;

    /// <summary>
    /// Raised when the user asks to run all enabled rules against existing cached mail. The owner
    /// (which holds the local store) performs the run and returns how many messages were moved or
    /// deleted. Rules already run automatically when the window closes; this makes that explicit and
    /// on-demand (issue #346).
    /// </summary>
    // Guid scope is unused here (this window lists every account's rules, so it always runs them all —
    // passes null). The unified window passes a specific account (#493). Shared handler, one signature.
    public event Func<Guid?, Task<int>>? RunOnExistingRequested;

    /// <summary>Raised to apply only the edited rule to the folder active when this window opened.</summary>
    public event Func<MailRule, Task<int>>? ApplyToCurrentFolderRequested;

    /// <summary>Raised to simulate the selected rule without changing messages or folders.</summary>
    public event Func<MailRule, Task<RulePreviewResult>>? PreviewRuleRequested;

    /// <summary>Finds a recent matching message with an HTML link for the document action.</summary>
    public event Func<MailRule, Task<MailMessageDetail?>>? FindDocumentSampleRequested;

    public Task<MailMessageDetail?> FindDocumentSampleAsync() =>
        SelectedRule is { } rule && FindDocumentSampleRequested is { } find
            ? find(rule) : Task.FromResult<MailMessageDetail?>(null);

    /// <summary>Raised after a simulation so the View can display the detailed result.</summary>
    public event Action<RulePreviewResult>? PreviewReady;

    // ── Constructor ─────────────────────────────────────────────────────────

    public RulesManagerViewModel(
        IRuleService ruleService,
        IEnumerable<AccountModel> accounts,
        MailRule? prefillTemplate = null,
        IEnumerable<MailMessageSummary>? selectedMessagesForTest = null,
        IConfigService? configService = null,
        string currentFolderName = "Current folder",
        string? compatibilityBody = null,
        IReadOnlyDictionary<Guid, List<MailFolderModel>>? foldersByAccount = null,
        IEnumerable<string>? targetFolderFilter = null)
    {
        _ruleService = ruleService;
        _accounts = accounts;
        var selectedMessages = selectedMessagesForTest?.ToList();
        _selectedMessagesForTest = selectedMessages;
        // Keep the sample also when opening an already-existing match. Otherwise SelectRule()
        // must expose the entire rules collection merely to make the requested rule visible.
        _compatibilityMessage = selectedMessages?.FirstOrDefault();
        _compatibilityBody = compatibilityBody;
        _targetFolderFilter = targetFolderFilter?.Where(value => !string.IsNullOrWhiteSpace(value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _foldersByAccount = foldersByAccount ?? new Dictionary<Guid, List<MailFolderModel>>();
        CurrentFolderName = string.IsNullOrWhiteSpace(currentFolderName) ? "Current folder" : currentFolderName;

        // Account id → label, so each rule row can show which account it applies to.
        foreach (var a in _accounts)
            _accountLabels[a.Id] = a.AccountLabel;

        var config = configService?.Load();
        _showFieldLabels = config?.RuleListShowFieldLabels ?? false;
        _alsoFilterOutMailboxByDefault = config?.MarkAlsoFilterOutMailboxByDefault ?? false;

        var rules = _ruleService.LoadRules();
        _originalRules = CloneRules(rules);
        foreach (var r in rules) StampDisplay(r);
        Rules = new ObservableCollection<MailRule>(rules);
        RulesView = CollectionViewSource.GetDefaultView(Rules);
        RulesView.Filter = IsRuleVisible;

        // When opened from a message, start with only rules that would match it. If none of the
        // existing rules match, showing an empty list is not useful: fall back to the complete list.
        _seeAllFilters = _compatibilityMessage is null
            || !rules.Any(r => MatchesMessage(r, _compatibilityMessage, _compatibilityBody));
        // The ICollectionView evaluated its predicate once when Filter was assigned, before the
        // backing field above received its initial value. Refresh so checkbox and visible rows can
        // never start in the contradictory state "See all checked, compatible rows only".
        RulesView.Refresh();

        // "Run on Existing Mail" acts on the whole list, so it enables/disables with rule count.
        Rules.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasRules));
            RunOnExistingCommand.NotifyCanExecuteChanged();
            NotifyVisibleRuleCount();
        };

        if (prefillTemplate != null)
        {
            if (_alsoFilterOutMailboxByDefault)
                prefillTemplate.AlsoFilterOutMailbox = true;
            _pendingRuleIds.Add(prefillTemplate.Id);
            StampDisplay(prefillTemplate);
            Rules.Add(prefillTemplate);
            SelectedRule = prefillTemplate;
            Announce("New rule created from message. Fill in the action and save.",
                AnnouncementCategory.Hint);
        }
        else if (Rules.Count > 0)
        {
            SelectedRule = RulesView.Cast<MailRule>().FirstOrDefault();
        }
        NotifyVisibleRuleCount();
    }

    // ── Properties ──────────────────────────────────────────────────────────

    public ObservableCollection<MailRule> Rules { get; }
    public ICollectionView RulesView { get; }
    public int VisibleRuleCount => RulesView.Cast<object>().Count();
    public string WindowTitle => $"Rules Manager ({VisibleRuleCount:N0} filter{(VisibleRuleCount == 1 ? "" : "s")})";

    [ObservableProperty]
    private bool _seeAllFilters;
    [ObservableProperty]
    private bool _showSpamFilters;
    [ObservableProperty]
    private bool _showGenericDomainRules;
    partial void OnShowSpamFiltersChanged(bool value)
    {
        if (value) ShowGenericDomainRules = false;
        RulesView.Refresh();
        EnsureVisibleSelection();
        NotifyVisibleRuleCount();
    }

    partial void OnShowGenericDomainRulesChanged(bool value)
    {
        if (value) ShowSpamFilters = false;
        RulesView.Refresh();
        EnsureVisibleSelection();
        NotifyVisibleRuleCount();
    }

    partial void OnSeeAllFiltersChanged(bool value)
    {
        RulesView.Refresh();
        EnsureVisibleSelection();
        NotifyVisibleRuleCount();
    }

    public bool HasCompatibilityMessage => _compatibilityMessage is not null;
    public bool HasFilterSearch => !string.IsNullOrWhiteSpace(SearchFrom)
        || !string.IsNullOrWhiteSpace(SearchTo)
        || !string.IsNullOrWhiteSpace(SearchSubject)
        || !string.IsNullOrWhiteSpace(SearchBody);

    public string? SearchFrom { get; private set; }
    public string? SearchTo { get; private set; }
    public string? SearchSubject { get; private set; }
    public string? SearchBody { get; private set; }
    public string SearchFilterSummary => HasFilterSearch
        ? string.Join("; ", new[]
        {
            Label("FROM", SearchFrom), Label("TO", SearchTo),
            Label("SUBJECT", SearchSubject), Label("BODY", SearchBody),
        }.Where(x => x is not null))
        : "No filter search";

    private static string? Label(string name, string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : $"{name}: {value.Trim()}";

    public void SetFilterSearch(string? from, string? to, string? subject, string? body)
    {
        SearchFrom = Normalize(from);
        SearchTo = Normalize(to);
        SearchSubject = Normalize(subject);
        SearchBody = Normalize(body);
        OnPropertyChanged(nameof(HasFilterSearch));
        OnPropertyChanged(nameof(SearchFilterSummary));
        RulesView.Refresh();
        EnsureVisibleSelection();
        NotifyVisibleRuleCount();
        StatusText = HasFilterSearch ? $"Filter search applied: {SearchFilterSummary}." : "Filter search cleared.";
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private bool IsRuleVisible(object item)
    {
        if (item is not MailRule rule) return false;
        if (rule.IsSpamFilter != ShowSpamFilters) return false;
        if (ShowGenericDomainRules && !IsGenericDomainRule(rule)) return false;
        if (_targetFolderFilter is { Count: > 0 } &&
            (rule.Action != RuleAction.MoveToFolder || rule.TargetFolder == null ||
             !_targetFolderFilter.Contains(rule.TargetFolder)))
            return false;
        if (!SeeAllFilters && _compatibilityMessage is not null
            && !MatchesMessage(rule, _compatibilityMessage, _compatibilityBody))
            return false;
        return MatchesSearch(rule);
    }

    private static bool IsGenericDomainRule(MailRule rule)
    {
        if (!rule.UseFromCondition || string.IsNullOrWhiteSpace(rule.FromContains)) return false;
        var criterion = rule.FromContains.Trim();
        string domain;
        if (criterion.StartsWith("*@", StringComparison.Ordinal)) domain = criterion[2..];
        else if (criterion.StartsWith('@')) domain = criterion[1..];
        else if (!criterion.Contains('@')) domain = criterion;
        else return false; // A complete sender address is not a domain-wide rule.

        return Uri.CheckHostName(domain) == UriHostNameType.Dns && domain.Contains('.')
            && !NewMailPopupPreferenceService.CanSuppressDomain(domain);
    }

    public void SetTargetFolderFilter(IEnumerable<string> aliases)
    {
        _targetFolderFilter = aliases.Where(value => !string.IsNullOrWhiteSpace(value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        SeeAllFilters = true;
        RulesView.Refresh();
        EnsureVisibleSelection();
        NotifyVisibleRuleCount();
        StatusText = $"Showing {VisibleRuleCount:N0} filter{(VisibleRuleCount == 1 ? "" : "s")} targeting this folder.";
    }

    public void SelectRule(Guid ruleId)
    {
        var rule = Rules.FirstOrDefault(candidate => candidate.Id == ruleId);
        if (rule == null) return;
        if (!IsGenericDomainRule(rule)) ShowGenericDomainRules = false;
        ShowSpamFilters = rule.IsSpamFilter;
        // A direct request to show an existing match must make it visible even if another search or
        // target-folder filter was left active in the modeless manager.
        _targetFolderFilter = null;
        SearchFrom = SearchTo = SearchSubject = SearchBody = null;
        SeeAllFilters = _compatibilityMessage is null ||
            !MatchesMessage(rule, _compatibilityMessage, _compatibilityBody);
        RulesView.Refresh();
        SelectedRule = rule;
        NotifyVisibleRuleCount();
    }

    public void SetCompatibilityMessage(MailMessageSummary message, string? completeBody)
    {
        _compatibilityMessage = message;
        _compatibilityBody = completeBody;
        OnPropertyChanged(nameof(HasCompatibilityMessage));
        SeeAllFilters = !Rules.Any(rule => MatchesMessage(rule, message, completeBody));
        RulesView.Refresh();
        EnsureVisibleSelection();
        NotifyVisibleRuleCount();
    }

    private bool MatchesSearch(MailRule rule) =>
        IsPotentialMatch(SearchFrom, rule.UseFromCondition, rule.FromContains)
        && IsPotentialMatch(SearchTo, rule.UseToCondition, rule.ToContains)
        && IsPotentialMatch(SearchSubject, rule.UseSubjectCondition, rule.SubjectContains)
        && IsPotentialMatch(SearchBody, rule.UseBodyCondition, rule.BodyContains);

    // A search field describes a sample message value. A rule with no condition for that field is
    // still applicable; otherwise its condition must be contained in the supplied sample value.
    private static bool IsPotentialMatch(string? sample, bool usesCondition, string? condition)
    {
        if (string.IsNullOrWhiteSpace(sample)) return true;
        if (!usesCondition || string.IsNullOrWhiteSpace(condition)) return false;
        return condition.Contains(sample, StringComparison.OrdinalIgnoreCase)
            || sample.Contains(condition, StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesMessage(MailRule rule, MailMessageSummary message, string? completeBody)
    {
        if (rule.AccountId is { } accountId && accountId != message.AccountId) return false;
        if (rule.UseFromCondition && !Contains(message.From, rule.FromContains)) return false;
        if (rule.UseToCondition)
        {
            var recipients = rule.AlsoCcBcc
                ? string.Join(", ", new[] { message.To, message.Cc, message.Bcc }
                    .Where(value => !string.IsNullOrWhiteSpace(value)))
                : message.To;
            if (!Contains(recipients, rule.ToContains)) return false;
        }
        if (rule.UseSubjectCondition && !Contains(message.Subject, rule.SubjectContains)) return false;
        if (rule.UseBodyCondition && !Contains(completeBody ?? message.Preview, rule.BodyContains)) return false;
        return !rule.MustHaveAttachments || message.HasAttachments;
    }

    private static bool Contains(string? value, string? condition)
    {
        if (string.IsNullOrWhiteSpace(condition)) return true;
        var candidate = value ?? string.Empty;
        if (!condition.Contains('*') && !condition.Contains('?'))
            return candidate.Contains(condition, StringComparison.OrdinalIgnoreCase);
        var pattern = Regex.Escape(condition).Replace("\\*", ".*").Replace("\\?", ".");
        return Regex.IsMatch(candidate, pattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    }

    private void EnsureVisibleSelection()
    {
        if (SelectedRule is not null && RulesView.Contains(SelectedRule)) return;
        SelectedRule = RulesView.Cast<MailRule>().FirstOrDefault();
    }

    private void NotifyVisibleRuleCount()
    {
        OnPropertyChanged(nameof(VisibleRuleCount));
        OnPropertyChanged(nameof(WindowTitle));
    }

    [RelayCommand]
    private void Cleanup()
    {
        var movesToIn = Rules.Where(TargetIsIn).ToList();
        var orphaned = Rules.Where(rule => !rule.IsSpamFilter && rule.AdditionalActions.Count == 0 && rule.Action == RuleAction.MoveToFolder
            && !TargetIsIn(rule)
            && (string.IsNullOrWhiteSpace(rule.TargetFolder) || !TargetFolderExists(rule))).ToList();

        var remove = new List<MailRule>();
        if (orphaned.Count > 0)
        {
            var confirmed = ConfirmDeleteRequested?.Invoke(
                $"Remove {orphaned.Count:N0} filter{(orphaned.Count == 1 ? "" : "s")} whose target folder is missing or undefined?",
                "Cleanup Filters") ?? false;
            if (confirmed) remove.AddRange(orphaned);
        }

        if (movesToIn.Count > 0)
        {
            var confirmed = ConfirmDeleteRequested?.Invoke(
                $"Also remove {movesToIn.Count:N0} filter{(movesToIn.Count == 1 ? "" : "s")} that move messages to 'In'?\n\n" +
                "Imported Eudora filters whose original destination could not be resolved may have been assigned to this folder.",
                "Cleanup Filters") ?? false;
            if (confirmed) remove.AddRange(movesToIn);
        }

        remove = remove.DistinctBy(rule => rule.Id).ToList();
        if (remove.Count == 0)
        {
            StatusText = orphaned.Count == 0 && movesToIn.Count == 0
                ? "Cleanup complete: no invalid or In-target filters were found."
                : "Cleanup cancelled: no filters were removed.";
            return;
        }

        // Cleanup is an explicitly confirmed immediate operation, like Delete. Persist only these
        // removals against the original snapshot so an unrelated unsaved edit/template is not
        // accidentally committed by pressing Cleanup.
        foreach (var rule in remove)
        {
            Rules.Remove(rule);
            _pendingRuleIds.Remove(rule.Id);
            _originalRules.RemoveAll(original => original.Id == rule.Id);
        }
        _ruleService.SaveRules(CloneRules(_originalRules));
        RulesView.Refresh();
        EnsureVisibleSelection();
        NotifyVisibleRuleCount();
        StatusText = $"Cleanup complete: removed {remove.Count:N0} filter{(remove.Count == 1 ? "" : "s")}.";
        Announce(StatusText, AnnouncementCategory.Result);
    }

    private static bool TargetIsIn(MailRule rule)
    {
        if (rule.Action != RuleAction.MoveToFolder || rule.AdditionalActions.Count > 0) return false;
        var target = (rule.TargetFolder ?? string.Empty).Trim().Trim('\\', '/');
        return target.Equals("In", StringComparison.OrdinalIgnoreCase)
            || target.Equals("Inbox", StringComparison.OrdinalIgnoreCase);
    }

    private bool TargetFolderExists(MailRule rule)
    {
        // Canonical local targets are stable ids resolved by RuleService, not physical account
        // folder names. They are valid even though the legacy account-folder cache cannot list them.
        if (rule.TargetFolder?.StartsWith(CanonicalFolderPrefix, StringComparison.Ordinal) == true ||
            rule.TargetFolder?.StartsWith("LocalFolder:", StringComparison.OrdinalIgnoreCase) == true)
            return true;
        IEnumerable<KeyValuePair<Guid, List<MailFolderModel>>> scopes = _foldersByAccount;
        if (rule.AccountId is { } accountId)
            scopes = scopes.Where(pair => pair.Key == accountId);
        return scopes.SelectMany(pair => pair.Value).Any(folder =>
            string.Equals(folder.FullName, rule.TargetFolder, StringComparison.OrdinalIgnoreCase));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedRule))]
    [NotifyCanExecuteChangedFor(nameof(DeleteRuleCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveRuleCommand))]
    [NotifyCanExecuteChangedFor(nameof(TestRuleCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyToCurrentFolderCommand))]
    private MailRule? _selectedRule;

    /// <summary>
    /// True when a rule is selected. The View gates the editor panel on this so that, when there are
    /// no rules, the per-rule fields (which bind to <c>SelectedRule.*</c>) are disabled and dropped
    /// from the tab order — otherwise a screen-reader user tabs onto a live-but-blank Account combo
    /// with nothing behind it. Delete/Save/Test are gated on it too, so they don't offer an action
    /// with no rule to act on.
    /// </summary>
    public bool HasSelectedRule => SelectedRule is not null;

    /// <summary>True when the list has any rules — gates "Run on Existing Mail".</summary>
    public bool HasRules => Rules.Count > 0;

    public string CurrentFolderName { get; }
    public string ApplyToCurrentFolderLabel => $"Save and apply to {CurrentFolderName}";

    /// <summary>
    /// Account options for the ComboBox. Every rule belongs to exactly one account — the "All
    /// accounts" scope was retired (#333 D1), so this lists real accounts only and a new rule can no
    /// longer be created unscoped.
    /// </summary>
    public List<AccountOption> AccountOptions =>
        [new AccountOption { Id = null, DisplayName = "All accounts" },
         .. _accounts.Select(a => new AccountOption { Id = a.Id, DisplayName = a.AccountLabel })];

    /// <summary>
    /// The account a new rule is scoped to by default: the Account Manager default account, or — when
    /// none is marked default (e.g. a single-account profile) — the first account. Null only when
    /// there are no accounts at all.
    /// </summary>
    private Guid? DefaultAccountId =>
        _accounts.FirstOrDefault(a => a.IsDefault)?.Id ?? _accounts.FirstOrDefault()?.Id;

    /// <summary>Action options for the ComboBox.</summary>
    public static List<ActionOption> ActionOptions => new()
    {
        new() { Action = RuleAction.MarkAsRead, DisplayName = "Mark as read" },
        new() { Action = RuleAction.MarkAsUnread, DisplayName = "Mark as unread" },
        new() { Action = RuleAction.MoveToFolder, DisplayName = "Move to folder" },
        new() { Action = RuleAction.Delete, DisplayName = "Delete" },
        new() { Action = RuleAction.Forward, DisplayName = "Forward" },
        new() { Action = RuleAction.ReplyTemplate, DisplayName = "Reply template" },
        new() { Action = RuleAction.Autoresponse, DisplayName = "Autoresponse" },
        new() { Action = RuleAction.SetFlag, DisplayName = "Flag" },
        new() { Action = RuleAction.Execute, DisplayName = "Execute" },
        new() { Action = RuleAction.DownloadUrlDocument, DisplayName = "Download URL document" },
        new() { Action = (RuleAction)(-1), DisplayName = "Remove action" },
    };

    public bool IsMoveToFolderSelected =>
        SelectedRule?.Action == RuleAction.MoveToFolder;

    /// <summary>Status text shown at the bottom of the dialog.</summary>
    [ObservableProperty]
    private string _statusText = string.Empty;

    /// <summary>Error message for the Name field.</summary>
    [ObservableProperty]
    private string _nameError = string.Empty;

    /// <summary>Error message for the TargetFolder field.</summary>
    [ObservableProperty]
    private string _folderError = string.Empty;

    /// <summary>Error message for conditions.</summary>
    [ObservableProperty]
    private string _conditionsError = string.Empty;

    // ── Property-change handlers ────────────────────────────────────────────

    partial void OnSelectedRuleChanged(MailRule? value)
    {
        foreach (var action in Actions) action.PropertyChanged -= ActionChanged;
        Actions.Clear();
        if (value != null)
            foreach (var action in value.GetActionSteps().Where(a => !(value.AlsoMarkAsRead && a.Action == RuleAction.MarkAsRead)))
            { var copy = action.Copy(); copy.PropertyChanged += ActionChanged; Actions.Add(copy); }
        SelectedAction = Actions.FirstOrDefault();
        OnPropertyChanged(nameof(IsMoveToFolderSelected));
        OnPropertyChanged(nameof(IsFromEnabled));
        OnPropertyChanged(nameof(HasExpiration));
        OnPropertyChanged(nameof(IsToEnabled));
        OnPropertyChanged(nameof(IsSubjectEnabled));
        OnPropertyChanged(nameof(IsBodyEnabled));
        ClearErrors();
    }

    // ── Condition checkbox helpers ──────────────────────────────────────────

    public bool IsFromEnabled
    {
        get => SelectedRule?.UseFromCondition ?? false;
        set { if (SelectedRule != null) { SelectedRule.UseFromCondition = value; OnPropertyChanged(); } }
    }

    public bool IsToEnabled
    {
        get => SelectedRule?.UseToCondition ?? false;
        set { if (SelectedRule != null) { SelectedRule.UseToCondition = value; OnPropertyChanged(); } }
    }

    public bool IsSubjectEnabled
    {
        get => SelectedRule?.UseSubjectCondition ?? false;
        set { if (SelectedRule != null) { SelectedRule.UseSubjectCondition = value; OnPropertyChanged(); } }
    }

    public bool IsBodyEnabled
    {
        get => SelectedRule?.UseBodyCondition ?? false;
        set { if (SelectedRule != null) { SelectedRule.UseBodyCondition = value; OnPropertyChanged(); } }
    }

    // ── Commands ────────────────────────────────────────────────────────────

    [RelayCommand]
    private void NewRule()
    {
        ShowGenericDomainRules = false;
        ShowSpamFilters = false;
        // New rules default to the global "All accounts" scope; the operator can narrow one when
        // needed. (No accounts is a
        // degenerate state in which rules aren't usable anyway.)
        var rule = new MailRule
        {
            Name = "New rule", AccountId = null,
            UseFromCondition = true,
            UseToCondition = false,
            UseSubjectCondition = false,
            UseBodyCondition = false,
            Action = RuleAction.MoveToFolder,
            AlsoMarkAsRead = true,
            ApplyAutomatically = false,
            AlsoFilterOutMailbox = _alsoFilterOutMailboxByDefault,
        };
        _pendingRuleIds.Add(rule.Id);
        StampDisplay(rule);
        Rules.Add(rule);
        SelectedRule = rule;
        Announce("New rule created. Enter a name and conditions.", AnnouncementCategory.Hint);
    }

    /// <summary>
    /// Adds a rule prefilled from a message (e.g. Ctrl+Shift+F) and selects it. Mirrors the
    /// constructor's prefill path, for when the (modeless) window is already open.
    /// </summary>
    public void AddPrefilledRule(MailRule template)
    {
        if (!IsGenericDomainRule(template)) ShowGenericDomainRules = false;
        if (_alsoFilterOutMailboxByDefault)
            template.AlsoFilterOutMailbox = true;
        _pendingRuleIds.Add(template.Id);
        StampDisplay(template);
        Rules.Add(template);
        SelectedRule = template;
        Announce("New rule added from message. Edit its name and conditions.", AnnouncementCategory.Hint);
    }

    /// <summary>
    /// Resolves the account scope and composes the list row's accessible name for a rule. Concise
    /// by default ("Newsletters, IdeaPlace"), or labeled when the <c>RuleListShowFieldLabels</c>
    /// setting is on ("Rule Newsletters, account IdeaPlace"). Mirrors the address-book contact list.
    /// </summary>
    private void StampDisplay(MailRule rule)
    {
        rule.AccountDisplay = rule.AccountId is { } id && _accountLabels.TryGetValue(id, out var label)
            ? label
            : "All accounts";

        var name = string.IsNullOrWhiteSpace(rule.Name) ? "Unnamed rule" : rule.Name;
        rule.AccessibleName = _showFieldLabels
            ? $"Rule {name}, account {rule.AccountDisplay}"
            : $"{name}, {rule.AccountDisplay}";
    }

    /// <summary>
    /// Re-renders a list row after its in-place fields changed. <see cref="MailRule"/> raises no
    /// change notification, so re-assigning the slot triggers a Replace and regenerates that one
    /// container (so a renamed rule or a changed account shows immediately).
    /// </summary>
    private void RefreshRow(MailRule rule)
    {
        var index = Rules.IndexOf(rule);
        if (index < 0) return;
        Rules[index] = rule;
        SelectedRule = rule;   // Replace clears selection; restore it
    }

    [RelayCommand(CanExecute = nameof(HasSelectedRule))]
    private void DeleteRule()
    {
        if (SelectedRule == null) return;

        var confirmed = ConfirmDeleteRequested?.Invoke(
            $"Delete rule '{SelectedRule.Name}'?",
            "Delete Rule") ?? false;

        if (!confirmed) return;

        var name = SelectedRule.Name;
        var id = SelectedRule.Id;
        Rules.Remove(SelectedRule);
        if (_pendingRuleIds.Remove(id))
        {
            // A template/new rule has never been persisted. Removing it is purely an editor action.
        }
        else
        {
            // Delete is an explicitly confirmed, immediate operation. Persist only the original
            // rule set minus this id, never another unsaved template or edits in the live form.
            _originalRules.RemoveAll(rule => rule.Id == id);
            _ruleService.SaveRules(CloneRules(_originalRules));
        }
        SelectedRule = RulesView.Cast<MailRule>().FirstOrDefault();
        Announce($"Rule '{name}' deleted.", AnnouncementCategory.Result);
    }

    [RelayCommand(CanExecute = nameof(HasSelectedRule))]
    private void SaveRule()
    {
        if (SelectedRule == null) return;

        if (!Validate(SelectedRule)) return;

        _ruleService.SaveRules(Rules.ToList());
        _pendingRuleIds.Clear();
        IsCommitted = true;
        StampDisplay(SelectedRule);
        RefreshRow(SelectedRule);   // reflect a renamed rule or changed account in the list row
        StatusText = $"Rule '{SelectedRule.Name}' saved.";
        Announce($"Rule '{SelectedRule.Name}' saved.", AnnouncementCategory.Result);
        CloseRequested?.Invoke();
    }

    [RelayCommand(CanExecute = nameof(HasSelectedRule))]
    private void TestRule()
    {
        if (SelectedRule == null || _selectedMessagesForTest == null)
        {
            StatusText = "No messages available to test against.";
            return;
        }

        var messages = _selectedMessagesForTest.ToList();
        if (messages.Count == 0)
        {
            StatusText = "No messages selected in the main window.";
            return;
        }

        var matched = _ruleService.TestRule(SelectedRule, messages);
        PreviewReady?.Invoke(RulePreviewBuilder.Build(SelectedRule, messages, matched, "Selected messages"));
        StatusText = matched.Count == 0
            ? $"Rule would match 0 of {messages.Count} selected messages."
            : $"Rule would match {matched.Count} of {messages.Count} selected messages.";
        Announce(StatusText, AnnouncementCategory.Result);
    }

    [RelayCommand(CanExecute = nameof(HasSelectedRule))]
    private async Task PreviewRuleAsync()
    {
        if (SelectedRule == null || PreviewRuleRequested == null || !Validate(SelectedRule)) return;

        StatusText = $"Simulating rule against {CurrentFolderName}…";
        Announce(StatusText, AnnouncementCategory.Status);
        try
        {
            var result = await PreviewRuleRequested.Invoke(SelectedRule);
            StatusText = $"Preview: {result.MatchCount:N0} of {result.ScannedCount:N0} messages would match.";
            Announce(StatusText, AnnouncementCategory.Result);
            PreviewReady?.Invoke(result);
        }
        catch (Exception ex)
        {
            StatusText = $"Couldn't preview rule: {ex.Message}";
            Announce(StatusText, AnnouncementCategory.Result);
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        CancelPendingEdits();
        CloseRequested?.Invoke();
    }

    /// <summary>Restores the persisted rule set when Cancel, Escape or the title-bar close is used.</summary>
    public void CancelPendingEdits()
    {
        if (IsCommitted || _cancelRestored) return;
        _ruleService.SaveRules(CloneRules(_originalRules));
        _cancelRestored = true;
    }

    private static List<MailRule> CloneRules(IEnumerable<MailRule> rules) =>
        JsonSerializer.Deserialize<List<MailRule>>(JsonSerializer.Serialize(rules)) ?? [];

    /// <summary>
    /// Runs all enabled rules against existing cached mail on demand and reports the outcome, so the
    /// user isn't left wondering whether saving a rule did anything to messages already in the
    /// mailbox (issue #346). The owner performs the work (it holds the local store); the count is
    /// messages moved or deleted — actions like Mark as read still apply but aren't counted here.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasRules))]
    private async Task RunOnExistingAsync()
    {
        if (RunOnExistingRequested is null) return;

        StatusText = "Running rules on existing mail…";
        Announce(StatusText, AnnouncementCategory.Status);

        int affected;
        try
        {
            affected = await RunOnExistingRequested.Invoke(null);   // null = every account (this window lists them all)
        }
        catch (Exception ex)
        {
            StatusText = $"Couldn't run rules on existing mail: {ex.Message}";
            Announce(StatusText, AnnouncementCategory.Result);
            return;
        }

        StatusText = affected > 0
            ? $"Applied rules to existing mail: {affected} message{(affected == 1 ? "" : "s")} moved or deleted."
            : "Applied rules to existing mail.";
        Announce(StatusText, AnnouncementCategory.Result);
    }

    [RelayCommand(CanExecute = nameof(HasSelectedRule))]
    private async Task ApplyToCurrentFolderAsync()
    {
        if (SelectedRule == null || ApplyToCurrentFolderRequested is null || !Validate(SelectedRule)) return;

        _ruleService.SaveRules(Rules.ToList());
        _pendingRuleIds.Clear();
        IsCommitted = true;
        StatusText = $"Applying rule to {CurrentFolderName}…";
        Announce(StatusText, AnnouncementCategory.Status);
        try
        {
            var matched = await ApplyToCurrentFolderRequested.Invoke(SelectedRule);
            StatusText = $"Applied rule to {CurrentFolderName}: {matched:N0} message{(matched == 1 ? "" : "s")} matched.";
            Announce(StatusText, AnnouncementCategory.Result);
            CloseRequested?.Invoke();
            return;
        }
        catch (Exception ex)
        {
            StatusText = $"Couldn't apply rule to {CurrentFolderName}: {ex.Message}";
        }
        Announce(StatusText, AnnouncementCategory.Result);
    }

    [RelayCommand]
    private void PickFolder()
    {
        // No rule, nothing to set a target on — and nothing to scope the picker to, so don't open it.
        if (SelectedRule == null) return;

        var folder = PickFolderRequested?.Invoke(SelectedRule.AccountId, SelectedAction?.TargetFolder);
        if (folder != null)
        {
            if (SelectedAction != null) SelectedAction.TargetFolder = folder;
            OnPropertyChanged(nameof(SelectedRule));
        }
    }

    [RelayCommand]
    private void PickActionFolder(RuleActionStep? action)
    {
        if (SelectedRule == null || action == null) return;
        var folder = PickFolderRequested?.Invoke(SelectedRule.AccountId, action.TargetFolder);
        if (folder != null) action.TargetFolder = folder;
    }

    // ── Validation ──────────────────────────────────────────────────────────

    private bool Validate(MailRule rule)
    {
        ClearErrors();
        bool valid = true;
        if (Actions.Count == 0 && !rule.AlsoMarkAsRead)
        { FolderError = "Add an action or enable Mark as read."; return false; }
        try
        {
            RuleService.ValidateActionSteps(rule);
            foreach (var step in rule.GetActionSteps())
            {
                if (step.Action == RuleAction.ReplyTemplate && !ReplyTemplates.Any(t => t.Id == step.ReplyTemplateId))
                    throw new InvalidOperationException("Select an existing reply template.");
                if (step.Action == RuleAction.SetFlag && !FlagOptions.Any(f => f.Id == step.FlagId))
                    throw new InvalidOperationException("The selected flag no longer exists.");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        { FolderError = ex.Message; valid = false; }

        if (string.IsNullOrWhiteSpace(rule.Name))
        {
            NameError = "Rule name is required.";
            valid = false;
        }

        if (rule.Action == RuleAction.MoveToFolder && string.IsNullOrWhiteSpace(rule.TargetFolder))
        {
            FolderError = "Target folder is required for Move to folder action.";
            valid = false;
        }

        // Require at least one condition for destructive actions
        if (rule.Action == RuleAction.Forward)
        {
            try { RuleForwardService.ValidateDestination(rule.ForwardTo); }
            catch (ArgumentException ex) { FolderError = ex.Message; valid = false; }
        }
        if (rule.Action == RuleAction.ReplyTemplate && !ReplyTemplates.Any(t => t.Id == rule.ReplyTemplateId))
        {
            FolderError = "Select an existing reply template.";
            return false;
        }
        if (rule.GetActionSteps().Any(a => a.Action is RuleAction.MoveToFolder or RuleAction.Delete or RuleAction.Forward or RuleAction.Execute or RuleAction.Autoresponse or RuleAction.DownloadUrlDocument))
        {
            bool hasCondition =
                (rule.UseFromCondition && !string.IsNullOrWhiteSpace(rule.FromContains)) ||
                (rule.UseToCondition && !string.IsNullOrWhiteSpace(rule.ToContains)) ||
                (rule.UseSubjectCondition && !string.IsNullOrWhiteSpace(rule.SubjectContains)) ||
                (rule.UseBodyCondition && !string.IsNullOrWhiteSpace(rule.BodyContains)) ||
                rule.MustHaveAttachments;

            if (!hasCondition)
            {
                ConditionsError = "At least one condition is required for Move, Delete, Forward, Autoresponse, Execute and Download URL document actions.";
                valid = false;
            }
        }

        if (!valid)
        {
            var errors = new[] { NameError, FolderError, ConditionsError }
                .Where(e => !string.IsNullOrEmpty(e));
            Announce(string.Join(" ", errors), AnnouncementCategory.Result);
        }

        return valid;
    }

    private void ClearErrors()
    {
        NameError = string.Empty;
        FolderError = string.Empty;
        ConditionsError = string.Empty;
    }

    private void Announce(string text, AnnouncementCategory category)
    {
        AnnouncementRequested?.Invoke(text, category);
    }
}

// ── ComboBox option types ───────────────────────────────────────────────────

public class AccountOption
{
    public Guid? Id { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public override string ToString() => DisplayName;
}

public class ActionOption
{
    public RuleAction Action { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public override string ToString() => DisplayName;
}

public record RuleFlagOption(string? Id, string Name);
