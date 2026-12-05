using System.Globalization;
using Microsoft.AspNetCore.Html;

namespace ArkRepoTracer.Services;

/// <summary>Number, size and time formatting shared by the views, the exports and the progress messages.</summary>
public static class Fmt
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Bytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => string.Create(Inv, $"{bytes / 1024.0:0.#} KB"),
        < 1024L * 1024 * 1024 => string.Create(Inv, $"{bytes / (1024.0 * 1024):0.#} MB"),
        _ => string.Create(Inv, $"{bytes / (1024.0 * 1024 * 1024):0.##} GB"),
    };

    /// <summary>1,234 → 1.2k, 1,234,567 → 1.2M. Small numbers are left whole.</summary>
    public static string Compact(double n)
    {
        var abs = Math.Abs(n);
        return abs switch
        {
            < 10_000 => n.ToString("N0", Inv),
            < 1_000_000 => string.Create(Inv, $"{n / 1000:0.#}k"),
            < 1_000_000_000 => string.Create(Inv, $"{n / 1_000_000:0.#}M"),
            _ => string.Create(Inv, $"{n / 1_000_000_000:0.#}B"),
        };
    }

    public static string N(long n) => n.ToString("N0", Inv);
    public static string Pct(double p) => string.Create(Inv, $"{p:0.#}%");
    public static string Date(DateTimeOffset d) => d.UtcDateTime.ToString("d MMM yyyy", Inv);
    public static string Date(DateTimeOffset? d) => d is { } v ? Date(v) : "—";
    public static string MonthLabel(string yyyyMm) =>
        DateTime.TryParseExact(yyyyMm, "yyyy-MM", Inv, DateTimeStyles.None, out var d) ? d.ToString("MMM yyyy", Inv) : yyyyMm;

    public static string Ago(DateTimeOffset then, DateTimeOffset now)
    {
        var days = (now - then).TotalDays;
        return days switch
        {
            < 0 => "in the future",
            < 1 => "today",
            < 2 => "yesterday",
            < 60 => $"{days:0} days ago",
            < 730 => $"{days / 30.44:0} months ago",
            _ => string.Create(Inv, $"{days / 365.25:0.#} years ago"),
        };
    }

    public static string Duration(double seconds) => seconds switch
    {
        < 60 => string.Create(Inv, $"{seconds:0.#} s"),
        < 3600 => $"{(int)(seconds / 60)} min {(int)(seconds % 60)} s",
        _ => $"{(int)(seconds / 3600)} h {(int)(seconds % 3600 / 60)} min",
    };

    public static string Hours(double hours) => hours switch
    {
        < 1 => $"{hours * 60:0} min",
        < 48 => string.Create(Inv, $"{hours:0.#} h"),
        _ => string.Create(Inv, $"{hours / 24:0.#} days"),
    };

    /// <summary>"1 file", "2 files", "1,204 files".</summary>
    public static string Count(long n, string noun) => string.Create(Inv, $"{n:N0} {noun}{(n == 1 ? "" : "s")}");

    /// <summary>Text in which `backticks` mark code, as HTML: everything is encoded, and the marked runs become code elements.</summary>
    public static IHtmlContent InlineCode(string text)
    {
        var html = new HtmlContentBuilder();
        var parts = text.Split('`');
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0) continue;
            // An odd part sits between two backticks. A last odd part has no closing backtick and stays plain text.
            if (i % 2 == 1 && i < parts.Length - 1) html.AppendHtml("<code>").Append(parts[i]).AppendHtml("</code>");
            else html.Append(i % 2 == 1 ? "`" + parts[i] : parts[i]);
        }
        return html;
    }

    /// <summary>good | warn | bad for a grade letter.</summary>
    public static string GradeTone(string grade) => grade switch
    {
        "A+" or "A" => "good",
        "B" => "fair",
        "C" => "warn",
        _ => "bad",
    };
}
