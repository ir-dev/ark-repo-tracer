using ArkRepoTracer.Services;

namespace ArkRepoTracer.Analysis;

public sealed partial class ReportBuilder
{
    /// <summary>
    /// AI contribution. The builder only hands over what it already gathered; every rule, formula and threshold is in
    /// <see cref="AiContributionService"/>, so that one file is all anyone has to read to see how the answer is reached.
    /// </summary>
    private void BuildAi()
    {
        var files = _files.Values.Select(st =>
        {
            var head = _head.ByPath.GetValueOrDefault(st.Path);
            return new AiFileHistory(st.Path, head is not null, head?.Kind ?? PathClassifier.Kind(st.Path), head?.Lines ?? 0, st.Added, st.AiAdded, st.AiCommits, st.First);
        });
        var mainline = _mainline.Select(c => c.Sha).ToHashSet(StringComparer.Ordinal);
        _r.Ai = new AiContributionService().Summarise(new AiInputs(_commits, mainline, _in.Patches, files, _h.People.Count(p => !p.IsBot), _now));
    }

    /// <summary>Recommendations, written by <see cref="RecommendationService"/> from the finished report and the tree at HEAD.</summary>
    private void BuildRecommendations() =>
        _r.Recommendations = new RecommendationService().Build(new RecommendationInputs(_r, _head, _in.Probe.Meta, _commits.Count));
}
