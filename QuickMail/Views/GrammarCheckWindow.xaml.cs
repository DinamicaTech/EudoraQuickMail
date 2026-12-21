using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using QuickMail.Services;

namespace QuickMail.Views;

public sealed class GrammarIssueRow
{
    public GrammarIssue Issue { get; }
    public string Message => Issue.Message;
    public string CategoryLabel => string.IsNullOrWhiteSpace(Issue.Category)
        ? (string.IsNullOrWhiteSpace(Issue.IssueType) ? "Suggestion" : Issue.IssueType)
        : Issue.Category;
    public Brush Accent => Issue.IssueType.ToLowerInvariant() switch
    {
        "misspelling" or "typographical" => Brushes.Firebrick,
        "style" => Brushes.DarkGoldenrod,
        _ => Brushes.SteelBlue,
    };
    public IReadOnlyList<string> Replacements => Issue.Replacements;
    public bool HasReplacements => Replacements.Count > 0;
    public string? SelectedReplacement { get; set; }
    public bool IsSelected { get; set; }
    public bool IsIgnored { get; set; }
    public Hyperlink? Link { get; set; }

    public GrammarIssueRow(GrammarIssue issue)
    {
        Issue = issue;
        SelectedReplacement = issue.Replacements.Count == 0 ? null : issue.Replacements[0];
    }

    public GrammarIssue WithSelectedReplacement() => Issue with
    {
        Replacements = string.IsNullOrEmpty(SelectedReplacement) ? [] : [SelectedReplacement],
    };
}

public partial class GrammarCheckWindow : Window
{
    private readonly string _original;
    private readonly IReadOnlyList<GrammarIssueRow> _rows;
    private readonly List<GrammarIssueRow> _visibleRows = [];
    private GrammarIssueRow? _activeRow;
    public string CorrectedText => LanguageToolService.ApplyPreferredReplacements(_original, ChosenIssues);
    public IReadOnlyList<GrammarIssue> ChosenIssues { get; private set; } = [];

    public GrammarCheckWindow(string original, IReadOnlyList<GrammarIssue> issues)
    {
        InitializeComponent();
        _original = original;
        _rows = issues.Select(issue => new GrammarIssueRow(issue)).ToArray();
        ShowHighlightedText(original, issues);
        UpdateSummary();
    }

    private GrammarIssue[] SelectedIssues() => _visibleRows.Where(row => row.IsSelected && !row.IsIgnored)
        .Select(row => row.WithSelectedReplacement()).ToArray();

    private void UpdateSummary()
    {
        SummaryText.Text = _visibleRows.Count == 1
            ? "1 possible issue. Select the underlined text to see details and corrections."
            : $"{_visibleRows.Count} possible issues. Select underlined text to see details and corrections.";
        var selected = _visibleRows.Count(row => row.IsSelected && !row.IsIgnored);
        SelectionText.Text = $"{selected} selected";
    }

    private void ShowHighlightedText(string text, IReadOnlyList<GrammarIssue> issues)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0) };
        var position = 0;
        foreach (var issue in issues.OrderBy(issue => issue.Offset))
        {
            if (issue.Offset < position || issue.Length <= 0 || issue.Offset + issue.Length > text.Length) continue;
            if (issue.Offset > position) paragraph.Inlines.Add(new Run(text[position..issue.Offset]));
            var row = _rows.First(item => ReferenceEquals(item.Issue, issue));
            var marked = new Hyperlink(new Run(text.Substring(issue.Offset, issue.Length)))
            { Foreground = row.Accent, ToolTip = issue.Message, Tag = row };
            marked.Click += IssueLink_Click;
            row.Link = marked;
            _visibleRows.Add(row);
            paragraph.Inlines.Add(marked);
            position = issue.Offset + issue.Length;
        }
        if (position < text.Length) paragraph.Inlines.Add(new Run(text[position..]));
        ProofreadPreviewBox.Document = new FlowDocument(paragraph)
        { PagePadding = new Thickness(12), FontFamily = FontFamily, FontSize = FontSize };
    }

    private void IssueLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Hyperlink { Tag: GrammarIssueRow row }) return;
        _activeRow = row;
        IssueCategoryText.Text = row.CategoryLabel;
        IssueCategoryText.Foreground = row.Accent;
        IssueMessageText.Text = row.Message;
        IssueOriginalText.Text = string.Concat("Original: ".AsSpan(),
            _original.AsSpan(row.Issue.Offset, row.Issue.Length));
        SuggestionButtons.Children.Clear();
        if (row.HasReplacements)
        {
            foreach (var replacement in row.Replacements)
            {
                var button = new Button { Content = replacement, Margin = new Thickness(0, 0, 6, 6),
                    MaxWidth = 300, ToolTip = "Select this correction" };
                button.Click += (_, _) => SelectReplacement(row, replacement);
                SuggestionButtons.Children.Add(button);
            }
        }
        else
            SuggestionButtons.Children.Add(new TextBlock
            { Text = "No automatic replacement; edit this passage manually.", TextWrapping = TextWrapping.Wrap });
        IssuePopup.IsOpen = true;
        e.Handled = true;
    }

    private void SelectReplacement(GrammarIssueRow row, string replacement)
    {
        row.SelectedReplacement = replacement;
        row.IsSelected = true;
        row.IsIgnored = false;
        if (row.Link != null)
        {
            row.Link.Inlines.Clear();
            row.Link.Inlines.Add(new Run(replacement));
            row.Link.FontWeight = FontWeights.Bold;
        }
        IssuePopup.IsOpen = false;
        UpdateSummary();
    }

    private void Ignore_Click(object sender, RoutedEventArgs e)
    {
        if (_activeRow == null) return;
        _activeRow.IsIgnored = true;
        _activeRow.IsSelected = false;
        if (_activeRow.Link != null)
        {
            _activeRow.Link.Inlines.Clear();
            _activeRow.Link.Inlines.Add(new Run(_original.Substring(_activeRow.Issue.Offset,
                _activeRow.Issue.Length)));
            _activeRow.Link.TextDecorations = null;
            _activeRow.Link.FontWeight = FontWeights.Normal;
        }
        IssuePopup.IsOpen = false;
        UpdateSummary();
    }

    private void ApplySelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectedIssues();
        if (selected.Length == 0)
        {
            MessageBox.Show(this, "Select one or more corrections first.", "Grammar Check",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ChosenIssues = selected;
        DialogResult = true;
    }

    private void ApplyAll_Click(object sender, RoutedEventArgs e)
    {
        ChosenIssues = _visibleRows.Where(row => row.HasReplacements && !row.IsIgnored)
            .Select(row => row.WithSelectedReplacement()).ToArray();
        DialogResult = true;
    }
}
