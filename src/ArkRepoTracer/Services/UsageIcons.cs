using Microsoft.AspNetCore.Html;

namespace ArkRepoTracer.Services;

/// <summary>
/// The status marks of the plan and usage page. A status is never told by colour alone: each tone has its own shape
/// (a tick, a triangle, a cross, a padlock, a dash), and always a word beside it.
/// </summary>
public static class UsageIcons
{
    private static IHtmlContent Svg(string body) => new HtmlString(
        "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\" stroke-linecap=\"round\" stroke-linejoin=\"round\" aria-hidden=\"true\">" + body + "</svg>");

    public static IHtmlContent Good => Svg("<circle cx=\"12\" cy=\"12\" r=\"9\"/><path d=\"M8 12.5l2.6 2.6L16 9.5\"/>");
    public static IHtmlContent Warn => Svg("<path d=\"M12 3.8 2.9 19.6h18.2z\"/><path d=\"M12 10v4.4M12 17.2v.1\"/>");
    public static IHtmlContent Bad => Svg("<circle cx=\"12\" cy=\"12\" r=\"9\"/><path d=\"M9 9l6 6M15 9l-6 6\"/>");
    public static IHtmlContent Lock => Svg("<rect x=\"5\" y=\"11\" width=\"14\" height=\"9\" rx=\"2\"/><path d=\"M8 11V8a4 4 0 0 1 8 0v3\"/>");
    public static IHtmlContent None => Svg("<circle cx=\"12\" cy=\"12\" r=\"9\"/><path d=\"M8 12h8\"/>");

    public static IHtmlContent Of(Tone tone) => tone switch
    {
        Tone.Good => Good,
        Tone.Warn => Warn,
        Tone.Bad => Bad,
        Tone.Locked => Lock,
        _ => None,
    };

    public static IHtmlContent Of(AskState state) => state switch
    {
        AskState.Got => Good,
        AskState.Locked => Lock,
        AskState.Refused => Bad,
        _ => None,
    };

    /// <summary>The CSS tone of a status: good, warn, bad, locked or none.</summary>
    public static string Css(Tone tone) => tone.ToString().ToLowerInvariant();

    public static string Css(AskState state) => state switch
    {
        AskState.Got => "good",
        AskState.Locked => "locked",
        AskState.Refused => "bad",
        _ => "none",
    };

    public static string Word(AskState state) => state switch
    {
        AskState.Got => "Answered",
        AskState.Locked => "Needs access",
        AskState.Refused => "Refused",
        AskState.NotOffered => "Not offered",
        _ => "Not answered",
    };
}
