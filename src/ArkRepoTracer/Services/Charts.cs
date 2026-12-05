using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Html;

namespace ArkRepoTracer.Services;

public sealed record BarRow(string Label, double Value, string Display, string? Sub = null, bool Mono = false);
public sealed record BarList(IReadOnlyList<BarRow> Rows, string Tone = "c1", double? Max = null);
public sealed record Series(string Name, string Css, IReadOnlyList<double> Values);

/// <summary>
/// Charts drawn on the server as inline SVG: no script library, they print, and they work with scripts off.
/// Colours come from CSS custom properties (see the chart block in site.css), so both themes are honoured.
/// Every piece of text that originates in a repository is HTML-encoded here.
/// </summary>
public static class Charts
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static string E(string s) => HtmlEncoder.Default.Encode(s);
    private static string F(double v) => v.ToString("0.##", Inv);

    private static double NiceMax(double max)
    {
        if (max <= 0) return 1;
        var pow = Math.Pow(10, Math.Floor(Math.Log10(max)));
        foreach (var m in new[] { 1, 2, 2.5, 4, 5, 8, 10 })
            if (max <= m * pow) return m * pow;
        return 10 * pow;
    }

    private static IEnumerable<int> LabelSlots(int count, int want)
    {
        if (count <= want) return Enumerable.Range(0, count);
        var step = (count - 1) / (double)(want - 1);
        return Enumerable.Range(0, want).Select(i => (int)Math.Round(i * step)).Distinct();
    }

    private static void Frame(StringBuilder sb, int w, int h, int left, int top, int bottom, double max, string unit, int ticks = 4)
    {
        var plotH = h - top - bottom;
        for (var i = 0; i <= ticks; i++)
        {
            var v = max * i / ticks;
            var y = top + plotH - plotH * i / (double)ticks;
            sb.Append(Inv, $"<line class=\"grid\" x1=\"{left}\" x2=\"{w - 6}\" y1=\"{F(y)}\" y2=\"{F(y)}\"/>");
            sb.Append(Inv, $"<text class=\"tick\" x=\"{left - 6}\" y=\"{F(y + 3.5)}\" text-anchor=\"end\">{E(Fmt.Compact(v))}{E(unit)}</text>");
        }
    }

    /// <summary>A single series over time: an area with a 2px line.</summary>
    public static IHtmlContent Area(IReadOnlyList<(string Label, double Value)> points, string noun, string label, int height = 210, string css = "c1")
    {
        const int w = 720, left = 46, top = 10, bottom = 24;
        if (points.Count == 0) return Empty();
        var max = NiceMax(points.Max(p => p.Value));
        var plotW = w - left - 6;
        var plotH = height - top - bottom;
        double X(int i) => points.Count == 1 ? left + plotW / 2.0 : left + plotW * i / (double)(points.Count - 1);
        double Y(double v) => top + plotH - plotH * v / max;

        var sb = new StringBuilder();
        sb.Append(Inv, $"<svg class=\"chart\" viewBox=\"0 0 {w} {height}\" role=\"img\" aria-label=\"{E(label)}\">");
        Frame(sb, w, height, left, top, bottom, max, "");
        if (points.Count > 1)
        {
            var line = new StringBuilder();
            for (var i = 0; i < points.Count; i++) line.Append(Inv, $"{(i == 0 ? "M" : "L")}{F(X(i))},{F(Y(points[i].Value))}");
            sb.Append(Inv, $"<path class=\"area {css}\" d=\"{line}L{F(X(points.Count - 1))},{F(Y(0))}L{F(X(0))},{F(Y(0))}Z\"/>");
            sb.Append(Inv, $"<path class=\"line {css}\" d=\"{line}\"/>");
        }
        else sb.Append(Inv, $"<circle class=\"dot {css}\" cx=\"{F(X(0))}\" cy=\"{F(Y(points[0].Value))}\" r=\"4\"/>");

        foreach (var i in LabelSlots(points.Count, 7))
            sb.Append(Inv, $"<text class=\"tick\" x=\"{F(X(i))}\" y=\"{height - 6}\" text-anchor=\"{(i == 0 ? "start" : i == points.Count - 1 ? "end" : "middle")}\">{E(points[i].Label)}</text>");

        var band = points.Count == 1 ? plotW : plotW / (double)(points.Count - 1);
        for (var i = 0; i < points.Count; i++)
            sb.Append(Inv, $"<rect class=\"hit\" x=\"{F(X(i) - band / 2)}\" y=\"{top}\" width=\"{F(band)}\" height=\"{plotH}\" data-tip=\"{E(points[i].Label)}: {E(Fmt.N((long)points[i].Value))} {E(noun)}\"/>");
        sb.Append("</svg>");
        return new HtmlString(sb.ToString());
    }

    /// <summary>Plain columns: magnitudes to compare across a few categories.</summary>
    public static IHtmlContent Columns(IReadOnlyList<(string Label, double Value)> points, string noun, string label, int height = 170, string css = "c1", int everyNthLabel = 1)
    {
        const int w = 720, left = 46, top = 10, bottom = 24;
        if (points.Count == 0) return Empty();
        var max = NiceMax(points.Max(p => p.Value));
        var plotW = w - left - 6;
        var plotH = height - top - bottom;
        var slot = plotW / (double)points.Count;
        var bar = Math.Max(2, Math.Min(46, slot - Math.Max(2, slot * 0.22)));

        var sb = new StringBuilder();
        sb.Append(Inv, $"<svg class=\"chart\" viewBox=\"0 0 {w} {height}\" role=\"img\" aria-label=\"{E(label)}\">");
        Frame(sb, w, height, left, top, bottom, max, "", 3);
        for (var i = 0; i < points.Count; i++)
        {
            var x = left + slot * i + (slot - bar) / 2;
            var hgt = plotH * points[i].Value / max;
            if (hgt > 0)
                sb.Append(Inv, $"<path class=\"bar {css}\" d=\"{RoundedTop(x, top + plotH - hgt, bar, hgt, Math.Min(4, bar / 2))}\"/>");
            if (i % everyNthLabel == 0)
                sb.Append(Inv, $"<text class=\"tick\" x=\"{F(x + bar / 2)}\" y=\"{height - 6}\" text-anchor=\"middle\">{E(points[i].Label)}</text>");
            sb.Append(Inv, $"<rect class=\"hit\" x=\"{F(left + slot * i)}\" y=\"{top}\" width=\"{F(slot)}\" height=\"{plotH}\" data-tip=\"{E(points[i].Label)}: {E(Fmt.N((long)points[i].Value))} {E(noun)}\"/>");
        }
        sb.Append("</svg>");
        return new HtmlString(sb.ToString());
    }

    private static string RoundedTop(double x, double y, double w, double h, double r)
    {
        r = Math.Min(r, h);
        return string.Create(Inv, $"M{F(x)},{F(y + h)}V{F(y + r)}Q{F(x)},{F(y)} {F(x + r)},{F(y)}H{F(x + w - r)}Q{F(x + w)},{F(y)} {F(x + w)},{F(y + r)}V{F(y + h)}Z");
    }

    /// <summary>Stacked columns: how a whole splits into named parts, period by period. Needs a legend beside it.</summary>
    public static IHtmlContent Stacked(IReadOnlyList<string> labels, IReadOnlyList<Series> series, string noun, string label, int height = 230)
    {
        const int w = 720, left = 46, top = 10, bottom = 24;
        if (labels.Count == 0) return Empty();
        var totals = labels.Select((_, i) => series.Sum(s => s.Values[i])).ToList();
        var max = NiceMax(totals.Max());
        var plotW = w - left - 6;
        var plotH = height - top - bottom;
        var slot = plotW / (double)labels.Count;
        var bar = Math.Max(3, Math.Min(40, slot - Math.Max(2, slot * 0.2)));

        var sb = new StringBuilder();
        sb.Append(Inv, $"<svg class=\"chart\" viewBox=\"0 0 {w} {height}\" role=\"img\" aria-label=\"{E(label)}\">");
        Frame(sb, w, height, left, top, bottom, max, "");
        var slots = LabelSlots(labels.Count, 8).ToHashSet();
        for (var i = 0; i < labels.Count; i++)
        {
            var x = left + slot * i + (slot - bar) / 2;
            var y = (double)(top + plotH);
            foreach (var s in series)
            {
                var v = s.Values[i];
                if (v <= 0) continue;
                var hgt = plotH * v / max;
                y -= hgt;
                var share = totals[i] <= 0 ? 0 : 100 * v / totals[i];
                // A 2px surface gap between stacked segments, taken from the top of each.
                sb.Append(Inv, $"<rect class=\"seg {s.Css}\" x=\"{F(x)}\" y=\"{F(y + (hgt > 3 ? 2 : 0))}\" width=\"{F(bar)}\" height=\"{F(Math.Max(1, hgt - (hgt > 3 ? 2 : 0)))}\" rx=\"1.5\" data-tip=\"{E(labels[i])} · {E(s.Name)}: {E(Fmt.N((long)v))} {E(noun)} ({F(Math.Round(share))}%)\"/>");
            }
            if (slots.Contains(i))
                sb.Append(Inv, $"<text class=\"tick\" x=\"{F(x + bar / 2)}\" y=\"{height - 6}\" text-anchor=\"middle\">{E(labels[i])}</text>");
        }
        sb.Append("</svg>");
        return new HtmlString(sb.ToString());
    }

    /// <summary>Two opposed measures per period (joined above the line, left below).</summary>
    public static IHtmlContent Diverging(IReadOnlyList<string> labels, IReadOnlyList<double> up, IReadOnlyList<double> down, string upNoun, string downNoun, string label, int height = 190)
    {
        const int w = 720, left = 46, top = 10, bottom = 24;
        if (labels.Count == 0) return Empty();
        var max = NiceMax(Math.Max(up.DefaultIfEmpty(0).Max(), down.DefaultIfEmpty(0).Max()));
        var plotW = w - left - 6;
        var plotH = height - top - bottom;
        var mid = top + plotH / 2.0;
        var slot = plotW / (double)labels.Count;
        var bar = Math.Max(3, Math.Min(34, slot - Math.Max(2, slot * 0.25)));

        var sb = new StringBuilder();
        sb.Append(Inv, $"<svg class=\"chart\" viewBox=\"0 0 {w} {height}\" role=\"img\" aria-label=\"{E(label)}\">");
        foreach (var (v, y) in new[] { (max, (double)top), (0, mid), (max, (double)(top + plotH)) })
        {
            sb.Append(Inv, $"<line class=\"{(v == 0 ? "axis" : "grid")}\" x1=\"{left}\" x2=\"{w - 6}\" y1=\"{F(y)}\" y2=\"{F(y)}\"/>");
            sb.Append(Inv, $"<text class=\"tick\" x=\"{left - 6}\" y=\"{F(y + 3.5)}\" text-anchor=\"end\">{E(Fmt.Compact(v))}</text>");
        }
        var slots = LabelSlots(labels.Count, 8).ToHashSet();
        for (var i = 0; i < labels.Count; i++)
        {
            var x = left + slot * i + (slot - bar) / 2;
            var hu = plotH / 2.0 * up[i] / max;
            var hd = plotH / 2.0 * down[i] / max;
            if (hu > 0) sb.Append(Inv, $"<path class=\"bar pos\" d=\"{RoundedTop(x, mid - hu - 1, bar, hu, Math.Min(3, bar / 2))}\"/>");
            if (hd > 0) sb.Append(Inv, $"<rect class=\"bar neg\" x=\"{F(x)}\" y=\"{F(mid + 1)}\" width=\"{F(bar)}\" height=\"{F(hd)}\" rx=\"2\"/>");
            if (slots.Contains(i))
                sb.Append(Inv, $"<text class=\"tick\" x=\"{F(x + bar / 2)}\" y=\"{height - 6}\" text-anchor=\"middle\">{E(labels[i])}</text>");
            sb.Append(Inv, $"<rect class=\"hit\" x=\"{F(left + slot * i)}\" y=\"{top}\" width=\"{F(slot)}\" height=\"{plotH}\" data-tip=\"{E(labels[i])}: {F(up[i])} {E(upNoun)}, {F(down[i])} {E(downNoun)}\"/>");
        }
        sb.Append("</svg>");
        return new HtmlString(sb.ToString());
    }

    /// <summary>A percentage (or score) per period as a line with markers.</summary>
    public static IHtmlContent Trend(IReadOnlyList<(string Label, double Value)> points, string unit, string label, double? fixedMax = 100, int height = 150, string css = "c1")
    {
        const int w = 720, left = 46, top = 10, bottom = 24;
        if (points.Count == 0) return Empty();
        var max = fixedMax ?? NiceMax(points.Max(p => p.Value));
        var plotW = w - left - 14;
        var plotH = height - top - bottom;
        double X(int i) => points.Count == 1 ? left + plotW / 2.0 : left + 6 + plotW * i / (double)(points.Count - 1);
        double Y(double v) => top + plotH - plotH * Math.Min(v, max) / max;

        var sb = new StringBuilder();
        sb.Append(Inv, $"<svg class=\"chart\" viewBox=\"0 0 {w} {height}\" role=\"img\" aria-label=\"{E(label)}\">");
        Frame(sb, w, height, left, top, bottom, max, unit, 2);
        if (points.Count > 1)
        {
            var line = new StringBuilder();
            for (var i = 0; i < points.Count; i++) line.Append(Inv, $"{(i == 0 ? "M" : "L")}{F(X(i))},{F(Y(points[i].Value))}");
            sb.Append(Inv, $"<path class=\"line {css}\" d=\"{line}\"/>");
        }
        var slots = LabelSlots(points.Count, 8).ToHashSet();
        var band = points.Count == 1 ? plotW : plotW / (double)(points.Count - 1);
        for (var i = 0; i < points.Count; i++)
        {
            sb.Append(Inv, $"<circle class=\"dot {css}\" cx=\"{F(X(i))}\" cy=\"{F(Y(points[i].Value))}\" r=\"4\"/>");
            if (slots.Contains(i))
                sb.Append(Inv, $"<text class=\"tick\" x=\"{F(X(i))}\" y=\"{height - 6}\" text-anchor=\"middle\">{E(points[i].Label)}</text>");
            sb.Append(Inv, $"<rect class=\"hit\" x=\"{F(X(i) - band / 2)}\" y=\"{top}\" width=\"{F(band)}\" height=\"{plotH}\" data-tip=\"{E(points[i].Label)}: {F(Math.Round(points[i].Value, 1))}{E(unit)}\"/>");
        }
        sb.Append("</svg>");
        return new HtmlString(sb.ToString());
    }

    /// <summary>Weekday by hour, in each author's local time.</summary>
    public static IHtmlContent PunchCard(int[][] grid)
    {
        if (grid.Length != 7) return Empty();
        const int cell = 25, gap = 3, left = 36, top = 16;
        string[] days = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];
        var max = Math.Max(1, grid.Max(r => r.Max()));
        var w = left + 24 * (cell + gap);
        var h = top + 7 * (cell - 5 + gap) + 4;
        var sb = new StringBuilder();
        sb.Append(Inv, $"<svg class=\"chart heat\" viewBox=\"0 0 {w} {h}\" role=\"img\" aria-label=\"Commits by weekday and hour\">");
        for (var hour = 0; hour < 24; hour += 3)
            sb.Append(Inv, $"<text class=\"tick\" x=\"{left + hour * (cell + gap) + cell / 2}\" y=\"10\" text-anchor=\"middle\">{hour:00}</text>");
        for (var d = 0; d < 7; d++)
        {
            var y = top + d * (cell - 5 + gap);
            sb.Append(Inv, $"<text class=\"tick\" x=\"{left - 8}\" y=\"{y + 14}\" text-anchor=\"end\">{days[d]}</text>");
            for (var hour = 0; hour < 24; hour++)
            {
                var v = grid[d][hour];
                var level = v == 0 ? 0 : Math.Clamp((int)Math.Ceiling(5.0 * v / max), 1, 5);
                sb.Append(Inv, $"<rect class=\"h{level}\" x=\"{left + hour * (cell + gap)}\" y=\"{y}\" width=\"{cell}\" height=\"{cell - 5}\" rx=\"4\" data-tip=\"{days[d]} {hour:00}:00 · {E(Fmt.N(v))} commits\"/>");
            }
        }
        sb.Append("</svg>");
        return new HtmlString(sb.ToString());
    }

    /// <summary>A year of days, one column per week starting on Monday.</summary>
    public static IHtmlContent Calendar(IReadOnlyList<(string Date, int Commits)> days)
    {
        if (days.Count == 0) return Empty();
        const int cell = 11, gap = 2, left = 28, top = 16;
        var weeks = (int)Math.Ceiling(days.Count / 7.0);
        var sorted = days.Where(d => d.Commits > 0).Select(d => d.Commits).OrderBy(v => v).ToList();
        var cap = sorted.Count == 0 ? 1 : Math.Max(1, sorted[(int)(0.95 * (sorted.Count - 1))]);
        var w = left + weeks * (cell + gap);
        var h = top + 7 * (cell + gap);
        var sb = new StringBuilder();
        sb.Append(Inv, $"<svg class=\"chart heat\" viewBox=\"0 0 {w} {h}\" role=\"img\" aria-label=\"Commits per day over the last year of activity\">");
        sb.Append(Inv, $"<text class=\"tick\" x=\"{left - 6}\" y=\"{top + 9}\" text-anchor=\"end\">Mon</text><text class=\"tick\" x=\"{left - 6}\" y=\"{top + 3 * (cell + gap) + 9}\" text-anchor=\"end\">Thu</text><text class=\"tick\" x=\"{left - 6}\" y=\"{top + 6 * (cell + gap) + 9}\" text-anchor=\"end\">Sun</text>");
        var lastMonth = "";
        var lastLabelWeek = -4;
        for (var i = 0; i < days.Count; i++)
        {
            var week = i / 7;
            var day = i % 7;
            var month = days[i].Date.Length >= 7 ? days[i].Date[..7] : "";
            if (day == 0 && month != lastMonth)
            {
                if (week < weeks - 2 && week - lastLabelWeek >= 3)
                {
                    sb.Append(Inv, $"<text class=\"tick\" x=\"{left + week * (cell + gap)}\" y=\"10\">{E(Fmt.MonthLabel(month)[..3])}</text>");
                    lastLabelWeek = week;
                }
                lastMonth = month;
            }
            var v = days[i].Commits;
            var level = v == 0 ? 0 : Math.Clamp((int)Math.Ceiling(5.0 * Math.Min(v, cap) / cap), 1, 5);
            sb.Append(Inv, $"<rect class=\"h{level}\" x=\"{left + week * (cell + gap)}\" y=\"{top + day * (cell + gap)}\" width=\"{cell}\" height=\"{cell}\" rx=\"2.5\" data-tip=\"{E(days[i].Date)} · {v} commits\"/>");
        }
        sb.Append("</svg>");
        return new HtmlString(sb.ToString());
    }

    /// <summary>A word-sized trend with no axes.</summary>
    public static IHtmlContent Spark(IReadOnlyList<int> values, int width = 96, int height = 22)
    {
        if (values.Count < 2 || values.All(v => v == 0)) return new HtmlString($"<svg class=\"spark\" width=\"{width}\" height=\"{height}\" aria-hidden=\"true\"></svg>");
        var max = Math.Max(1, values.Max());
        var sb = new StringBuilder();
        sb.Append(Inv, $"<svg class=\"spark\" width=\"{width}\" height=\"{height}\" viewBox=\"0 0 {width} {height}\" aria-hidden=\"true\"><path d=\"");
        for (var i = 0; i < values.Count; i++)
            sb.Append(Inv, $"{(i == 0 ? "M" : "L")}{F(1 + (width - 2) * i / (double)(values.Count - 1))},{F(height - 2 - (height - 4) * values[i] / (double)max)}");
        sb.Append("\"/></svg>");
        return new HtmlString(sb.ToString());
    }

    /// <summary>Hotspots: how often a file changes against how big it is, both on log scales.</summary>
    public static IHtmlContent Scatter(IReadOnlyList<(string Label, double X, double Y, string Tip)> points, string xLabel, string yLabel, string label, int height = 300)
    {
        const int w = 720, left = 54, top = 12, bottom = 36;
        if (points.Count == 0) return Empty();
        var plotW = w - left - 16;
        var plotH = height - top - bottom;
        double minX = Math.Log10(Math.Max(1, points.Min(p => p.X))), maxX = Math.Log10(Math.Max(2, points.Max(p => p.X)) * 1.15);
        double minY = Math.Log10(Math.Max(1, points.Min(p => p.Y)) * 0.8), maxY = Math.Log10(Math.Max(2, points.Max(p => p.Y)) * 1.25);
        if (maxX - minX < 0.3) { minX -= 0.2; maxX += 0.2; }
        if (maxY - minY < 0.3) { minY -= 0.2; maxY += 0.2; }
        double X(double v) => left + plotW * (Math.Log10(Math.Max(1, v)) - minX) / (maxX - minX);
        double Y(double v) => top + plotH - plotH * (Math.Log10(Math.Max(1, v)) - minY) / (maxY - minY);

        var sb = new StringBuilder();
        sb.Append(Inv, $"<svg class=\"chart\" viewBox=\"0 0 {w} {height}\" role=\"img\" aria-label=\"{E(label)}\">");
        foreach (var t in LogTicks(minY, maxY))
        {
            sb.Append(Inv, $"<line class=\"grid\" x1=\"{left}\" x2=\"{w - 6}\" y1=\"{F(Y(t))}\" y2=\"{F(Y(t))}\"/>");
            sb.Append(Inv, $"<text class=\"tick\" x=\"{left - 6}\" y=\"{F(Y(t) + 3.5)}\" text-anchor=\"end\">{E(Fmt.Compact(t))}</text>");
        }
        foreach (var t in LogTicks(minX, maxX))
            sb.Append(Inv, $"<text class=\"tick\" x=\"{F(X(t))}\" y=\"{height - 20}\" text-anchor=\"middle\">{E(Fmt.Compact(t))}</text>");
        sb.Append(Inv, $"<text class=\"axis-title\" x=\"{left + plotW / 2}\" y=\"{height - 4}\" text-anchor=\"middle\">{E(xLabel)}</text>");
        sb.Append(Inv, $"<text class=\"axis-title\" transform=\"translate(12 {top + plotH / 2}) rotate(-90)\" text-anchor=\"middle\">{E(yLabel)}</text>");
        for (var i = points.Count - 1; i >= 0; i--)
        {
            var p = points[i];
            sb.Append(Inv, $"<circle class=\"bubble{(i < 3 ? " top" : "")}\" cx=\"{F(X(p.X))}\" cy=\"{F(Y(p.Y))}\" r=\"{(i < 3 ? 7 : 5)}\" data-tip=\"{E(p.Tip)}\" tabindex=\"0\"/>");
        }
        for (var i = 0; i < Math.Min(3, points.Count); i++)
        {
            var p = points[i];
            var right = X(p.X) > left + plotW * 0.7;
            sb.Append(Inv, $"<text class=\"direct\" x=\"{F(X(p.X) + (right ? -11 : 11))}\" y=\"{F(Y(p.Y) + 4)}\" text-anchor=\"{(right ? "end" : "start")}\">{E(p.Label)}</text>");
        }
        sb.Append("</svg>");
        return new HtmlString(sb.ToString());
    }

    private static IEnumerable<double> LogTicks(double minLog, double maxLog)
    {
        for (var e = (int)Math.Floor(minLog); e <= (int)Math.Ceiling(maxLog); e++)
            foreach (var m in new[] { 1, 3 })
            {
                var v = m * Math.Pow(10, e);
                if (Math.Log10(v) >= minLog && Math.Log10(v) <= maxLog) yield return v;
            }
    }

    /// <summary>The repository's fingerprint: its whole life as a ring of 48 spokes, long where it was busy.</summary>
    public static IHtmlContent Fingerprint(IReadOnlyList<int> slices, int size = 132)
    {
        var c = size / 2.0;
        var sb = new StringBuilder();
        sb.Append(Inv, $"<svg class=\"fingerprint\" width=\"{size}\" height=\"{size}\" viewBox=\"0 0 {size} {size}\" role=\"img\" aria-label=\"Activity fingerprint: one spoke per slice of the repository's life\">");
        sb.Append(Inv, $"<circle class=\"ring\" cx=\"{F(c)}\" cy=\"{F(c)}\" r=\"{F(size * 0.2)}\"/>");
        for (var i = 0; i < slices.Count; i++)
        {
            var angle = 2 * Math.PI * i / slices.Count - Math.PI / 2;
            var r0 = size * 0.24;
            var r1 = r0 + 2 + (size * 0.24) * slices[i] / 9.0;
            sb.Append(Inv, $"<line class=\"spoke s{Math.Min(9, slices[i])}\" x1=\"{F(c + r0 * Math.Cos(angle))}\" y1=\"{F(c + r0 * Math.Sin(angle))}\" x2=\"{F(c + r1 * Math.Cos(angle))}\" y2=\"{F(c + r1 * Math.Sin(angle))}\"/>");
        }
        sb.Append("</svg>");
        return new HtmlString(sb.ToString());
    }

    private static IHtmlContent Empty() => new HtmlString("<p class=\"empty\">Not enough data to draw this.</p>");
}
