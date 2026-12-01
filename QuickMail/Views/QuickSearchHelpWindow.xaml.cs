using System.Windows;

namespace QuickMail.Views;

public partial class QuickSearchHelpWindow : Window
{
    public QuickSearchHelpWindow()
    {
        InitializeComponent();
        DataContext = new[]
        {
            new Row("(none)", "From, To, Cc, Subject and message body", "chocolate"),
            new Row("*", "End of a word prefix (fast, indexed)", "chocola*"),
            new Row("*…*", "Contains text anywhere (slow scan; confirmation shown)", "*chocola*"),
            new Row("?", "Exactly one character (slow scan)", "B:cho?olate"),
            new Row("%", "Normal text, not a search wildcard", "B:100%"),
            new Row("T", "To recipients", "T:person@example.com"),
            new Row("F", "From sender", "F:@paypal.es"),
            new Row("F", "Messages with any flag (no operator or value)", "F"),
            new Row("C", "Cc recipients", "C:accounts"),
            new Row("S", "Subject", "S:quarterly report"),
            new Row("B", "Message body", "B:chocolate"),
            new Row("A#", "Number of attachments", "A#>=1"),
            new Row("X", "Attachment filename extension", "X:PDF"),
            new Row("SMB", "Attachment size in MB; ',' or '.' decimals", "SMB>0,1"),
            new Row("AN", "Attachment name or internal path", "AN:invoice?.pdf"),
            new Row("AC", "Extracted attachment content", "AC:contract"),
            new Row("D", "Message date; relative days accept ':'", "D:today"),
            new Row("N", "Unread messages (no operator or value)", "N"),
            new Row("N:", "Private message notes (indexed)", "N:project"),
            new Row("is:spam", "Messages explicitly classified as SPAM by EQM", "is:spam"),
            new Row("I", "Incoming messages (no operator or value)", "I"),
            new Row("O", "Outgoing messages (no operator or value)", "O"),
        };
    }
    private sealed record Row(string Prefix, string Description, string Example);
}
