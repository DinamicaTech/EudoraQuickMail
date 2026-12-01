using System.Globalization;
using System.Text;

namespace QuickMail.Models;

public enum QuickSearchField { Any, To, From, Cc, Subject, Body, AttachmentCount, AttachmentName, AttachmentContent, Date, Unread, Flagged, Incoming, Outgoing, Spam, Notes, Extension, SizeMb }

public sealed record QuickSearchTerm(QuickSearchField Field, string Operator, string Value, bool Literal = false);
public sealed record QuickSearchGroup(IReadOnlyList<QuickSearchTerm> Alternatives);
public sealed record ParsedQuickSearch(IReadOnlyList<QuickSearchGroup> Groups);

/// <summary>Parser for the compact search language used by the main search box.</summary>
public static class QuickSearchParser
{
    public static bool HasWildcard(string input) => Parse(input).Groups
        .SelectMany(group => group.Alternatives).Any(term => !term.Literal &&
            (term.Value.Contains('*') || term.Value.Contains('?')));

    // Persist the choice in the query itself, including history and saved searches.
    public static string AsLiteralWildcardSearch(string input)
    {
        static string Format(QuickSearchTerm term)
        {
            var prefix = term.Field switch
            {
                QuickSearchField.Any => "", QuickSearchField.To => "T:",
                QuickSearchField.From => "F:", QuickSearchField.Cc => "C:",
                QuickSearchField.Subject => "S:", QuickSearchField.Body => "B:",
                QuickSearchField.Notes => "N:", QuickSearchField.AttachmentName => "AN:",
                QuickSearchField.AttachmentContent => "AC:",
                QuickSearchField.Date => "D" + term.Operator,
                QuickSearchField.Extension => "X:",
                QuickSearchField.SizeMb => "SMB" + term.Operator,
                QuickSearchField.AttachmentCount => "A#" + term.Operator,
                QuickSearchField.Unread => "N", QuickSearchField.Flagged => "F",
                QuickSearchField.Incoming => "I", QuickSearchField.Outgoing => "O",
                QuickSearchField.Spam => "is:spam", _ => ""
            };
            if (term.Value.Length == 0) return prefix;
            return prefix + "\"" + term.Value.Replace("\"", "\"\"") + "\"";
        }
        // OR groups use a common field prefix in this grammar.
        return string.Join(";", Parse(input).Groups.Select(group =>
        {
            var first = Format(group.Alternatives[0]);
            if (group.Alternatives.Count == 1) return first;
            return first[..first.IndexOf('"')] + "(" + string.Join(";", group.Alternatives.Select(t =>
                "\"" + t.Value.Replace("\"", "\"\"") + "\"")) + ")";
        }));
    }
    /// <summary>Leading or embedded * requires a scan of indexed text instead of an FTS prefix lookup.</summary>
    public static bool HasSlowWildcard(string input) =>
        Parse(input).Groups.SelectMany(group => group.Alternatives).Any(term =>
            !term.Literal && (term.Field is QuickSearchField.Any or QuickSearchField.To or QuickSearchField.From
                or QuickSearchField.Cc or QuickSearchField.Subject or QuickSearchField.Body or QuickSearchField.Notes
                or QuickSearchField.AttachmentName or QuickSearchField.AttachmentContent)
            && (term.Value.Contains('?') || term.Value.Contains('*') &&
                !(term.Value.EndsWith('*') && term.Value.Count(ch => ch == '*') == 1)));

    public static ParsedQuickSearch Parse(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return new([]);
        var groups = new List<QuickSearchGroup>();
        foreach (var raw in SplitTopLevel(input, ';'))
        {
            var token = raw.Trim();
            if (token.Length == 0) continue;
            if (token.Equals("is:spam", StringComparison.OrdinalIgnoreCase))
            {
                groups.Add(new([new(QuickSearchField.Spam, string.Empty, string.Empty)]));
                continue;
            }
            if (token.Equals("N", StringComparison.OrdinalIgnoreCase))
            {
                groups.Add(new([new(QuickSearchField.Unread, string.Empty, string.Empty)]));
                continue;
            }
            if (token.Equals("F", StringComparison.OrdinalIgnoreCase))
            {
                groups.Add(new([new(QuickSearchField.Flagged, string.Empty, string.Empty)]));
                continue;
            }
            if (token.Equals("I", StringComparison.OrdinalIgnoreCase))
            {
                groups.Add(new([new(QuickSearchField.Incoming, string.Empty, string.Empty)]));
                continue;
            }
            if (token.Equals("O", StringComparison.OrdinalIgnoreCase))
            {
                groups.Add(new([new(QuickSearchField.Outgoing, string.Empty, string.Empty)]));
                continue;
            }
            if (IsEntirelyQuoted(token))
            {
                groups.Add(new([new(QuickSearchField.Any, ":", Unquote(token), true)]));
                continue;
            }

            var parsed = ParseLeading(token);
            if (parsed.Value.Length >= 2 && parsed.Value[0] == '(' && parsed.Value[^1] == ')')
            {
                var alternatives = SplitTopLevel(parsed.Value[1..^1], ';')
                    .Select(v => new QuickSearchTerm(parsed.Field, parsed.Operator, Unquote(v.Trim()), IsEntirelyQuoted(v.Trim())))
                    .Where(v => v.Value.Length > 0).ToList();
                if (alternatives.Count == 0) throw new FormatException("An OR group cannot be empty.");
                groups.Add(new(alternatives));
            }
            else groups.Add(new([parsed with { Value = Unquote(parsed.Value.Trim()), Literal = IsEntirelyQuoted(parsed.Value.Trim()) }]));
        }
        return new(groups);
    }

