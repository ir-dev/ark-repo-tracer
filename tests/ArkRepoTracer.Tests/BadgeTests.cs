using System.Xml.Linq;
using ArkRepoTracer.Services;

namespace ArkRepoTracer.Tests;

public class BadgeTests
{
    private const string Glyph = """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1000 1000">
        <g><path fill="#618f8b" d="M10,10L500,20Z"/><path fill="#193944" d="M20,20L600,30Z"/></g>
        </svg>
        """;

    private static readonly BadgeRenderer Badges = new(Glyph);

    private static ReportCard Card(string name = "acme/fixture", string grade = "A", int overall = 85) =>
        new("github/acme/fixture", "20261205-080000-00000", name, "GitHub", false, grade, overall, 120, 4, new DateTimeOffset(2026, 12, 5, 8, 0, 0, TimeSpan.Zero));

    private static ReportCard PrivateCard(string name = "acme/secret-plans", string grade = "A", int overall = 90) =>
        Card(name, grade, overall) with { RepoKey = "private/0123456789abcdef0123456789abcdef", IsPrivate = true };

    private static int Shapes(string svg, string fill) =>
        XDocument.Parse(svg).Descendants().Count(e => e.Name.LocalName == "path" && (string?)e.Attribute("fill") == fill);

    private static string Text(string svg) => string.Concat(XDocument.Parse(svg).Descendants().Where(e => e.Name.LocalName is "text" or "title").Select(e => e.Value + "\n"));

    [Theory]
    [InlineData(null, null, BadgeLayout.Horizontal, 1.0)]
    [InlineData("horizontal", "m", BadgeLayout.Horizontal, 1.0)]
    [InlineData("VERTICAL", "L", BadgeLayout.Vertical, 1.4)]
    [InlineData("vertical", "xl", BadgeLayout.Vertical, 2.0)]
    [InlineData("", "s", BadgeLayout.Horizontal, 0.8)]
    [InlineData("horizontal", "40", BadgeLayout.Horizontal, 2.0)]       // pixels: the height of a pill
    [InlineData("horizontal", "30px", BadgeLayout.Horizontal, 1.5)]
    [InlineData("vertical", "264", BadgeLayout.Vertical, 2.0)]          // pixels: the width of a card
    [InlineData("sideways", "huge", BadgeLayout.Horizontal, 1.0)]       // not understood: the default, never an error
    [InlineData("horizontal", "-5", BadgeLayout.Horizontal, 1.0)]
    [InlineData("horizontal", "NaN", BadgeLayout.Horizontal, 1.0)]
    [InlineData("horizontal", "1e9", BadgeLayout.Horizontal, 1.0)]
    public void Options_are_read_from_the_address(string? layout, string? size, BadgeLayout wantLayout, double wantScale)
    {
        var options = BadgeOptions.Parse(layout, size);
        Assert.Equal(wantLayout, options.Layout);
        Assert.Equal(wantScale, options.Scale, 3);
    }

    [Theory]
    [InlineData("horizontal", "1", 12)]
    [InlineData("horizontal", "5000", 80)]
    [InlineData("vertical", "1", 79)]
    [InlineData("vertical", "5000", 528)]
    public void A_size_outside_the_range_is_brought_to_its_nearest_end(string layout, string size, int wantSide)
    {
        var image = Badges.Render(Card(), BadgeOptions.Parse(layout, size));
        Assert.Equal(wantSide, layout == "vertical" ? image.Width : image.Height);
    }

