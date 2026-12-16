using System.Globalization;
using System.Text;

namespace WhyLag.Core;

/// <summary>All incidents as one table for a spreadsheet: one line per incident, newest first.</summary>
public static class IncidentCsv
{
    private static readonly string[] Header =
        ["id", "time", "trigger", "repeats", "program", "cause", "category", "rule", "confidence %", "findings", "answer", "kept", "note"];

    /// <param name="separator">The list separator of the spreadsheet (";" in many European languages).</param>
    public static string Build(IEnumerable<Incident> incidents, IReadOnlySet<string> pinned, string separator = ",")
    {
        if (separator.Length != 1 || separator[0] is '"' or '\r' or '\n') separator = ",";
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(separator, Header));
        foreach (var i in incidents)
        {
            var top = ReportBuilder.Top(i);
            var program = i.Ticks.LastOrDefault(t => t.ForegroundProcess is not null)?.ForegroundProcess;
            string[] row =
            [
                i.Id,
                i.TriggeredAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                i.Trigger.ToString(),
                i.Repeats.Count.ToString(CultureInfo.InvariantCulture),
                program ?? "",
                top?.Title ?? "",
                top?.Category.ToString() ?? "",
                top?.RuleId ?? "",
                top is null ? "" : Math.Round(top.Confidence * 100).ToString(CultureInfo.InvariantCulture),
                i.Findings.Count.ToString(CultureInfo.InvariantCulture),
                top?.Confirmed switch { true => "cause", false => "not the cause", _ => "" },
                pinned.Contains(i.Id) ? "yes" : "",
                (i.Note ?? "").ReplaceLineEndings(" "),
            ];
            sb.AppendLine(string.Join(separator, row.Select(v => Cell(ReportBuilder.Anonymize(v), separator[0]))));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Quotes a value when needed. A value that starts like a formula gets an apostrophe: a spreadsheet would
    /// otherwise run text from a program name or a note as a formula.
    /// </summary>
    internal static string Cell(string value, char separator)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r') value = "'" + value;
        return value.IndexOfAny([separator, '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }
}