    private static QuickSearchTerm ParseLeading(string token)
    {
        var prefixes = new (string Prefix, QuickSearchField Field)[]
        {
            ("A#", QuickSearchField.AttachmentCount), ("AN", QuickSearchField.AttachmentName),
            ("AC", QuickSearchField.AttachmentContent), ("T", QuickSearchField.To),
            ("SMB", QuickSearchField.SizeMb), ("X", QuickSearchField.Extension),
            ("F", QuickSearchField.From), ("C", QuickSearchField.Cc),
            ("S", QuickSearchField.Subject), ("B", QuickSearchField.Body), ("D", QuickSearchField.Date),
            ("N", QuickSearchField.Notes),
        };
        foreach (var (prefix, field) in prefixes)
        {
            if (!token.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = token[prefix.Length..];
            var op = rest.StartsWith(">=", StringComparison.Ordinal) || rest.StartsWith("<=", StringComparison.Ordinal) ? rest[..2]
                : rest.Length > 0 && rest[0] is ':' or '=' or '<' or '>' ? rest[..1] : string.Empty;
            if (op.Length == 0) continue; // ordinary text beginning with a prefix letter
            var value = rest[op.Length..].Trim();
            if (value.Length == 0) throw new FormatException($"Missing value after {prefix}{op}.");
            if (field is QuickSearchField.AttachmentCount or QuickSearchField.Date or QuickSearchField.SizeMb)
            {
                if (op == ":" && field == QuickSearchField.Date && IsRelativeDate(value))
                    op = "="; // Friendly F3 shorthand: d:today / d:yesterday / d:tomorrow.
                else if (op == ":" && field == QuickSearchField.SizeMb)
                    op = "=";
                else if (op == ":")
                    throw new FormatException($"{prefix} requires =, <, <=, > or >=.");
            }
            else if (op != ":") throw new FormatException($"{prefix} is a text field and requires ':'.");
            return new(field, op, value);
        }
        return new(QuickSearchField.Any, ":", token);
    }

    public static decimal ParseSizeMb(string value)
    {
        var normalized = value.Trim().Replace(',', '.');
        if (!decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var size)
            || size < 0 || size > long.MaxValue / 1_048_576m)
            throw new FormatException($"Invalid size '{value}'. Use a non-negative number of MB, with ',' or '.' as decimal separator.");
        return size;
    }

    public static (DateTimeOffset Start, DateTimeOffset End) ParseDateRange(string value)
    {
        var relativeDay = value.Trim().ToLowerInvariant() switch
        {
            "today" => DateTime.Today,
            "yesterday" => DateTime.Today.AddDays(-1),
            "tomorrow" => DateTime.Today.AddDays(1),
            _ => (DateTime?)null,
        };
        if (relativeDay is { } day) return Range(day, day.AddDays(1));

        var culture = CultureInfo.CurrentCulture;
        if (int.TryParse(value, out var year) && year is >= 1 and <= 9999)
            return Range(new DateTime(year, 1, 1), new DateTime(year, 1, 1).AddYears(1));
        var monthYear = value.Split('/', StringSplitOptions.TrimEntries);
        if (monthYear.Length == 2 && int.TryParse(monthYear[0], out var month)
            && int.TryParse(monthYear[1], out year) && month is >= 1 and <= 12 && year is >= 1 and <= 9999)
            return Range(new DateTime(year, month, 1), new DateTime(year, month, 1).AddMonths(1));
        if (DateTime.TryParse(value, culture, DateTimeStyles.AllowWhiteSpaces, out var date))
            return Range(date.Date, date.Date.AddDays(1));
        throw new FormatException($"Invalid date '{value}'. Use today, yesterday, tomorrow, a local date, MM/yyyy, or yyyy.");

        static (DateTimeOffset, DateTimeOffset) Range(DateTime start, DateTime end) =>
            (new DateTimeOffset(start, TimeZoneInfo.Local.GetUtcOffset(start)).ToUniversalTime(),
             new DateTimeOffset(end, TimeZoneInfo.Local.GetUtcOffset(end)).ToUniversalTime());
    }

    private static bool IsRelativeDate(string value) =>
        value.Equals("today", StringComparison.OrdinalIgnoreCase)
        || value.Equals("yesterday", StringComparison.OrdinalIgnoreCase)
        || value.Equals("tomorrow", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<string> SplitTopLevel(string text, char separator)
    {
        var result = new List<string>(); var current = new StringBuilder(); var depth = 0; var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"') quoted = !quoted;
            else if (!quoted && c == '(') depth++;
            else if (!quoted && c == ')') { if (--depth < 0) throw new FormatException("Unbalanced parentheses."); }
            if (c == separator && !quoted && depth == 0) { result.Add(current.ToString()); current.Clear(); }
            else current.Append(c);
        }
        if (quoted) throw new FormatException("Unclosed quotation mark.");
        if (depth != 0) throw new FormatException("Unbalanced parentheses.");
        result.Add(current.ToString()); return result;
    }

    private static bool IsEntirelyQuoted(string value) => value.Length >= 2 && value[0] == '"' && value[^1] == '"';
    private static string Unquote(string value) => IsEntirelyQuoted(value) ? value[1..^1].Replace("\"\"", "\"") : value;
}
