using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ArkRepoTracer.Services;

public enum BadgeLayout { Horizontal, Vertical }

/// <summary>
/// What a badge address asked for: <c>?layout=vertical&amp;size=l</c>. A value that is not understood falls back
/// to the default, so a mistyped address still shows a badge.
/// </summary>
public sealed record BadgeOptions(BadgeLayout Layout, double Scale)
{
    public const double MinScale = 0.6, MaxScale = 4;

    public static readonly BadgeOptions Default = new(BadgeLayout.Horizontal, 1);

    /// <summary>The side a pixel size sets, at scale 1: the height of a horizontal badge, the width of a vertical one.</summary>
    public static int BaseSide(BadgeLayout layout) => layout == BadgeLayout.Vertical ? BadgeRenderer.CardWidth : BadgeRenderer.PillHeight;

    /// <summary>The pixel sizes a layout accepts. Anything outside is brought to the nearest end.</summary>
    public static (int Min, int Max) PixelRange(BadgeLayout layout) =>
        ((int)Math.Ceiling(BaseSide(layout) * MinScale), (int)Math.Floor(BaseSide(layout) * MaxScale));

    /// <summary><paramref name="size"/> is s, m, l or xl, or a number of pixels (with or without "px").</summary>
    public static BadgeOptions Parse(string? layout, string? size)
    {
        var l = string.Equals(layout?.Trim(), "vertical", StringComparison.OrdinalIgnoreCase) ? BadgeLayout.Vertical : BadgeLayout.Horizontal;
        var text = (size ?? "").Trim().ToLowerInvariant();
        if (text.EndsWith("px", StringComparison.Ordinal)) text = text[..^2];
        var scale = text switch
        {
            "s" => 0.8,
            "l" => 1.4,
            "xl" => 2.0,
            _ when double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var px) && double.IsFinite(px) && px > 0 => px / BaseSide(l),
            _ => 1.0,
        };
        return new BadgeOptions(l, Math.Clamp(scale, MinScale, MaxScale));
    }
}

/// <summary>A drawn badge: the SVG, the size it asks to be shown at, and the sentence a screen reader gets.</summary>
public sealed record BadgeImage(string Svg, int Width, int Height, string Label);

/// <summary>
/// Draws the badge of a report as a self-contained SVG: no fonts, images or styles are fetched, so it survives
/// the image proxies that READMEs are served through. Two shapes: a pill for a row of badges, and a card that
/// also names the repository and the day it was traced. Both show the grade on a seal.
/// <para>
/// The badge of a repository that needed a credential carries a small padlock and never names the repository:
/// its address is a random key, and the image gives nothing away that the address does not.
/// </para>
/// </summary>
public sealed partial class BadgeRenderer
{
    public const int PillHeight = 20, CardWidth = 132, CardHeight = 174;

    // ARK Harbour, Harbour Light. A badge is an image on someone else's page, so it cannot read tokens.css.
    private const string Deep = "#142b33", Sand = "#eee8dc", Canvas = "#fffdf8", Ink2 = "#2b4249", Muted = "#5b6e6f";
    private const string Fonts = "Verdana,Geneva,DejaVu Sans,sans-serif";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // The seal of the card, drawn around its own centre: a scalloped disc, and one ribbon tail hanging from its top edge.
    private static readonly string SealEdge = Scallops(23, 18);
    private const string SealRibbon = "M-5.5,0h11v24l-5.5,-4.5l-5.5,4.5Z";

    // The same seal at the size of a pill: there is no room for ribbons in twenty pixels.
    private static readonly string PillSealEdge = Scallops(7.5, 12);

    /// <summary>What a private badge says where a public one names its repository.</summary>
    public const string PrivateName = "Private repository";

    /// <summary>The ARK glyph's two halves, recoloured for a Deep Harbour ground. Empty when the brand file is missing.</summary>
    private readonly string _glyph;

    public BadgeRenderer(IWebHostEnvironment env) : this(ReadGlyph(env)) { }

