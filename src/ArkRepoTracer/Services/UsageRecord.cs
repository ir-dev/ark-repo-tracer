using System.Text.Json;
using System.Text.Json.Serialization;

namespace ArkRepoTracer.Services;

/// <summary>
/// One look written out as a record the owner can keep: what was read and when, what the facts were, which of the
/// lexicon's problems they point at, with the resolutions and the commands filled in, and what was not read and why.
/// It is built on request for the browser that holds the look's key, and handed over as a download. This host keeps
/// no copy: it is never stored, logged or put in a report. It holds no credential, only how access was lent.
/// </summary>
public static class UsageRecord
{
    public const string RecordType = "ark-repo-tracer/usage-record";

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const double GiB = 1024.0 * 1024 * 1024;

    public static object Build(UsageReading r, UsageFindings findings, UsageLexicon lexicon)
    {
        var s = r.Snapshot;
        var f = s.Facts;
        var a = s.Artifacts;
        return new
        {
            RecordType,
            RecordVersion = 1,
            Lexicon = lexicon.Document is { } lex ? new { lex.Name, lex.Version, lex.Checked, Sound = lexicon.IsValid } : null,
            ReadAt = s.At,
            Repository = new { f.FullName, f.Visibility, f.Archived, f.Fork, SizeBytes = f.SizeKb * 1024 },
            Owner = new { Login = f.Owner, Kind = f.OwnerIsOrg ? "organization" : "personal account" },
            Access = new
            {
                How = s.Access switch { "device" => "a one-time approval on GitHub", "token" => "a token lent for one look", _ => "none: only what GitHub shows anyone" },
                TokenKind = s.TokenKind,
                s.Scopes,
                TokenOf = s.TokenLogin,
                Calls = s.Calls,
                Note = "The credential itself is in no record: it was held in memory for the look and wiped.",
            },
            Plan = new
            {
                Name = r.Plan?.Name ?? s.Plan?.RawName,
                Source = s.Plan?.Plan is not null ? "GitHub" : r.Picked is not null ? "picked on the page" : s.Plan is not null ? "GitHub (a plan this app does not know)" : null,
                IncludedStorageGb = r.Plan?.SharedStorageGb,
                IncludedComputeUsd = r.Plan?.IncludedComputeUsd,
                IncludedPackagesTransferGb = r.Plan?.PackagesTransferGb,
            },
            Month = new { Year = r.MonthStart.Year, Month = r.MonthStart.Month, MonthGone = Math.Round(r.MonthGone, 4), r.DaysLeft },
            Bill = s.Billing is { } bill ? new
            {
                BilledSoFarUsd = r.BilledSoFar,
                Lines = bill.Lines.Select(l => new { l.Product, l.Sku, l.Unit, l.Quantity, GrossUsd = l.Gross, DiscountUsd = l.Discount, NetUsd = l.Net, RepositoryQuantity = l.RepoQuantity }),
            } : null,
            StorageByRepository = s.Billing is null ? null : r.StorageByRepository.Select(x => new
            {
                Repository = x.Repository ?? "(no repository)",
                ArtifactsGb = Math.Round(x.ActionsGb, 4),
                PackagesGb = Math.Round(x.PackagesGb, 4),
                TotalGb = Math.Round(x.TotalGb, 4),
                Share = Math.Round(x.Share, 4),
                x.IsThis,
            }),
            StorageNote = s.Billing is null ? null : "Averages so far this month: each repository's GB-hours on the bill over the hours gone, as GitHub's meter counts.",
            Packages = s.Packages is { } p ? new
            {
                p.TypesRead,
                p.TypesNotRead,
                p.TypesFull,
                SizeNote = "GitHub's API gives no package or version size. An estimate is given only where the bill measured the repository's Packages storage, as the package's share of that repository's versions.",
                Ranked = p.Packages.Select(x => new
                {
                    x.Type, x.Name, x.Visibility, x.VersionCount, x.Repository, x.RepositoryPublic, x.RepositoryArchived,
                    Created = x.Created, Updated = x.Updated, x.HtmlUrl, Billed = x.Metered,
                    EstimatedGb = r.EstimateGb(x) is { } est ? Math.Round(est, 4) : (double?)null,
                    Versions = x.Versions is { } v ? new { v.Read, v.Untagged, v.OlderThan90Days, v.PreReleases, v.Last30Days, v.Newest, v.Oldest, v.Truncated } : null,
                }),
            } : null,
            Artifacts = a is null ? null : new
            {
                a.Total, a.Read, a.Live, a.LiveBytes, LiveGb = Math.Round(a.LiveBytes / GiB, 4), a.Expired, a.RetentionDays,
                RecentDays = PlanUsageService.RecentDays, a.RecentBytes, a.RecentCount, a.BuildRecords, a.RunsRead, a.RunsWithDuplicates,
                Patterns = a.Groups.Take(20).Select(g => new { g.Pattern, g.Live, g.LiveBytes, g.Expired, g.NewestUpload, g.NextExpiry }),
            },
            Cache = s.Cache is { } c ? new { c.Bytes, c.Count, c.LimitGb, c.LimitRead } : null,
            Runs = s.Runs is { } runs ? new { runs.Total, runs.Read, runs.Succeeded, runs.Failed, runs.Cancelled, runs.Other, runs.WallMinutes } : null,
            Culprit = findings.Culprit is null ? null : new { Half = findings.Culprit, Why = findings.CulpritWhy },
            Findings = findings.Findings.Select(x => new
            {
                Problem = x.Problem.Id,
                x.Problem.Title,
                Tone = x.Tone == Tone.Bad ? "bad" : "warn",
                Evidence = x.Evidence.Select(e => new { Signal = e.Signal.Id, Level = UsageFindings.Word(e.State), e.Text }),
                Causes = x.Causes.Select(cause => cause.Id),
                NotRead = x.NotRead.Select(e => new { Signal = e.Signal.Id, e.Signal.What, Why = e.Needs }),
                Resolutions = x.Resolutions.Select(res => new
                {
                    res.Resolution.Id,
                    res.Resolution.Title,
                    res.Resolution.Impact,
                    res.Resolution.Effort,
                    res.Resolution.Risk,
                    res.Resolution.Reversible,
                    FitsTheEvidence = res.Fits,
                    res.Applies,
                    Commands = res.Commands.Select(cmd => new
                    {
                        cmd.Label, cmd.Shell, cmd.Code, cmd.Destructive, cmd.DryRun,
                        FillIn = cmd.Unfilled.Select(u => u.Placeholder),
                    }),
                }),
            }),
            PlanAdvice = findings.Advice.Select(x => new
            {
                x.Entry.Id,
                PlanHealthRule = x.Rule,
                Tone = x.Tone == "bad" ? "over" : "watch",
                x.Entry.Title,
                x.Facts,
                Steps = x.Steps.Select(st => new { st.Step.Do, st.Step.How, Resolution = st.Resolution.Id, When = st.Step.When }),
                x.Entry.Expect,
            }),
            FindingsUnavailable = findings.Unavailable,
            NotRead = new
            {
                Questions = s.Asks.Where(x => x.State != AskState.Got).Select(x => new { x.Key, x.What, State = UsageIcons.Word(x.State), x.Needs, x.Note }),
                Signals = findings.NotRead.Select(e => new { Problem = e.Problem.Id, Signal = e.Signal.Id, e.Signal.What, Why = e.Needs }),
            },
            Note = "Read-only. The app ran no command and changed nothing on GitHub. Commands are for the owner to review and run; destructive ones are marked and come after their dry run.",
        };
    }

    public static byte[] Serialize(UsageReading r, UsageFindings findings, UsageLexicon lexicon) =>
        JsonSerializer.SerializeToUtf8Bytes(Build(r, findings, lexicon), Json);
}