    [Fact]
    public void The_pixel_range_shown_to_the_reader_is_the_one_the_address_accepts()
    {
        Assert.Equal((12, 80), BadgeOptions.PixelRange(BadgeLayout.Horizontal));
        Assert.Equal((80, 528), BadgeOptions.PixelRange(BadgeLayout.Vertical));
        foreach (var layout in new[] { BadgeLayout.Horizontal, BadgeLayout.Vertical })
        {
            var (min, max) = BadgeOptions.PixelRange(layout);
            var name = layout.ToString().ToLowerInvariant();
            Assert.Equal(min, Side(Badges.Render(Card(), BadgeOptions.Parse(name, min.ToString())), layout));
            Assert.Equal(max, Side(Badges.Render(Card(), BadgeOptions.Parse(name, max.ToString())), layout));
        }
        static int Side(BadgeImage image, BadgeLayout layout) => layout == BadgeLayout.Vertical ? image.Width : image.Height;
    }

    [Fact]
    public void The_pill_shows_the_grade_and_the_score_out_of_100()
    {
        var image = Badges.Render(Card(), BadgeOptions.Default);
        var text = Text(image.Svg);
        Assert.Contains("ARK score\n", text);
        Assert.Contains("\nA\n85/100\n", text);   // the grade on its seal, then the score
        Assert.DoesNotContain("acme/fixture\n", text.Replace("ARK score for acme/fixture", ""));   // the name is in the title only
        Assert.Equal(20, image.Height);
        Assert.Equal("ARK score: A, 85 out of 100", image.Label);
        Assert.Contains("#377d5e", image.Svg);   // Kelp, for an A
    }

    [Fact]
    public void The_card_adds_the_repository_and_the_day()
    {
        var image = Badges.Render(Card(grade: "C", overall: 64), BadgeOptions.Parse("vertical", null));
        var text = Text(image.Svg);
        Assert.Contains("acme/fixture\n", text);
        Assert.Contains("Traced 5 Dec 2026", text);
        Assert.Contains("64/ 100", text);
        Assert.Equal((BadgeRenderer.CardWidth, BadgeRenderer.CardHeight), (image.Width, image.Height));
        Assert.Contains("#a2631a", image.Svg);   // Ochre, for a C
    }

    [Fact]
    public void The_card_shows_the_grade_on_a_seal_in_its_tone()
    {
        var vertical = BadgeOptions.Parse("vertical", null);

        var top = Badges.Render(Card(grade: "A+", overall: 96), vertical).Svg;
        Assert.Equal(3, Shapes(top, "#377d5e"));   // the seal and its two ribbons, in Kelp
        Assert.Contains("A+\n", Text(top));        // the plus is raised, and still part of the grade
        Assert.Equal(3, Shapes(Badges.Render(Card(grade: "F", overall: 31), vertical).Svg, "#b8463c"));

        // Never traced: a seal with a question mark, and no ribbons.
        var none = Badges.Render(null, vertical).Svg;
        Assert.Equal(1, Shapes(none, "#5b6e6f"));
        Assert.Contains("?\n", Text(none));

    }

    [Fact]
    public void The_pill_shows_the_grade_on_a_small_seal_too()
    {
        // On the tone of the grade the seal is white, with the grade in the tone. No ribbons: there is no room.
        var pill = Badges.Render(Card(), BadgeOptions.Default).Svg;
        Assert.Equal(1, Shapes(pill, "#fff"));
        Assert.Equal(0, Shapes(pill, "#377d5e"));
        Assert.Contains("fill=\"#377d5e\">A</text>", pill);

        var top = Badges.Render(Card(grade: "A+", overall: 96), BadgeOptions.Default).Svg;
        Assert.Contains("\nA+\n96/100\n", Text(top));

        // Never traced: no grade, so no seal.
        var none = Badges.Render(null, BadgeOptions.Default).Svg;
        Assert.Equal(0, Shapes(none, "#fff"));
        Assert.True(Badges.Render(Card(), BadgeOptions.Default).Height == Badges.Render(null, BadgeOptions.Default).Height);
    }