    /// <param name="glyphSvg">The contents of <c>brand/glyph.svg</c>, or null to draw badges without the mark.</param>
    internal BadgeRenderer(string? glyphSvg)
    {
        var sb = new StringBuilder();
        foreach (Match m in GlyphPath().Matches(glyphSvg ?? ""))
        {
            // On the dark ground the mark takes its Harbour Night halves, as the app icon does.
            var fill = m.Groups[1].Value.ToLowerInvariant() switch { "#618f8b" => "#8fbfae", "#193944" => Sand, _ => "#8fbfae" };
            sb.Append(Inv, $"<path fill=\"{fill}\" d=\"{m.Groups[2].Value}\"/>");
        }
        _glyph = sb.ToString();
    }

    private static string? ReadGlyph(IWebHostEnvironment env)
    {
        try
        {
            var file = env.WebRootFileProvider.GetFileInfo("brand/glyph.svg");
            if (!file.Exists) return null;
            using var reader = new StreamReader(file.CreateReadStream());
            return reader.ReadToEnd();
        }
        catch (IOException) { return null; }
    }

    /// <summary>
    /// "ARK score: A, 85 out of 100 (rule book v2)": the alt text of a badge, wherever it is embedded. It names the
    /// rule book that scored it, and says so when checks could not be measured, so two badges that look alike but were
    /// scored differently read differently. A report from before rule books had versions says nothing of one.
    /// </summary>
    public static string Label(ReportCard? card)
    {
        if (card is null) return "ARK score: not traced";
        var label = $"ARK score: {Grade(card)}, {Score(card)} out of 100";
        if (card.Rules <= 0) return label;
        return label + $" (rule book v{card.Rules}" + (card.Unmeasured > 0 ? $"; {Fmt.Count(card.Unmeasured, "check")} not measured)" : ")");
    }

    public BadgeImage Render(ReportCard? card, BadgeOptions options)
    {
        var (svg, width, height) = options.Layout == BadgeLayout.Vertical ? Card(card, options.Scale) : Pill(card, options.Scale);
        return new BadgeImage(svg, width, height, Label(card));
    }

    // ---------- the pill: [mark] ARK score | (A) 85/100, the grade on a small seal ----------

    private (string, int, int) Pill(ReportCard? card, double scale)
    {
        const string label = "ARK score";
        var locked = IsPrivate(card);
        var tone = Tone(card);
        var value = card is null ? "not traced" : $"{Score(card)}/100";
        var labelWidth = TextWidth(label, 11, false);
        var valueWidth = TextWidth(value, 11, true);
        var labelX = _glyph.Length > 0 ? 24 : 7;
        var left = Math.Ceiling(labelX + labelWidth + 6 + (locked ? 12 : 0));
        // A traced repository has its seal before the score; "not traced" stands alone.
        var valueX = card is null ? 7 : 24;
        var right = Math.Ceiling(valueX + valueWidth + 7);
        var width = left + right;

        var sb = Open(width, PillHeight, scale, Title(card));
        sb.Append(Inv, $"<clipPath id=\"r\"><rect width=\"{width:0.##}\" height=\"20\" rx=\"4\"/></clipPath>");
        sb.Append(Inv, $"<g clip-path=\"url(#r)\"><rect width=\"{left:0.##}\" height=\"20\" fill=\"{Deep}\"/><rect x=\"{left:0.##}\" width=\"{right:0.##}\" height=\"20\" fill=\"{tone}\"/></g>");
        if (_glyph.Length > 0) sb.Append("<g transform=\"translate(6 3) scale(0.014)\">").Append(_glyph).Append("</g>");
        if (locked) Padlock(sb, labelX + labelWidth + 5, 4.6, Sand, 0.8);
        sb.Append(Inv, $"<g font-family=\"{Fonts}\" font-size=\"11\">");
        sb.Append(Inv, $"<text x=\"{labelX}\" y=\"14\" fill=\"{Sand}\" textLength=\"{labelWidth:0.#}\">{label}</text>");
        if (card is not null)
        {
            // On the tone the seal is turned inside out: a white disc, and the grade in the tone.
            var grade = Grade(card);
            var raised = grade.Length > 1 ? string.Create(Inv, $"<tspan font-size=\"6.5\" dy=\"-3.2\">{Xml(grade[1..])}</tspan>") : "";
            sb.Append(Inv, $"<g transform=\"translate({left + 12.5:0.##} 10)\"><path d=\"{PillSealEdge}\" fill=\"#fff\"/>");
            sb.Append(Inv, $"<circle r=\"6.2\" fill=\"none\" stroke=\"{tone}\" stroke-opacity=\"0.5\" stroke-width=\"0.7\"/>");
            sb.Append(Inv, $"<text y=\"3.7\" text-anchor=\"middle\" font-size=\"{(grade.Length > 1 ? 9 : 10)}\" font-weight=\"bold\" fill=\"{tone}\">{Xml(grade[..1])}{raised}</text></g>");
        }
        sb.Append(Inv, $"<text x=\"{left + valueX:0.##}\" y=\"14\" fill=\"#fff\" font-weight=\"bold\" textLength=\"{valueWidth:0.#}\">{Xml(value)}</text>");
        sb.Append("</g></svg>");
        return (sb.ToString(), Px(width, scale), Px(PillHeight, scale));
    }

