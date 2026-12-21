using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace QuickMail.Models;

public enum MessageDirection
{
    Unknown = 0,
    Incoming = 1,
    Outgoing = 2,
}

public partial class MailMessageSummary : ObservableObject
{
    public string MessageId { get; set; } = string.Empty;
    public Guid AccountId { get; set; }
    public string FolderName { get; set; } = string.Empty;

    /// <summary>Human-readable source location for the row's accessible name, populated only in
    /// aggregate/virtual views (All Mail, All Inboxes, saved views, From/To groups) so the row can say
    /// where the message lives (#423). Holds the folder alone ("Inbox"), or an account-qualified
    /// "&lt;account&gt; -- &lt;folder&gt;" when the aggregate spans more than one account. Empty in
    /// single-folder views, where the folder is implied.
    /// <para>Deliberately NOT an observable property: it is stamped on freshly-materialized summaries
    /// during an aggregate load, BEFORE the row's UI container is generated, so no change notification
    /// is needed. That stamp-before-insert ordering is load-bearing — a re-stamp after the row is shown
    /// would not refresh the accessible name. Preserve it if this instance is ever reused.</para></summary>
    public string FolderDisplayName { get; set; } = string.Empty;

    /// <summary>
    /// The RFC 5322 Message-ID header, a stable identity for the *same physical message* across
    /// every folder/label it appears in (unlike <see cref="MessageId"/>, which is a per-folder
    /// IMAP UID). Used to collapse duplicate copies in aggregate views — Gmail exposes one message
    /// in many IMAP folders (INBOX, All Mail, labels…), each with a different UID but the same
    /// Message-ID. Empty when the server did not supply one; empty identities are never merged.
    /// </summary>
    public string InternetMessageId { get; set; } = string.Empty;
    [ObservableProperty]
    private string _from = string.Empty;
    public string To { get; set; } = string.Empty;
    /// <summary>Carbon-copy recipients. Populated on message details and on live server summaries
    /// when the backend supplies the envelope; cached summary-only rows may leave it empty.</summary>
    public string Cc { get; set; } = string.Empty;
    /// <summary>Blind-carbon-copy recipients when the source exposes them (normally sent mail).</summary>
    public string Bcc { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    /// <summary>Private local annotation. Never transmitted as message content or headers.</summary>
    [ObservableProperty]
    private string _notes = string.Empty;
    public DateTimeOffset Date { get; set; }

    /// <summary>
    /// Persistent direction of the message. Unlike the folder name this survives filing an
    /// outgoing message from Out/Sent into a subject folder.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIncoming))]
    [NotifyPropertyChangedFor(nameof(IsOutgoing))]
    [NotifyPropertyChangedFor(nameof(DirectionDisplay))]
    private MessageDirection _direction;

    public bool IsIncoming => Direction == MessageDirection.Incoming;
    public bool IsOutgoing => Direction == MessageDirection.Outgoing;
    public string DirectionDisplay => Direction switch
    {
        MessageDirection.Incoming => "In ←",
        MessageDirection.Outgoing => "Out →",
        _ => string.Empty,
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusDisplay))]
    [NotifyPropertyChangedFor(nameof(ReadStatusLabel))]
    [NotifyPropertyChangedFor(nameof(IsUnread))]
    private bool _isRead;

    /// <summary>
    /// Positive form of <see cref="IsRead"/>. The spoken "Unread" field is phrased positively so
    /// that <see cref="Models.SpeakMode.WhenTrue"/> means "say it only when the message is unread"
    /// — the common request — rather than the inverse.
    /// </summary>
    public bool IsUnread => !IsRead;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusDisplay))]
    [NotifyPropertyChangedFor(nameof(ReadStatusLabel))]
    [NotifyPropertyChangedFor(nameof(ReplyIndicator))]
    private bool _isReplied;

    /// <summary>A deliberately compact visual marker for the message-list reply column.</summary>
    public string ReplyIndicator => IsReplied ? "↩" : string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusDisplay))]
    [NotifyPropertyChangedFor(nameof(ReadStatusLabel))]
    private bool _isForwarded;

    [ObservableProperty]
    private string _preview = string.Empty;

    [ObservableProperty]
    private bool _hasAttachments;

    public bool IsMailingList { get; set; }

    // ── Flag state ────────────────────────────────────────────────────────────

    /// <summary>
    /// The Guid string of the named flag applied to this message.
    /// Null when the message is not flagged.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFlagged))]
    [NotifyPropertyChangedFor(nameof(FlagLabel))]
    [NotifyPropertyChangedFor(nameof(StatusDisplay))]
    private string? _flagId;

    /// <summary>Display name of the applied flag, denormalized for rendering. Null when unflagged.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FlagLabel))]
    [NotifyPropertyChangedFor(nameof(StatusDisplay))]
    private string? _flagName;

    /// <summary>Hex color of the applied flag, denormalized for rendering. Null when unflagged.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FlagRowTintHex))]
    private string? _flagColorHex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FlagRowTintHex))]
    private bool _flagColorEntireRow;

    /// <summary>A translucent tint; text retains the normal theme foreground.</summary>
    public string? FlagRowTintHex => FlagColorEntireRow &&
        FlagColorHex is { Length: 7 } hex && hex[0] == '#'
            ? "#30" + hex[1..]
            : null;

    /// <summary>True when this message has a named flag applied.</summary>
    public bool IsFlagged => FlagId is not null;

    /// <summary>
    /// Human-readable flag name for accessibility. Empty string when not flagged.
    /// </summary>
    public string FlagLabel => FlagName ?? string.Empty;

    /// <summary>
    /// Whether the IMAP server reported this message as \Flagged.
    /// Transient — used during sync reconciliation; not persisted directly.
    /// </summary>
    public bool IsServerFlagged { get; set; }

    // ── Watch state ───────────────────────────────────────────────────────────

    /// <summary>
    /// True when this message belongs to a conversation the user is watching (Ctrl+Shift+W).
    /// <para>Transient and derived: the watch list (<c>watches.json</c>) is the single source of
    /// truth, and this is stamped from it after a load and after a toggle. It has no database
    /// column and is never serialized — a persisted copy could disagree with the watch list, and a
    /// disagreement would have no correct resolution.</para>
    /// <para>Observable so that toggling refreshes the row's spoken text in place, without
    /// rebuilding the list and losing focus. Deliberately absent from
    /// <c>MainViewModel.ReconcileMessageState</c>: a freshly fetched summary has never been stamped,
    /// so copying it over an existing row would clear the flag on every aggregate merge.</para>
    /// </summary>
    [ObservableProperty]
    private bool _isWatched;

    /// <summary>Queue/delivery state for local outgoing messages; empty for ordinary mail.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusDisplay))]
    private string _deliveryStatus = string.Empty;

    // ── Computed display ──────────────────────────────────────────────────────

    /// <summary>
    /// Single-word status shown in the status column.
    /// Priority: delivery state > flag name > Fwd > New > (blank for read).
    /// Reply state has its own compact icon column and deliberately stays out of Status so it
    /// cannot obscure a named flag or change the textual Status sort.
    /// </summary>
    public string StatusDisplay
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(DeliveryStatus)) return DeliveryStatus;
            if (IsFlagged)   return FlagLabel;
            if (IsForwarded) return "Fwd";
            if (!IsRead)     return "New";
            return string.Empty;
        }
    }

    /// <summary>
    /// Human-readable read/status label for accessibility announcements.
    /// Returns "replied", "forwarded", "unread", or "read".
    /// Flag status is announced separately via FlagLabel.
    /// </summary>
    public string ReadStatusLabel
    {
        get
        {
            if (IsReplied)   return "replied";
            if (IsForwarded) return "forwarded";
            if (!IsRead)     return "unread";
            return "read";
        }
    }

    /// <summary>Display-friendly date using the current Windows regional settings.</summary>
    public string DateDisplay
    {
        get
        {
            var local = Date.ToLocalTime();
            if (local.Date == DateTimeOffset.Now.Date)
                return local.ToString("t", System.Globalization.CultureInfo.CurrentCulture);
            return local.ToString("d", System.Globalization.CultureInfo.CurrentCulture);
        }
    }

    public string TimeDisplay => Date.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.CurrentCulture);
}