    [Theory]
    [InlineData("horizontal")]
    [InlineData("vertical")]
    public void A_private_badge_carries_a_padlock_and_never_names_the_repository(string layout)
    {
        var options = BadgeOptions.Parse(layout, null);
        static int Padlocks(string svg) =>
            XDocument.Parse(svg).Descendants().Count(e => e.Name.LocalName == "path" && ((string?)e.Attribute("d") ?? "").StartsWith("M1.9,4.8", StringComparison.Ordinal));

        var hidden = Badges.Render(PrivateCard(), options);
        Assert.Equal(1, Padlocks(hidden.Svg));
        Assert.DoesNotContain("secret-plans", hidden.Svg);
        Assert.DoesNotContain("acme", hidden.Svg);
        Assert.Contains("ARK score for a private repository: A, 90 out of 100.", Text(hidden.Svg));
        Assert.Equal("ARK score: A, 90 out of 100", hidden.Label);
        if (layout == "vertical") Assert.Contains(BadgeRenderer.PrivateName + "\n", Text(hidden.Svg));

        // A repository filed by name has neither the padlock nor the words.
        var open = Badges.Render(Card(), options);
        Assert.Equal(0, Padlocks(open.Svg));
        Assert.DoesNotContain(BadgeRenderer.PrivateName, open.Svg);
        if (layout == "horizontal") Assert.True(hidden.Width > Badges.Render(Card(overall: 90), options).Width);   // room for the padlock
    }

    [Theory]
    [InlineData("horizontal", "s")]
    [InlineData("horizontal", "64")]
    [InlineData("vertical", "m")]
    [InlineData("vertical", "400")]
    public void Size_scales_the_image_and_keeps_its_drawing(string layout, string size)
    {
        var plain = Badges.Render(Card(), BadgeOptions.Parse(layout, null));
        var sized = Badges.Render(Card(), BadgeOptions.Parse(layout, size));
        var root = XDocument.Parse(sized.Svg).Root!;
        Assert.Equal(XDocument.Parse(plain.Svg).Root!.Attribute("viewBox")!.Value, root.Attribute("viewBox")!.Value);
        Assert.Equal(sized.Width.ToString(), root.Attribute("width")!.Value);
        Assert.Equal(sized.Height.ToString(), root.Attribute("height")!.Value);
        Assert.InRange((double)sized.Width / sized.Height / ((double)plain.Width / plain.Height), 0.97, 1.03);   // whole pixels, so nearly
    }

    [Theory]
    [InlineData("horizontal")]
    [InlineData("vertical")]
    public void A_report_that_is_gone_still_gets_a_badge(string layout)
    {
        var image = Badges.Render(null, BadgeOptions.Parse(layout, null));
        Assert.Contains("not traced", Text(image.Svg));
        Assert.Equal("ARK score: not traced", image.Label);
    }