    // ---------- the card: mark, the grade on a seal, score out of 100, a meter, the repository, the day ----------

    private (string, int, int) Card(ReportCard? card, double scale)
    {
        const int w = CardWidth, h = CardHeight, mid = w / 2;
        var tone = Tone(card);

        var sb = Open(w, h, scale, Title(card));
        sb.Append(Inv, $"<clipPath id=\"r\"><rect width=\"{w}\" height=\"{h}\" rx=\"10\"/></clipPath>");
        sb.Append(Inv, $"<g clip-path=\"url(#r)\"><rect width=\"{w}\" height=\"{h}\" fill=\"{Canvas}\"/><rect width=\"{w}\" height=\"30\" fill=\"{Deep}\"/></g>");
        // A hairline, so the card keeps its edge on a white page as well as on a dark one.
        sb.Append(Inv, $"<rect x=\"0.5\" y=\"0.5\" width=\"{w - 1}\" height=\"{h - 1}\" rx=\"9.5\" fill=\"none\" stroke=\"{Deep}\" stroke-opacity=\"0.2\"/>");
        sb.Append(Inv, $"<g font-family=\"{Fonts}\">");

        // Header: the mark and "ARK score", centred as one group.
        const string label = "ARK score";
        var labelWidth = TextWidth(label, 11, true);
        var markWidth = _glyph.Length > 0 ? 16 + 5 : 0;
        var start = (w - markWidth - labelWidth) / 2;
        if (_glyph.Length > 0) sb.Append(Inv, $"<g transform=\"translate({start:0.##} 7) scale(0.016)\">").Append(_glyph).Append("</g>");
        sb.Append(Inv, $"<text x=\"{start + markWidth:0.##}\" y=\"19\" font-size=\"11\" font-weight=\"bold\" fill=\"{Sand}\" textLength=\"{labelWidth:0.#}\">{label}</text>");

        // The grade, on a seal in its tone. A repository that was never traced has earned no ribbons.
        if (card is null) Seal(sb, mid, 66, tone, "?", ribbons: false);
        else Seal(sb, mid, 61, tone, Grade(card), ribbons: true);

        if (card is null)
        {
            sb.Append(Inv, $"<text x=\"{mid}\" y=\"119\" text-anchor=\"middle\" font-size=\"12\" font-weight=\"bold\" fill=\"{Deep}\">not traced</text>");
            sb.Append(Inv, $"<rect x=\"16\" y=\"129\" width=\"100\" height=\"6\" rx=\"3\" fill=\"{Sand}\"/>");
        }
        else
        {
            var score = Score(card);
            sb.Append(Inv, $"<text x=\"{mid}\" y=\"120\" text-anchor=\"middle\" fill=\"{Deep}\"><tspan font-size=\"20\" font-weight=\"bold\">{score}</tspan><tspan dx=\"3\" font-size=\"11\" fill=\"{Muted}\">/ 100</tspan></text>");
            sb.Append(Inv, $"<rect x=\"16\" y=\"129\" width=\"100\" height=\"6\" rx=\"3\" fill=\"{Sand}\"/>");
            if (score > 0) sb.Append(Inv, $"<rect x=\"16\" y=\"129\" width=\"{Math.Max(score, 6)}\" height=\"6\" rx=\"3\" fill=\"{tone}\"/>");

            const double room = w - 20;
            if (IsPrivate(card))
            {
                // No name: a padlock and two words, centred as one group.
                var words = TextWidth(PrivateName, 10, false);
                var from = (w - 11 - words) / 2;
                Padlock(sb, from, 142.4, Ink2, 0.75);
                sb.Append(Inv, $"<text x=\"{from + 11:0.##}\" y=\"152\" font-size=\"10\" fill=\"{Ink2}\" textLength=\"{words:0.#}\">{PrivateName}</text>");
            }
            else
            {
                var name = Fit(card.Name, 10, room);
                var nameWidth = TextWidth(name, 10, false);
                // A long name is pinned to its estimated width, so a wider fallback font cannot push it past the edge.
                var pin = nameWidth > room * 0.8 ? string.Create(Inv, $" textLength=\"{Math.Min(nameWidth, room):0.#}\" lengthAdjust=\"spacingAndGlyphs\"") : "";
                sb.Append(Inv, $"<text x=\"{mid}\" y=\"152\" text-anchor=\"middle\" font-size=\"10\" fill=\"{Ink2}\"{pin}>{Xml(name)}</text>");
            }
            sb.Append(Inv, $"<text x=\"{mid}\" y=\"165\" text-anchor=\"middle\" font-size=\"9\" fill=\"{Muted}\">Traced {Fmt.Date(card.GeneratedAt)}</text>");
        }
        sb.Append("</g></svg>");
        return (sb.ToString(), Px(w, scale), Px(h, scale));
    }