    [Theory]
    [InlineData("horizontal")]
    [InlineData("vertical")]
    public void A_hostile_name_or_grade_cannot_leave_its_text(string layout)
    {
        var card = Card(name: "x\"/><script>alert(1)</script>&\u0001<y", grade: "<svg onload=alert(1)>", overall: 4000);
        var image = Badges.Render(card, BadgeOptions.Parse(layout, null));
        var doc = XDocument.Parse(image.Svg);   // still well-formed
        Assert.DoesNotContain(doc.Descendants(), e => e.Name.LocalName is "script" or "y");
        Assert.DoesNotContain(doc.Descendants().Attributes(), a => a.Name.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("ARK score: ?, 100 out of 100", image.Label);
        Assert.DoesNotContain("4000", image.Svg);
    }

    [Fact]
    public void A_long_name_is_cut_to_the_room_it_has()
    {
        const double room = BadgeRenderer.CardWidth - 20;
        Assert.Equal("pallets/flask", BadgeRenderer.Fit("pallets/flask", 10, room));
        Assert.Equal("a-rather-long-name", BadgeRenderer.Fit("some-organisation/a-rather-long-name", 10, room));   // the owner goes first
        var cut = BadgeRenderer.Fit("owner/" + new string('w', 80), 10, room);
        Assert.EndsWith("…", cut);
        Assert.True(BadgeRenderer.TextWidth(cut, 10, false) <= room);
        Assert.Equal("", BadgeRenderer.Fit(null, 10, room));
    }

    [Fact]
    public void The_mark_is_drawn_in_its_night_colours_and_left_out_when_the_file_is_missing()
    {
        var with = Badges.Render(Card(), BadgeOptions.Default).Svg;
        Assert.Contains("fill=\"#8fbfae\" d=\"M10,10L500,20Z\"", with);
        Assert.Contains("fill=\"#eee8dc\" d=\"M20,20L600,30Z\"", with);

        var without = new BadgeRenderer((string?)null).Render(Card(), BadgeOptions.Default);
        Assert.Equal(1, XDocument.Parse(without.Svg).Descendants().Count(e => e.Name.LocalName == "path"));   // the seal, and no mark
        Assert.Contains("\nA\n85/100\n", Text(without.Svg));
        Assert.True(without.Width < Badges.Render(Card(), BadgeOptions.Default).Width);
    }

    [Fact]
    public void The_script_carries_the_size_and_the_alt_text_and_nothing_from_the_repository()
    {
        var card = Card(name: "</script><script>alert(1)</script>");
        var image = Badges.Render(card, BadgeOptions.Parse("vertical", "264"));
        var script = BadgeRenderer.EmbedScript(image, linked: true);
        Assert.Contains("\"w\":264", script);
        Assert.Contains("\"h\":348", script);
        Assert.Contains("\"linked\":true", script);
        Assert.Contains("ARK score: A, 85 out of 100", script);
        Assert.DoesNotContain("alert", script);
        Assert.DoesNotContain("</script", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"linked\":false", BadgeRenderer.EmbedScript(Badges.Render(null, BadgeOptions.Default), linked: false));
    }

    [Theory]
    [InlineData("horizontal")]
    [InlineData("vertical")]
    public void A_private_badge_gives_away_nothing_but_the_grade(string layout)
    {
        // What is served at /badge/{key}: the image and the script. Neither holds the name or the key of the reports.
        var image = Badges.Render(PrivateCard(), BadgeOptions.Parse(layout, null));
        var script = BadgeRenderer.EmbedScript(image, linked: false);

        foreach (var served in new[] { image.Svg, script })
        {
            Assert.DoesNotContain("0123456789abcdef0123456789abcdef", served);
            Assert.DoesNotContain("private/", served);
            Assert.DoesNotContain("secret-plans", served);
            Assert.DoesNotContain("20261205-080000-00000", served);   // the report's stamp
        }
        Assert.Contains("\"linked\":false", script);
    }

    [Fact]
    public void The_script_finds_the_image_beside_it_and_the_repository_above_it()
    {
        var script = BadgeRenderer.EmbedScript(Badges.Render(Card(), BadgeOptions.Default), linked: true);

        // .../github/acme/fixture/ark-badge.js?size=l  →  the image keeps the options, the link is the repository's own address.
        Assert.Contains("""s.src.replace(own, "/ark-badge.svg")""", script);
        Assert.Contains("""/\/ark-badge\.js(?:[?#].*)?$/, "")""", script);
        Assert.DoesNotContain("/report/", script);
    }

    [Fact]
    public void A_badge_names_the_rule_book_that_scored_it_and_any_checks_it_could_not_measure()
    {
        var at = new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);
        var v2 = new ReportCard("github/acme/app", "20261206-090000-00001", "acme/app", "GitHub", false, "A", 85, 120, 4, at) { Rules = 2 };
        var partial = v2 with { Unmeasured = 2 };
        var v1 = v2 with { Rules = 0 };

        Assert.Equal("ARK score: A, 85 out of 100 (rule book v2)", BadgeRenderer.Label(v2));
        Assert.Equal("ARK score: A, 85 out of 100 (rule book v2; 2 checks not measured)", BadgeRenderer.Label(partial));
        Assert.Equal("ARK score: A, 85 out of 100", BadgeRenderer.Label(v1));        // scored before rule books had versions
    }
}