    // ---------- the script: one tag that puts the linked badge where it stands ----------

    /// <summary>
    /// What <c>…/ark-badge.js</c> answers. It finds the two addresses it needs from its own (the image beside
    /// it, and the repository's folder above it), so it works on any host and under any path base, and it writes
    /// nothing into the page but one image and its link.
    /// </summary>
    public static string EmbedScript(BadgeImage image, bool linked)
    {
        // The default encoder escapes <, >, & and quotes, so the data cannot close the script or the string.
        var data = JsonSerializer.Serialize(new { alt = image.Label, w = image.Width, h = image.Height, linked });
        return $$"""
            /* ARK Repo Tracer: puts the badge of a repository, linked to its newest report, where this script tag stands. */
            (function () {
              "use strict";
              var d = {{data}};
              var s = document.currentScript;
              var own = /\/ark-badge\.js(?=$|[?#])/;
              if (!s || !s.parentNode || !own.test(s.src)) return;
              var img = document.createElement("img");
              img.src = s.src.replace(own, "/ark-badge.svg");
              img.alt = d.alt;
              img.width = d.w;
              img.height = d.h;
              img.style.border = "0";
              img.style.verticalAlign = "middle";
              var node = img;
              if (d.linked) {
                node = document.createElement("a");
                node.href = s.src.replace(/\/ark-badge\.js(?:[?#].*)?$/, "");
                node.target = "_blank";
                node.rel = "noopener";
                node.appendChild(img);
              }
              s.parentNode.insertBefore(node, s);
            })();

            """;
    }

    // ---------- parts ----------

    /// <summary>
    /// The seal a grade is shown on, as on a certificate: a scalloped disc with two rings and the grade inside,
    /// over two ribbon tails. It says "this was measured" in a way a letter on a square does not.
    /// </summary>
    private static void Seal(StringBuilder sb, int cx, int cy, string tone, string grade, bool ribbons)
    {
        sb.Append(Inv, $"<g transform=\"translate({cx} {cy})\">");
        if (ribbons)
        {
            // Each tail is the tone with Deep Harbour laid over it, so it reads as the darker back of the ribbon.
            foreach (var (x, turn) in new[] { (-9, 16), (9, -16) })
                sb.Append(Inv, $"<g transform=\"translate({x} 12) rotate({turn})\"><path d=\"{SealRibbon}\" fill=\"{tone}\"/><path d=\"{SealRibbon}\" fill=\"{Deep}\" fill-opacity=\"0.32\"/></g>");
        }
        sb.Append(Inv, $"<path d=\"{SealEdge}\" fill=\"{tone}\"/>");
        sb.Append("<circle r=\"19.2\" fill=\"none\" stroke=\"#fff\" stroke-opacity=\"0.85\"/>");
        // A ring of dots: dashes of no length, drawn with round ends.
        sb.Append("<circle r=\"16.6\" fill=\"none\" stroke=\"#fff\" stroke-opacity=\"0.55\" stroke-width=\"1.1\" stroke-dasharray=\"0.01 2.6\" stroke-linecap=\"round\"/>");
        // "A+" keeps its letter at full size and raises the plus, so every grade fills the seal alike.
        var raised = grade.Length > 1 ? string.Create(Inv, $"<tspan font-size=\"12\" dy=\"-7\">{Xml(grade[1..])}</tspan>") : "";
        sb.Append(Inv, $"<text y=\"7.6\" text-anchor=\"middle\" font-size=\"21\" font-weight=\"bold\" fill=\"#fff\">{Xml(grade[..1])}{raised}</text>");
        sb.Append("</g>");
    }

    /// <summary>A small padlock, about 8 by 10, with its top left corner at x,y: the mark of a private repository's badge.</summary>
    private static void Padlock(StringBuilder sb, double x, double y, string colour, double opacity)
    {
        sb.Append(Inv, $"<g transform=\"translate({x:0.##} {y:0.##})\" opacity=\"{opacity:0.##}\">");
        sb.Append(Inv, $"<path d=\"M1.9,4.8V3.1a2.3,2.3 0 0 1 4.6,0V4.8\" fill=\"none\" stroke=\"{colour}\" stroke-width=\"1.2\"/>");
        sb.Append(Inv, $"<rect x=\"0.4\" y=\"4.5\" width=\"7.6\" height=\"5.7\" rx=\"1.3\" fill=\"{colour}\"/></g>");
    }

    /// <summary>A badge at a private key: the repository behind it needed a credential.</summary>
    private static bool IsPrivate(ReportCard? card) => card is not null && ReportAddress.IsPrivateKey(card.RepoKey);

    /// <summary>The outline of a disc whose edge is a run of small arcs, around 0,0.</summary>
    private static string Scallops(double radius, int count)
    {
        var chord = 2 * radius * Math.Sin(Math.PI / count);
        var arc = (chord * 0.62).ToString("0.##", Inv);   // a little flatter than a half circle
        var sb = new StringBuilder();
        for (var i = 0; i <= count; i++)
        {
            var angle = 2 * Math.PI * (i % count) / count;
            sb.Append(i == 0 ? "M" : $"A{arc},{arc} 0 0 1 ");
            sb.Append(Inv, $"{radius * Math.Sin(angle):0.##},{-radius * Math.Cos(angle):0.##}");
        }
        return sb.Append('Z').ToString();
    }

    private static StringBuilder Open(double width, double height, double scale, string title)
    {
        var sb = new StringBuilder(6000);
        sb.Append(Inv, $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{Px(width, scale)}\" height=\"{Px(height, scale)}\" viewBox=\"0 0 {width:0.##} {height:0.##}\" role=\"img\" aria-label=\"{Xml(title)}\">");
        sb.Append(Inv, $"<title>{Xml(title)}</title>");
        return sb;
    }

    private static int Px(double units, double scale) => Math.Max(1, (int)Math.Round(units * scale));

    private static string Title(ReportCard? card) => card is null
        ? "ARK score: not traced. The repository has not been traced here, or its report was deleted."
        : $"ARK score for {(IsPrivate(card) ? "a private repository" : Clean(card.Name))}: {Grade(card)}, {Score(card)} out of 100. Traced {Fmt.Date(card.GeneratedAt)}." +
          (card.Rules > 0 ? $" Rule book v{card.Rules}" + (card.Unmeasured > 0 ? $"; {Fmt.Count(card.Unmeasured, "check")} not measured." : ".") : "");

    private static string Tone(ReportCard? card) => card is null ? Muted : Fmt.GradeTone(card.Grade) switch
    {
        "good" => "#377d5e", "fair" => "#35648c", "warn" => "#a2631a", _ => "#b8463c",
    };

    // A card is read from a file on disk: its text is never trusted to be a grade or a score.
    private static string Grade(ReportCard card) => card.Grade is "A+" or "A" or "B" or "C" or "D" or "F" ? card.Grade : "?";
    private static int Score(ReportCard card) => Math.Clamp(card.Overall, 0, 100);

    private static string Clean(string? text) => new((text ?? "").Where(c => !char.IsControl(c)).ToArray());

    /// <summary>Text for SVG: control characters dropped, everything else encoded.</summary>
    private static string Xml(string text) => WebUtility.HtmlEncode(Clean(text));

    /// <summary>The name cut to the room it has: whole, then without its owner, then shortened with an ellipsis.</summary>
    internal static string Fit(string? name, double size, double room)
    {
        var text = Clean(name).Trim();
        if (TextWidth(text, size, false) <= room) return text;
        var slash = text.LastIndexOf('/');
        if (slash >= 0 && slash < text.Length - 1) text = text[(slash + 1)..];
        if (TextWidth(text, size, false) <= room) return text;
        while (text.Length > 1 && TextWidth(text + "…", size, false) > room)
            text = text[..^(char.IsLowSurrogate(text[^1]) && text.Length > 2 ? 2 : 1)];
        return text.TrimEnd() + "…";
    }

    /// <summary>
    /// An estimate of how wide text is in Verdana, in pixels. It only has to be close: the pill pins each text
    /// to this width, so the badge has the same shape whichever of the fallback fonts draws it.
    /// </summary>
    internal static double TextWidth(string text, double size, bool bold)
    {
        var em = 0.0;
        foreach (var c in text)
        {
            em += c switch
            {
                'i' or 'l' => 0.27,
                ' ' or 'j' or 'f' or '.' or ',' or '·' or '\'' or '!' or '|' => 0.36,
                't' or 'r' or 'I' => 0.42,
                ':' or ';' or '/' or '-' or 'J' or '(' or ')' or '[' or ']' => 0.46,
                'c' or 's' or 'z' => 0.52,
                'a' or 'e' or 'k' or 'v' or 'x' or 'y' or 'F' or 'L' or 'P' or 'T' or 'Y' => 0.6,
                >= '0' and <= '9' or '_' or 'b' or 'd' or 'g' or 'h' or 'n' or 'o' or 'p' or 'q' or 'u' or 'E' => 0.64,
                'D' or 'G' or 'H' or 'N' or 'O' or 'Q' or 'U' => 0.76,
                'w' or '+' or '…' or 'M' => 0.83,
                'm' or 'W' => 0.98,
                >= 'A' and <= 'Z' => 0.69,
                >= '⺀' => 1.0,   // CJK and other full-width scripts
                _ => 0.64,
            };
        }
        return em * size * (bold ? 1.13 : 1);
    }

    [GeneratedRegex("""<path\s+fill="(#[0-9a-fA-F]{6})"\s+d="([MmLlHhVvCcSsQqTtAaZz0-9eE.,\s+-]+)"\s*/>""")]
    private static partial Regex GlyphPath();
}
