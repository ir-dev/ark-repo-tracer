<div align="center">

<a href="https://ark-repo-tracer.immanuel.co/"><img src="src/ArkRepoTracer/wwwroot/brand/ARK%20Repo%20Tracer%20Logo.png" alt="ARK Repo Tracer, by ARK-RAPID" width="440"></a>

<h3>Every repository has a story. Read all of it.</h3>

Paste a git repository. ARK Repo Tracer reads its whole history, from the first commit to the last, and gives
back one report: who built it, how it is holding up, what went wrong along the way, and what is hiding in it.

[![ARK score](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer/ark-badge.svg)](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer)
[![Deploy](https://github.com/ir-dev/ark-repo-tracer/actions/workflows/deploy.yml/badge.svg?branch=main)](https://github.com/ir-dev/ark-repo-tracer/actions/workflows/deploy.yml)
[![Live site](https://img.shields.io/website?url=https%3A%2F%2Fark-repo-tracer.immanuel.co%2Fgithub%2Fir-dev%2Fark-repo-tracer%2Fark-badge.svg&label=live&up_message=online&down_message=offline)](https://ark-repo-tracer.immanuel.co/)
[![Last commit](https://img.shields.io/github/last-commit/ir-dev/ark-repo-tracer)](https://github.com/ir-dev/ark-repo-tracer/commits/main)
[![Commit activity](https://img.shields.io/github/commit-activity/m/ir-dev/ark-repo-tracer)](https://github.com/ir-dev/ark-repo-tracer/graphs/commit-activity)
[![Open issues](https://img.shields.io/github/issues/ir-dev/ark-repo-tracer)](https://github.com/ir-dev/ark-repo-tracer/issues)
[![Open pull requests](https://img.shields.io/github/issues-pr/ir-dev/ark-repo-tracer)](https://github.com/ir-dev/ark-repo-tracer/pulls)
[![Stars](https://img.shields.io/github/stars/ir-dev/ark-repo-tracer?style=flat)](https://github.com/ir-dev/ark-repo-tracer/stargazers)
[![Forks](https://img.shields.io/github/forks/ir-dev/ark-repo-tracer?style=flat)](https://github.com/ir-dev/ark-repo-tracer/forks)

[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![ASP.NET Core MVC](https://img.shields.io/badge/ASP.NET_Core-MVC-512BD4?logo=dotnet&logoColor=white)](https://learn.microsoft.com/aspnet/core/mvc/overview)
[![Top language](https://img.shields.io/github/languages/top/ir-dev/ark-repo-tracer)](https://github.com/ir-dev/ark-repo-tracer)
[![Languages](https://img.shields.io/github/languages/count/ir-dev/ark-repo-tracer)](https://github.com/ir-dev/ark-repo-tracer)
[![SQLite](https://img.shields.io/badge/SQLite-one_file-003B57?logo=sqlite&logoColor=white)](#what-the-host-records)
[![git 2.32 or newer](https://img.shields.io/badge/git-%E2%89%A5_2.32-F05032?logo=git&logoColor=white)](https://git-scm.com/downloads)
[![Front-end build: none](https://img.shields.io/badge/front--end_build-none-2a5d66)](#layout)
[![Ark.Rapid.Database](https://img.shields.io/nuget/v/Ark.Rapid.Database?label=Ark.Rapid.Database&logo=nuget)](https://www.nuget.org/packages/Ark.Rapid.Database)
[![Ark.oAuth.Client](https://img.shields.io/nuget/v/Ark.oAuth.Client?label=Ark.oAuth.Client&logo=nuget)](https://www.nuget.org/packages/Ark.oAuth.Client)
[![Repo size](https://img.shields.io/github/repo-size/ir-dev/ark-repo-tracer)](https://github.com/ir-dev/ark-repo-tracer)
[![Code size](https://img.shields.io/github/languages/code-size/ir-dev/ark-repo-tracer)](https://github.com/ir-dev/ark-repo-tracer)

[![Clone: deleted after every trace](https://img.shields.io/badge/clone-deleted_after_every_trace-377d5e)](#how-a-repository-is-handled)
[![Tokens: memory only](https://img.shields.io/badge/tokens-memory_only-35648c)](#how-a-repository-is-handled)
[![Secrets: never stored](https://img.shields.io/badge/secrets-never_stored-a2631a)](#how-a-repository-is-handled)
[![AI contribution: declared, never guessed](https://img.shields.io/badge/AI_contribution-declared%2C_never_guessed-7d4f78)](#how-ai-contribution-is-decided)

**[Trace a repository](https://ark-repo-tracer.immanuel.co/)** ·
**[See a live report](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer)** ·
[What the report covers](#what-the-report-covers) ·
[The badge](#the-badge) ·
[Run it yourself](#run-it-yourself) ·
[Configuration](#configuration)

</div>

## At a glance

<a href="https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer"><img align="right" src="https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer/ark-badge.svg?layout=vertical&amp;size=l" alt="ARK score of this repository" width="185"></a>

- **One page, from the whole history.** An ARK score from A+ to F over eight dimensions, the people and the
  bus factor, hotspots, failures, secrets in any commit ever made, AI contribution, and the fixes worth
  making, each one written as a prompt for an AI coding agent.
- **Paste anything.** A browser link, a clone URL, `owner/repo`, a `git clone …` line, on GitHub, GitLab,
  Bitbucket, Azure DevOps, a gist or a forge of your own.
- **Private repositories too.** Lend a read-only token or approve a one-time code on GitHub. It is held in
  memory for one clone and then discarded.
- **Nothing kept but the report.** The clone is deleted before the report is stored, and every report carries
  a ledger that shows when.
- **A badge that stays true.** One address per repository, always the newest grade, linked to the report
  behind it. The card on the right is this repository's own: ARK Repo Tracer traces itself.

## Run it yourself

```bash
git clone https://github.com/ir-dev/ark-repo-tracer.git
cd ark-repo-tracer
dotnet run --project src/ArkRepoTracer
```

Open the address it prints, paste `owner/repo`, and wait a few seconds. A repository with 5,600 commits and
840 contributors takes under ten seconds on a laptop.

It is an ASP.NET Core MVC application with no database server and no front-end build: reports are files, and
the host's own record of who asked for which trace is one SQLite file beside them. It needs the .NET 10 SDK
and `git` 2.32 or newer.

To debug it, open the folder in VS Code with the C# extension and press F5 (the `.vscode` folder has the launch
configuration), or open `ArkRepoTracer.sln` in Visual Studio or Rider and start the `ArkRepoTracer` project.

## What it does

1. **Reads whatever you paste.** A browser link, an https or SSH clone URL, `owner/repo`, `owner/repo@branch`,
   a `git clone …` or `gh repo clone …` command line, a Markdown link, a link to a file, issue or pull request,
   a GitHub repository id, or a GitLab, Bitbucket, Azure DevOps, gist or self-hosted address.
2. **Checks access without a credential.** Before anything is traced, it asks the host whether the repository is
   public or private. A token is never sent to a repository that does not need one.
3. **Asks which way to go.** A private repository needs access: you lend a read-only token, or approve on GitHub
   (one click, or a one-time code: the device flow). A public GitHub.com repository can go either way, so you choose:
   the **standard report**, traced at once with nothing lent, or the **enhanced report**, which adds the owner's plan,
   usage and packages for access lent once. See [Which report](#which-report-asked-before-the-trace). Whatever is
   lent is held in memory for one trace and then discarded. A public repository on another host has nothing more to
   show for a token, so it is traced straight away.
4. **Traces every commit.** All branches and tags, every line ever added or removed, and the tree as it stands
   today. The clone is then deleted. Only the report is kept.
5. **Files the report under the repository's name.** `/github/owner/repo` always opens the newest report, and
   `/github/owner/repo/ark-badge.svg` always shows the newest grade. See [Where a report lives](#where-a-report-lives).

## What the report covers

| Section | What is in it |
|---|---|
| **Badge** | The grade as a badge for the repository's README or for a web page, linked back to the report. See [The badge](#the-badge). |
| **ARK score** | A grade from A+ to F over eight dimensions: security, reliability, maintainability, team resilience, vitality, craft, testing and footprint. Every point lost is listed with the rule that took it, and the most valuable fixes are ranked. A check that could not be measured is listed as such and never counted as passed. See [How the ARK score is decided](#how-the-ark-score-is-decided). |
| **Recommendations and fix-it prompts** | What to do about what was found, across security, CI/CD, testing, code quality, team, AI governance, releases, visibility, and promotion and community. Each recommendation gives the evidence, the steps, what only a person can do, and when it is done. Each one, and the whole plan, is also written as a prompt for an AI coding agent: copy it from the page or download it as Markdown. |
| **The story** | The history cut into eras by how busy each month was, the milestones that mark it, and a fingerprint drawn from the rhythm of the commits. |
| **Activity** | Commits per month, the working week hour by hour in each author's own time zone, the last year day by day, time zones, and release cadence from tags. |
| **People** | Contributors with their aliases folded together, the bus factor (the degree-of-authorship model of Avelino et al.), orphaned code, arrivals and departures, who works with whom, and bots kept apart. |
| **AI contribution** | Whether AI agents wrote part of the repository, which ones, and how much: the share of commits, of lines added, and an estimate of the source code at HEAD. The same checks as the rest of the report, on AI-declared commits and on the others, and the agent files the repository carries. |
| **Code** | Languages, growth, hotspots (large files that change often), files in different modules that keep changing together, the age of the code, and the heaviest objects in history. Dead weight counts only blobs at paths that no longer exist at HEAD: an old version of a file that is still there is history, not dead weight. |
| **Quality of the work** | What the commits are for, commit size, message quality, whether tests change with the code, rework, TODO and FIXME debt over time, silenced warnings, and dependency upkeep. |
| **Errors, warnings and failures** | Reverts and how long the bad change lived, quick corrections, files that attract fix after fix, committed merge conflicts, a stability "forecast" per quarter, and recent CI runs. |
| **Secrets and security** | Credentials in any commit ever made, including ones deleted long ago, marked live or buried; credential files; signed commits; security policy and dependency bots. |
| **Hygiene** | A weighted checklist (README, licence, CI, tests, lockfile and more), committed build output, and stale branches. |
| **The ship's log** | Awards for the crew, the mood of the commit messages, and records. |

A report can be printed or saved as PDF, and exported as Markdown or JSON. The fix plan downloads as Markdown
too: all of it, one area (`?category=security`), or one recommendation. The browser that started a trace can
delete its report from the report's own page.

## Plan and usage, beside the trace

There is one road. Paste a repository and press **Trace it**: for a GitHub.com repository the trace reads the
history for the ARK score and, beside it, where the owner stands on their GitHub plan this month. One access,
lent once, serves both (`POST /intake/start`). The old `/usage` address leads to the same form.

### Which report: asked before the trace

Access is checked first, with no credential. A private repository goes straight to the access panel: access is the
only way in. A public GitHub.com repository that came with nothing lent can have two reports, so
`POST /intake/start` stops there and answers `choose`. Nothing is traced, queued or written to the host's record
for the question. The home page then shows the two side by side:

- **Standard report**: traced at once with nothing lent (the start is sent again with `access=none`, and nothing
  lent is used then, whatever else the request carries). The whole history, the full ARK score and its badge, the
  fix-it prompts, and what GitHub shows anyone about the repository's Actions. The plan, the bill and the packages
  show as not available.
- **Enhanced report**: the access panel opens, filled in from the same answer, and the start goes ahead with the
  approval or the token. Everything in the standard report, plus the owner's plan, this month's usage and bill with
  Plan health, the packages, which repository holds the storage, and what the figures point at. A typed token is
  first put to GitHub in one call on api.github.com, before the look starts; one GitHub refuses keeps the visitor at the panel rather than turning quietly into the standard
  report, and **Not now** leads back to the choice.

The card says plainly that lending only helps when the access belongs to the owner (for an organization, one of
its owners or billing managers), since GitHub shows a plan and a bill to nobody else, and that the ARK score is the
same either way. A request that already carries access (a typed token, an approval on GitHub, a link with a
credential in it) is not asked: the visitor has already chosen. The rule lives in one place,
`AccessPlan.AsksFirst` in `src/ArkRepoTracer/Services/RepoIntake.cs`.

**Without access**, everything anyone may read is read: the whole history and the full ARK score of a public
repository, and what GitHub shows anyone about its Actions (cache, artifacts, runs this month). The report's
**Plan and usage** section then says, in so many words, that the plan, the bill and the packages are not
available without access, and why: GitHub shows them only to the account itself, or, for an organization, to its
owners and billing managers. **With access**, the same section shows all of it, and a private repository is
traced in full. The ARK score never depends on what was lent (see [How the ARK score is decided](#how-the-ark-score-is-decided)).

**Plan health** sits at the top of the section: a status, never a grade. It reads *on track*, *watch* (80% of an
included amount, ahead of the month's pace, or Actions compute past its included amount with nothing billed, since
GitHub counts free public-repository minutes in the same total) or *over* (any other included amount used up, or
anything billed). The package counts feed it too, as evidence that never moves the status: private packages and
versions, untagged and old versions. Each check is a row of its own, with the band it fell in, in words; each check
that needs access nobody lent is listed as not read, with what it needs. It is not part of the ARK score, is never
stored, and is shown only to the browser that read it. Its rules are on the same method page, under
[`/method/score#plan-health`](#how-the-ark-score-is-decided).

**What to do** comes first on the card when a meter is over or close to it: the usage lexicon's recommendation for
that meter, in plain words. For the shared storage meter it picks by which half holds the storage (Actions
artifacts or private packages; both, the larger first, when neither holds three quarters of it). It says what the
look shows (the split, which repository to start with, whether this month already counts more than the plan
includes for the whole month and when the count starts again, or by when it will), then the steps in order, each
linked to its resolution with the commands filled in. A step that applies only sometimes (a small budget to get
through a month that is already over; making public a private package of a public repository) is shown only when
the look shows it applies. Nothing is run.

| Part | What is in it | What it needs |
|---|---|---|
| **This month, against the plan** | Actions compute (GitHub states the allowance in dollars: $12 on Free, $18 on Pro and Team, $300 on Enterprise Cloud), Actions and Packages storage, Packages data transfer, Git LFS storage and bandwidth, Codespaces (personal accounts), seats (organizations). | **Account permissions → Plan: Read-only** for a personal account. For an organization, **Organization permissions → Plan: Read-only** for its plan and **Administration: Read-only** for its bill, held by an owner or billing manager. |
| **Storage by repository** | This month's Actions storage and Packages storage per repository, from the bill's own items: the average held so far, each repository's share of the meter, what it held on the latest whole day and the change since the 1st. This is what names the repository that fills the storage. | The same as the first row. |
| **Where to start** | The storage named down to the artifact and the package. Artifacts by name pattern (digits set aside as #), across this repository and up to three more of the account's, ranked by what deleting them now would spare (size times days left, in GB-months), with the ones nothing uploads any more marked "left behind". Packages storage by repository, with the billed private packages linked to each, most versions first. The account's other repositories are read only when the bill was readable and only those holding at least 5% of the artifact storage, the largest first; a repository name from the bill goes into a path only after it passes the same checks as any other, and only when it belongs to the owner. | The bill (the first row) for the account's other repositories, with `repo` to read their artifacts. Without it, this repository's artifacts only. |
| **How long it is kept** | Each repository's artifact and log retention setting (and the most it may be set to), or the retention told from its newest artifacts when the setting could not be read; how much expires within 7 and 30 days and when the last goes; the oldest active version of each private package (packages never expire); the cache's 7-day eviction; how far back GitHub shows the bill (the past 24 months from 1 January 2027; the emailed report a year summarized or 31 days in detail); and how long this page keeps what it read. | `repo` (a classic token, or the approval on GitHub) for the retention setting: GitHub's reference names no fine-grained permission for it. |
| **Packages** | Every package the owner keeps, one list per registry GitHub hosts, ranked billed first (private npm, Maven, NuGet and RubyGems share the storage meter with Actions artifacts; container images on ghcr.io are free today, public packages always), then private, then by versions. For the first five: the active versions, untagged container versions, versions older than 90 days, newest and oldest. Which repository each belongs to, and whether that repository is public (a private package of a public repository can be made public, which makes it free). **GitHub's API gives no package or version size**: the page says so, and shows an estimate only where the bill gives the repository's Packages storage, labelled as one. | `read:packages`: the approval on GitHub, or a classic token. GitHub does not let a fine-grained token read packages. GitHub lists only what the token's account may see, so an empty list counts as proof only in the owner's own view. |
| **This repository** | Its size against GitHub's advice, the Actions cache against its limit, artifacts, its share of the month's minutes, and its runs day by day. | Nothing for a public repository. **Actions: Read-only** for a private one. |
| **The plan, and the others** | What every plan for that kind of account includes, side by side, with this month's use beside it. | Nothing. |
| **Everything GitHub counted** | The month's usage report per product and SKU: value, covered and billed. | The same as the first row. |

**What the facts point at.** The look is held against the **GitHub usage lexicon**
(`src/ArkRepoTracer/Lexicon/github-usage-lexicon.json`, embedded in the build): nine problems (the shared storage
over the plan, artifacts filling it, packages, the Actions cache, compute pace, Git LFS, repository size, package
data transfer, billing), each with the signals that show it, its likely causes, and every resolution best first, with
impact, effort, risk, whether it can be undone, steps, commands, caveats and sources. Its `recommendations` say in
plain words which few resolutions to do first, in order, and what to expect: one for each half of the shared
storage meter so far, each step tied to a resolution and to a condition the app can tell from a look (`always`,
`month-over`, `public-repo-packages`, `retention-setting-long`, `retention-in-force-long`). Plan health shows them
(above). A signal fires only from
measured figures; one whose facts need access nobody lent is listed as not read, with what it needs, never as fine.
GitHub bills artifacts and private packages from one storage meter, so a finding says which half of it is to blame.
Without access the findings still run on what anyone may see (the repository's artifacts and cache).

**Made for the account: the lexicon's variables.** A recommendation's title, why, steps and what-to-expect may use
`{variable}` tokens, declared once in the lexicon's `variables` (25 of them: the owner, the plan, the reset date,
the repository with the most artifact or package storage and its share, its retention setting, the largest and the
left-behind artifact pattern, what expires this week, the package with most versions and its oldest, a private
package of a public repository, and more). Each declares what it means, the access it needs, and an `otherwise`
wording that is used when the look did not read it or found none, written to read true either way. On the look
page each value that came from the look is marked, and a line under the advice says how many did and why the rest
stayed general; `/method/usage` shows the words as written, with every variable linked to the catalogue. A value is
HTML-encoded, a name is cut at 60 characters, and nothing is filled in twice (a value holding `{…}` stays text).
The integrity test checks that every token used is declared and that every declared one is a value the app fills;
some (the plan, the included storage, the date it was used up, the owner) are declared for wording yet to be
written. Using one is the lexicon alone; adding a new one is code (`Services/UsageVariables.cs`) plus a lexicon
entry.

Commands are filled in only with values that pass strict checks (login, repository, package name per registry,
version id; URL-encoded where the API wants it). A value that fails stays a placeholder to fill in, and no token is
ever put into a command. A command that deletes is marked, comes after its read-only or dry-run companion, carries
its caveats (the 30-day restore window, the 5,000-download rule for public packages, multi-arch images whose untagged
children must stay), and names a package only when that package fits the resolution (an archived repository's
package for "delete the packages of archived repositories"); otherwise the name is left to fill in. The app runs no
command. The lexicon is rendered at **`/method/usage`** and served as it is at **`/method/usage-lexicon.json`**. An
integrity test checks every reference in it; at run time a broken copy logs one warning and leaves the findings out,
and stops nothing.

**Download this as a record.** The look page offers `/usage/{id}/record.json`: the facts read, the findings with
their lexicon ids and filled-in commands, and what was not read and why. It is built when asked, only for the
browser that holds the look (anyone else gets 404), sent `no-store` as an attachment, and says how access was lent
but never holds the credential. This host keeps no copy.

**One access, three ways to lend it.** The access panel offers them all and says what each one shows
(`src/ArkRepoTracer/Services/GitHubAccess.cs` is the one place that defines them):

- **Approve on GitHub** (the redirect, or a typed code). GitHub's approval comes in whole scopes, and it has no
  read-only scope for a bill, so it asks for `repo user read:org read:packages`. The panel states the trade
  plainly: those scopes could also write, and this host only reads. It reads everything.
- **A fine-grained token**, which can be held to reading. GitHub's token form opens with every permission filled
  in through its own pre-fill parameters (Contents, Actions and Plan, or for an organization Plan and
  Administration); only the repository is left to pick. It reads everything except packages.
- **A classic token** with the same four scopes ticked, for when the packages are what you came for.

**What happens to the access.** For a public repository git is given nothing: the access is used only on
api.github.com, for plan and usage. The look starts the moment the trace is accepted, beside the trace rather than
behind the queue, with its own copy of the credential, and wipes that copy when it ends, seconds later. The trace
wipes its own (the clone's, for a private repository) as soon as the clone and the CI call are done. Where a client
secret is configured, the token an approval gave is then revoked at GitHub once both have let go of it, and an
approval nobody used is revoked when it expires. Without a secret, the panel says the token stays valid at GitHub
until the visitor revokes the approval there. One approval pays for one trace: two requests carrying the same
approval (a double click, a second tab) cannot both spend it.

**What happens to what GitHub answered.** Nothing of it is written down: not in the report, not in a log, not in
the host's record. It is kept in this host's memory for the browser that asked (a cookie of its own holds the key)
for 15 minutes after it was read, and, when it was read beside a trace, for 15 minutes after the report is ready,
but never past an hour. The report page shows it under "Visible only to you until HH:MM", with a button to forget
it at once on a shared computer. Anyone else opening the same address sees the "not available without access"
section, and the section is left out of print and of the Markdown and JSON downloads. The stored report carries
one neutral line about it, the same for every GitHub repository: "Plan and usage were read apart, for the browser
that asked. Nothing of them is in this report."

**How it is read.** A look makes at most 30 calls to api.github.com (27 in the worst case: the repository 2, the
plan 1, the bill 1, the cache 2, artifacts 2, the retention setting 1, runs 1, one package list per registry 6, the
versions of five packages 5, and two each, artifacts and retention, for up to three more of the account's
repositories 6), through the same gate as everything else (one
a second), and stops asking the moment GitHub says the token asks too often; a visitor's rate limit stops only that
visitor's look, never the lane everyone shares. Without a lent credential, a repository that turns out to be
private (even if the host's own `GitHub:ApiToken` could see it) is answered exactly like one GitHub does not show:
the same calls, the owner as it was pasted, nothing of what that token saw. The published allowances live in
`src/ArkRepoTracer/Services/GitHubPlans.cs` with the day they were checked; billing figures come from GitHub's
current billing platform (`/settings/billing/usage`). GitHub.com only, for now.

## Where a report lives

A report has the same address in the browser and on disk. Every trace of a repository gets a folder of its
own, named after the moment the report was made, so earlier reports stay where they were.

```
https://HOST/github/owner/repo                          the newest report (a redirect)
https://HOST/github/owner/repo/ark-badge.svg            the badge: always the newest grade
https://HOST/github/owner/repo/ark-badge.js             the badge as one script tag
https://HOST/github/owner/repo/report/20261205-143015-12345/
    report.html      the report
    report.json      everything in it, as data
    report.md        a summary
    fix.md           the fix plan (?category=security for one area)
    fix/{key}.md     one recommendation as a prompt
```

- **The stamp** is UTC, `yyyyMMdd-HHmmss-fffff`: date, time, and five decimals of a second (10 microseconds).
  It sorts by time. Two traces of one repository that finish inside the same 10 microseconds get consecutive
  stamps.
- **The first segment names the host.** `github`, `gitlab`, `bitbucket`, `azure` and `gist` are the hosted
  services; any other host is spelled out, as in `/git/code.example.org/team/repo`. Names are lower-cased,
  and letter case in an address does not matter.
- **On disk** the same tree sits under `Tracer:DataPath`, in `reports/`. Each report folder holds
  `report.json` and a small `card.json`; the pages and exports are drawn from `report.json` when asked for,
  so a report always shows in the current layout. Beside the report folders, `badge.json` holds the newest
  grade.
- **A repository that needed a credential is never filed under its name.** Its reports live at
  `/private/{128 random bits}/…`, with the same folders below. The key is made the first time the repository
  is traced and belongs to it from then on (the host keeps the pairing, see
  [What the host records](#what-the-host-records)), so every later trace lands at the same address. Otherwise
  anyone who could type a private repository's name would learn that it exists and how it scored.
- **Its badge has a second key, at `/badge/{128 random bits}/ark-badge.svg`** (and `.js`). Nothing else
  lives there, and there is no way from that key to the first. See [The badge](#the-badge).

## The badge

A repository has one badge, at one address, and it always shows the grade of the newest trace. Paste it once;
trace again whenever you like. The top of every report page has the badge, a choice of layout and size, and the
three snippets below ready to copy with the host and the repository filled in.

| Where it goes | What to paste |
|---|---|
| A README | `[![ARK score](https://HOST/github/OWNER/REPO/ark-badge.svg)](https://HOST/github/OWNER/REPO)` |
| A web page, as an image | `<a href="https://HOST/github/OWNER/REPO"><img src="https://HOST/github/OWNER/REPO/ark-badge.svg" alt="ARK score"></a>` |
| A web page, as a script | `<script async src="https://HOST/github/OWNER/REPO/ark-badge.js"></script>` |

These are this repository's own, as [its report](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer)
gives them. The README form is the first badge at the top of this page, and the image form is how the
application's home page shows it.

```
<!-- README -->
[![ARK score](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer/ark-badge.svg)](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer)

<!-- A web page, as an image -->
<a href="https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer"><img src="https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer/ark-badge.svg" alt="ARK score"></a>

<!-- A web page, as a script -->
<script async src="https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer/ark-badge.js"></script>
```

The image is plain HTML and runs nothing on the page. The script is one tag: it puts the image where the tag
stands, at its size, with its alt text and the link. A page with a Content-Security-Policy has to allow the
host under `img-src` for the image, and under `script-src` as well for the script.

Layout and size are chosen in the address, on the `.svg` and on the `.js`:

| Parameter | Values |
|---|---|
| `layout` | `horizontal` (the default): a pill that reads `ARK score`, then the grade on a small seal and the score, as in `85/100`, and sits in a row of badges. `vertical`: a card with the grade on a seal with ribbons, the score out of 100, the repository's name and the day it was traced. |
| `size` | `s`, `m` (the default), `l`, `xl`, or a number of pixels: the height of a horizontal badge (12 to 80), the width of a vertical one (80 to 528). The other side follows. |

`…/ark-badge.svg?layout=vertical&size=200` is a card 200 pixels wide; `…/ark-badge.svg?size=28` is a pill 28
pixels high. A value that is not understood gives the default, so a mistyped address still shows a badge.

Every layout and size, drawn live for this repository:

| `size` | Horizontal (the default) |
|---|---|
| `s` | [![ARK score, small](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer/ark-badge.svg?size=s)](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer) |
| `m` (the default) | [![ARK score](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer/ark-badge.svg)](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer) |
| `l` | [![ARK score, large](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer/ark-badge.svg?size=l)](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer) |
| `xl` | [![ARK score, extra large](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer/ark-badge.svg?size=xl)](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer) |

And with `layout=vertical`:

| `size=s` | `size=m` (the default) | `size=l` | `size=xl` |
|:---:|:---:|:---:|:---:|
| [![ARK score card, small](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer/ark-badge.svg?layout=vertical&size=s)](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer) | [![ARK score card](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer/ark-badge.svg?layout=vertical)](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer) | [![ARK score card, large](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer/ark-badge.svg?layout=vertical&size=l)](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer) | [![ARK score card, extra large](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer/ark-badge.svg?layout=vertical&size=xl)](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer) |

A badge always has its evidence. Reports older than `Tracer:RetainReportsDays` are removed, except the
newest report of each repository: that is the one the badge was made from, and it stays until a newer trace
replaces it, so the badge's link always opens the report behind the grade. The badge reads "not traced" only
for a repository that was never traced, or whose reports were all deleted by hand. The image is served with
a five-minute cache, so a new trace shows up within minutes; GitHub's own image proxy may hold it a little
longer.

The badge of a private repository can be shown anywhere, because it gives away nothing but the grade:

- **It has a key of its own.** `https://HOST/badge/{key}/ark-badge.svg` (and `.js`), with the same `layout`
  and `size` options. The key is 128 random bits, made once for the repository and kept from trace to trace.
  It is not the key of the reports, and neither can be worked out from the other.
- **It does not link anywhere.** The snippets are the image alone (`![ARK score](…)`), and the script adds
  no link. `/badge/{key}` itself answers nothing.
- **It does not name the repository.** It carries a small padlock, and where the vertical card would show the
  name it says "Private repository". The hover text says "a private repository".

So a reader of the badge learns the grade, the score and the day of the trace. The report behind it is still
kept, as for any badge, and is reached only through its own `/private/…` link. A report made before badges
had their own key, or while the host's record could not be read, still offers its badge at
`/private/{key}/ark-badge.svg`, linked to the report; tracing the repository again gives it the new kind.

## How the ARK score is decided

By one rule book, the same for every repository, written to be read. Every rule, threshold, weight and formula
is in `src/ArkRepoTracer/Analysis/ScoreRuleBook.cs`, and the function that applies them
(`ScoreRuleBook.Score(ScoreInputs)`) is pure: the same inputs always give the same score. The running
application renders that file as it stands at **`/method/score`**, linked from every page, and gives it as data
at **`/method/score.json`**, so the page and the score cannot disagree.

The principles every rule keeps:

- **The score is a function of the repository and its host, never of what a visitor lent.** Every value it reads
  comes from the clone or from facts the host shows anyone. Lending access can show you more about the plan; it
  cannot move the grade, up or down. A private repository's CI runs can be read only with the access lent, and
  whether they are depends on what that access may read, so for it CI success does not apply: the runs are shown,
  not scored.
- **One rule book for everyone.** No rule reads who owns the repository, its stars, its language or who asked.
  Thresholds are absolute, never curved against other repositories.
- **Unknown is never scored as good.** A check that does not apply is left out. A check that could not be
  measured (GitHub did not answer for the CI runs, the secret scan stopped at its time budget) takes nothing:
  its dimension's weight shrinks with it, the gap is filled at the rate the measured checks lost points, and the
  report lists it with the reason. Below 50% coverage a dimension is shown as not measured and weighs nothing.
- **Every point lost is shown**, with the id of the rule that took it, the value it read and the band it fell in.
  There is one cap: a credential live in the code holds the overall score at 69 or below.
- **AI use is reported and never scored**, and the owner's plan and bill never enter the score.

| Dimension | Weight | What it measures |
|---|---:|---|
| Security | 20 | Credentials in the code and its history, credential files, signed commits, a security policy, a dependency bot. |
| Reliability | 15 | Reverts and repairs, merge conflicts left in the code, continuous integration and how often it passes. |
| Team resilience | 15 | Whether the knowledge of the code survives any one person leaving. |
| Testing | 15 | How much of the code is tests, whether tests change with the code, skipped tests, whether they run in CI. Weight 0 with too little code to judge. |
| Maintainability | 10 | Commit sizes, debt markers, silenced warnings, rework, very large source files, hidden coupling. |
| Vitality | 10 | Recent commits, the trend, and releases. |
| Craft | 10 | Commit messages, the repository checklist, review through pull requests, tidy branches. |
| Footprint | 5 | What the repository weighs to keep and to clone: packed history, large files left only in history, very large files at HEAD. Read from the clone alone, so always fully measured. |

Each dimension starts at 100 and each rule that applies takes the points of the first band its value falls in.
The overall score is the weighted mean of the dimensions, each weighted by its share of the effective weights,
rounded halves away from zero (84.5 is 85). Grades: A+ from 93, A from 85, B from 75, C from 62, D from 48,
F below.

**Checking a grade by hand.** Every report stores the rule book version that scored it, every figure the rules
read, and what each rule did: measured (with its value and band), does not apply, or not measured (with the
reason). The score card's **Show the arithmetic** lays out coverage, effective weight, share and contribution per
dimension, and every factor links to its rule on `/method/score`. The method page also works one example through
end to end, lists the known limitations of the rules (solo projects, messages not in English, archived projects,
monorepos and more) with the rules they come from, and keeps a changelog.

**Changing a rule.** Edit it in `ScoreRuleBook.cs`, raise `ScoreRuleBook.Version` and add a line to its changelog.
A report records the version that scored it, the badge's hover text names it ("rule book v3"), and a repository
whose newest report was scored under another version is traced again rather than handed the old grade. Version 2
(6 December 2026) added Footprint (weight 5, taken from Maintainability), stopped counting CI with no reported runs
as passed, and corrected dead weight to count only paths gone from HEAD. Version 3 (the same day) stopped scoring
CI success for a repository traced with lent access, and reads CI runs none of which passed or failed (all skipped,
cancelled or waiting) as not measured rather than 0%.

## How AI contribution is decided

By evidence that is in git, and never by guessing from how the code looks. A commit counts as AI-declared when
one of these holds, checked in this order:

1. **Its author or committer is an agent's own account**, such as the Copilot coding agent or Devin.
2. **A trailer names an agent**: `Co-authored-by:` with the agent's own address, or a disclosure of AI help
   (`AI-assisted-by:`, or `Assisted-by:` / `Generated-by:` written as tool:model or saying AI itself; the
   same trailers thanking a person or naming a script do not count).
3. **The message carries the agent's own marker**, such as "Generated with Claude Code" or Aider's `aider:`
   prefix.

Agent files in the tree (`CLAUDE.md`, `AGENTS.md`, `.cursor/` and the like) show that a repository is set up
for an agent. They are reported and never make a commit count. A person called Claude or Devin, and a commit
that only mentions a tool, are not counted: names shared with people are matched by address, not by name.

Three shares come out of that: commits, lines added (generated files, lockfiles and binaries left out), and an
estimate of the source code at HEAD (for each file, the fraction of its added lines that AI-declared commits
added, weighted by its size today). The level reads light under 10%, moderate under 35%, heavy under 65% and
dominant above.

Every rule, formula and threshold is in one file, `src/ArkRepoTracer/Services/AiContributionService.cs`,
written to be read from top to bottom, and the running application lists the same rule book at `/method/ai`.
Each report names the rules that fired and the commits behind them. To recognise a new agent, add one line to
the rule list and raise `RuleBookVersion`. AI use does not move the ARK score in either direction.

## What a fix-it prompt tells the agent

Every prompt opens with the same ground rules: check that the finding still holds before changing anything,
work on a branch per task, never rewrite history or change a repository setting, never print a credential, run
the build and tests and report failures as they are, and leave to a person the steps marked for a person
(revoking a key, turning on branch protection). File paths and names read from the repository are quoted as
data, so a file named like an instruction cannot act as one. A credential is named by its reference, file and
line, never by its value.

## How a repository is handled

A trace needs a copy of the repository for a short time. This is everything that happens to it.

**While the trace runs**

- One bare clone into a scratch folder. Nothing is checked out and no code from the repository is run.
- `git` runs with the host's own configuration and credential helpers sealed off, hooks disabled, and every
  protocol except https refused. A trace can only read what the visitor could read.
- A lent credential is passed to one `git` process through its environment, bound to one host. It is never
  put on a command line, written to disk, or logged. Redirects are not followed while it is attached.
- Loopback, private, link-local and cloud metadata addresses are refused before any connection is made.
- The credential is wiped as soon as the clone and the CI call are done. The rest of the trace reads the local copy.
- For a GitHub.com repository, the look at plan and usage holds its own copy of the access, sent only to
  api.github.com, and wipes it when the look ends. A credential whose holder has wiped it stops every call: it
  never falls back to the host's own token.

**Afterwards**

- The clone is deleted before the report is stored, whether the trace finished, failed or was cancelled. The
  folder is then looked for, and the report's access ledger says "checked: nothing of it is left" only when it
  is gone.
- If a deletion fails (a file still held open), the host tries again every minute until it succeeds.
  Anything left by a crash is removed at the next start.
- Deleting means removing the files. Nothing is overwritten first, and no application can promise that on a
  modern disk. If recovery from the disk itself is a concern, point `Tracer:WorkPath` at a RAM disk or an
  encrypted volume.
- The report holds statistics, file paths, commit subjects and author names. A secret is shown as a short
  lead (never more than a quarter of it) and its length; the value itself is never stored. E-mail addresses
  are shortened to `x•••@domain`.
- The report of a public repository is filed under the repository's name, and anyone who knows the name can
  open it. The report of a repository that needed a credential is reachable only through a link with a 128-bit
  random key, and is never listed. Report pages are sent with `no-store` and `noindex`, and no `Referer`
  leaves the site.
- A report filed by name can be deleted only from the browser that started its trace (a cookie holds the
  proof; the report keeps only its hash). A report under a private key can be deleted by whoever has its link.
- Every report carries an access ledger: when access was checked, when the credential was discarded, and
  when the copy was deleted.
- Reports older than `Tracer:RetainReportsDays` are removed. The newest report of each repository is kept
  past that, as the evidence for its badge, until a newer trace replaces it or it is deleted by hand.

## What the host records

For whoever runs the host, every request for a trace is written to one SQLite file,
`ark-repo-tracer.db` under `Tracer:DataPath`, through
[Ark.Rapid.Database](https://www.nuget.org/packages/Ark.Rapid.Database). It is created on first start. No
page shows it; it is read on the host.

| Table | One row per | What it holds |
|---|---|---|
| `repos` | repository | `repo_id` and `badge_id` (two separate keys of 128 random bits, made once and never changed), `repo_key` (`github/owner/repo`), `provider`, `repo_host`, `repo_name`, `visibility` (`public` or `private`, as of the last request), `first_seen_utc`, `last_seen_utc`. |
| `trace_log` | request for a trace | `requested_utc`, `outcome`, `client_ip`, `device` (a reading of the browser, such as `desktop · macOS · Chrome`), `user_agent` (as sent), `repo_id`, `repo_key`, `provider`, `visibility`, `access_mode` (`public`, `token`, `device`, `embedded`), `trace_id`, and once the trace has ended `finished_utc`, `duration_seconds`, `grade`, `score`, `report` (its folder) and `note` (why it failed or was refused). |

`outcome` is `done`, `failed` or `cancelled` for a trace that ran (`queued` while it is waiting or running,
`interrupted` if the host stopped before it ended), `reused` when nothing had been pushed and the last report
was given again, `joined` when the repository was already being traced, and `refused` when the visitor's
hourly budget or the queue was full. A request is recorded once the repository is known to be readable;
pasted text that led nowhere is not.

```bash
# The last 50 requests: when, from where, with what, for which repository, and how it ended.
sqlite3 -header -column App_Data/ark-repo-tracer.db \
  "SELECT requested_utc, client_ip, device, repo_key, visibility, outcome, grade FROM trace_log ORDER BY id DESC LIMIT 50;"

# Requests per address over the last seven days.
sqlite3 -header -column App_Data/ark-repo-tracer.db \
  "SELECT client_ip, COUNT(*) AS requests, COUNT(DISTINCT repo_key) AS repositories FROM trace_log
   WHERE requested_utc >= datetime('now','-7 days') GROUP BY client_ip ORDER BY requests DESC;"
```

- **A repository's `repo_id` is the key of its private address.** A repository that needed a credential is
  filed under `/private/{repo_id}`, which is why its reports keep one address. Public repositories get an id
  too, as a stable name for the rows, but are addressed by name.
- **Its `badge_id` is the key of its badge**, at `/badge/{badge_id}/ark-badge.svg`. This file is the only
  place the two keys meet: the pairing is never sent to a visitor. If a private repository turns public, its
  badge address goes on working and shows the public badge.
- **The address is the one the connection shows.** Behind a reverse proxy that is the proxy, unless
  `Tracer:TrustForwardedHeaders` is on.
- **The file names private repositories and holds their keys.** Treat it like the reports themselves. Its
  rows are kept until someone removes them; `Tracer:RetainReportsDays` does not apply to it.
- **The record never stands in a trace's way.** If the file cannot be written, the failure is logged, the
  trace runs, and a private repository's report is filed under a key of its own, as if seen for the first
  time.

## What a trace asks of the repository's host

The same few requests, whether the repository has ten commits or a million. Commits, diffs and files are
never fetched through an API: they are read from the one clone.

| Request | How often |
|---|---|
| `git ls-remote` | Once to check access (twice when a credential is tried). |
| `git clone --bare` | Once per trace. One download, never retried on failure. |
| Repository facts (REST) | Once per access check. |
| Last hundred CI runs (REST) | Once per trace. |
| Plan and usage (REST, GitHub.com only) | One look beside each trace: at most 30 calls to api.github.com (27 in the worst case, packages and three more of the account's repositories included). |

On top of that, the host is kept from being asked more than it needs to be:

- **An unchanged repository is not cloned again.** `ls-remote` lists every branch and tag; if that list is the
  same as when the last report was made, and the report is younger than `Tracer:ReuseUnchangedHours`, the
  visitor is given that report. Public repositories only.
- **One trace per repository at a time.** A second visitor asking for a repository that is already being
  traced watches that trace. Only the visitor who started it can cancel it.
- **One clone per host at a time** (`Tracer:MaxClonesPerHost`). Other traces wait their turn, and say so.
- **Access checks are debounced.** The answer to "can this be read without a credential?" is reused for 60
  seconds, and visitors who ask at the same moment share one question.
- **API calls go one at a time per host, a second apart, and are never retried.** An answer is reused for five
  minutes; after that the host is asked only whether it changed (`If-None-Match`). GitHub does not count an
  unchanged answer against the rate limit when the call is authorised, which is one more reason to set
  `GitHub:ApiToken`.
- **"Slow down" is obeyed.** A `429`, a `Retry-After`, a spent `x-ratelimit-remaining`, or GitHub's secondary
  limit, over the API or through git, and the host is left alone until the time it names: at least a minute,
  doubling each time it has to ask again, an hour at most. Meanwhile visitors are told when to come back, and
  a report simply goes without the parts the API would have added.

## Configuration

Everything has a default, and nothing needs to be set to try it. Settings live in the `Tracer` and `GitHub`
sections of `appsettings.json`. For values that belong to one machine, use environment variables
(`Tracer__MaxConcurrentTraces=4`), `dotnet user-secrets`, or an `appsettings.Local.json` beside
`appsettings.json`; that file is ignored by git.

| Setting | Default | Meaning |
|---|---|---|
| `Tracer:DataPath` | `App_Data` | Where reports are stored, in `reports/`, laid out as they are addressed, and where the host's record `ark-repo-tracer.db` is kept. |
| `Tracer:WorkPath` | system temp | Where clones live while a trace runs. |
| `Tracer:GitPath` | `git` | The git executable. |
| `Tracer:MaxConcurrentTraces` | `2` | Traces running at once. |
| `Tracer:MaxQueuedTraces` | `20` | Traces allowed to wait. |
| `Tracer:MaxClonesPerHost` | `1` | Clones running against one host at once. |
| `Tracer:ReuseUnchangedHours` | `24` | A public repository whose branches and tags have not moved gets its last report again for this long. `0` always traces again. |
| `Tracer:MaxRepoSizeMb` | `4096` | A clone that grows past this is stopped. |
| `Tracer:CloneTimeoutMinutes` | `30` | Time allowed for the clone. |
| `Tracer:PatchScanMinutes` | `20` | Time allowed for reading every diff. Past it, the report says the scan is partial. |
| `Tracer:TracesPerHourPerClient` | `12` | Traces one client address may start per hour. |
| `Tracer:RetainReportsDays` | `30` | Reports older than this are removed, except the newest of each repository, which stays as the evidence for its badge. `0` keeps them all. |
| `Tracer:ListPublicReports` | `false` | Show recent reports of public repositories on the home page. Off, a report is found only by knowing the repository's name. |
| `Tracer:AllowPrivateHosts` | `false` | Allow repositories on private addresses, for a forge on your own network. |
| `Tracer:AllowLocalPaths` | `false` | Allow local paths and `file://`. For development only. |
| `Tracer:TrustForwardedHeaders` | `false` | Take the client address and scheme from the one reverse proxy in front. Without it, rate limits and the host's record see the proxy's address. |
| `GitHub:ClientId` | empty | Client id of a GitHub OAuth app. |
| `GitHub:ClientSecret` | empty | Its client secret. With both set, the access panel offers "Authorize with GitHub": one click, and GitHub sends the visitor back. A secret: keep it out of `appsettings.json`. |
| `GitHub:DeviceFlowClientId` | empty | Client id of a GitHub OAuth app with the device flow enabled. Where no secret is set it offers "Approve on GitHub" by a typed code instead, and it stands in for `GitHub:ClientId` when that is empty. |
| `GitHub:ApiToken` | empty | Optional token for metadata calls about public repositories, to raise the API rate limit. It is never used to clone, and nothing it sees of a private repository is shown. Make it a fine-grained token with **Public repositories (read-only)** and nothing else. |

### Authorise with GitHub

Lending a token works with no setup. To also let a visitor approve on github.com without creating a token,
register an OAuth app under your GitHub account or organisation. It can be offered in two ways, and the access
panel shows one of them: the redirect where it is configured, the typed code otherwise. One approval serves the
whole trace, plan and usage included, so it asks GitHub for `repo user read:org read:packages` (see
[Plan and usage, beside the trace](#plan-and-usage-beside-the-trace)). The token is held in memory under a random
handle for at most ten minutes, taken by exactly one trace or one look, and wiped. With a client secret set, this
host also revokes the token at GitHub after its last use (`DELETE /applications/{client_id}/token`), and an
approval nobody used is revoked when it expires.

**By redirect (one click).** Set `GitHub:ClientId` and `GitHub:ClientSecret`. The visitor presses "Authorize
with GitHub", approves on github.com, and comes back to the page they left, which carries on by itself. On the
OAuth app, register the full callback address of every host that runs this application, and leave wildcard
matching off:

```
https://your-host/auth/github/callback
http://localhost:5086/auth/github/callback
https://localhost:7009/auth/github/callback
```

The client secret is handled like `ark_oauth_client:ClientSecret`: empty in `appsettings.json`, set in
`appsettings.Local.json` on a development machine, and in the deployed settings on a server (for the GitHub
Actions deploy here, inside the `APPSETTINGS_DEPLOY` secret).

```json
{ "GitHub": { "ClientId": "…", "ClientSecret": "…" } }
```

The return from GitHub is tied to the browser that left for it (a `state` kept on this host, a cookie, and
PKCE), so a link made from someone else's approval finishes nothing. What the visitor had asked for never
travels through GitHub. Behind a reverse proxy that ends TLS, turn on `Tracer:TrustForwardedHeaders`, or the
callback address this host sends will say `http` and GitHub will refuse it. The approvals in flight live in
this process's memory: run one instance, and expect a visitor who was on github.com during a restart to be
asked to start again.

**By a typed code (the device flow).** Tick **Enable Device Flow** on the OAuth app and set its client id as
`GitHub:DeviceFlowClientId`. No client secret is needed and no callback is ever called: the visitor types a
code on github.com and this host asks GitHub for the result. One client id then works from every host with
nothing more to register. It is the fallback: with a client secret set, the redirect is offered instead, and
the device flow can be left off on the OAuth app.

## Hosting it

- The application has no sign-in of its own: anyone who can reach it can start a trace, within the rate
  limits above. Put it behind your own sign-in or network boundary if that is not what you want.
- `App_Data` must be writable and should survive restarts. It holds the reports, the badges and the host's
  record (`ark-repo-tracer.db`), and nothing else. A host that loses it loses every badge address it has
  given out, and the key of every private repository.
- One report per repository is kept for good (the newest), so `App_Data` grows with the number of
  repositories traced, not with the number of traces. A report is typically 50 to 300 KB.
- The host's record holds visitors' addresses and browsers. Say so wherever your visitors are owed that, and
  clear old rows on whatever schedule suits you: `DELETE FROM trace_log WHERE requested_utc < datetime('now','-90 days');`
- Reports of public repositories are filed under the repository's name, so anyone who can reach the host can
  open them and can see whether a public repository was traced here.
- The scratch folder needs room for the largest repository you expect, times `MaxConcurrentTraces`.
- The console's sign-in comes back from the identity server as a form post (`ark_oauth_client:ResponseMode` is
  `form_post`). The answer carries the identity server's address, and a web application firewall that
  refuses a query string linking to another site (ModSecurity's "Off-Domain Reference/Link" rule) answers
  `/signin-oidc?…&iss=https://…` with its own 403 before the application sees it. Leave the setting as it is
  unless the host has no such firewall and you prefer `query`.
- Behind a reverse proxy, set `Tracer:TrustForwardedHeaders` so that rate limits apply per visitor and the
  record shows the visitor's address, not the proxy's.
- The private-address check is made when access is checked, before the clone. If you need a hard guarantee
  against requests to your internal network, also restrict outbound traffic from the host.

## What it cannot tell you

- **It reads history, it does not run code.** There is no build, no test run and no coverage figure. "Tests
  travelling with code" means test files change in the same commits as the code, which is not coverage.
- **Complexity is estimated** from indentation, so it works for any language and is exact for none.
- **Secret detection is pattern matching.** A finding is a value that looks like a credential, and a clean
  result is not proof that nothing leaked. Rotate anything real that it finds; deleting it from the code does
  not remove it from history.
- **AI contribution is a floor.** It counts what commits declare. Completions accepted in an editor, answers
  pasted from a chat, and agents whose trailers were switched off or squashed away leave nothing in git. A
  repository with no declared agent has not been shown to be free of AI-written code.
- **Recommendations read the tree, not your settings.** Branch protection, secret scanning switched on at the
  host, and a pipeline defined outside the repository cannot be seen, so a recommendation may ask for
  something you already have. The prompts tell the agent to check first for that reason.
- **CI results and repository metadata** come from the GitHub and GitLab APIs. On other hosts those parts of
  the report are left out.
- **People are matched** by e-mail address, GitHub no-reply login and full name. Two people who share a name
  can be merged, and one person with unrelated addresses can be counted twice.
- **The score is a reading of the history, not a verdict on the people in it.** Every factor is shown so you
  can disagree with it.

## Layout

```
src/ArkRepoTracer/
  Controllers/   home, intake (the steps a trace and a look share: read the input, pick the credential, then
                 the fork), GitHub auth (approving on GitHub, by redirect or by a typed code), trace
                 (progress), usage (a look at plan and usage), report
                 (everything under a repository's folder: the page, JSON, Markdown, fix plan, badge image
                 and script)
  Services/      input parser, access probe, git runner, the host gate (pacing, rate limits, debounce), trace
                 queue and engine, report addresses and store, the host's record of repositories and trace
                 requests (SQLite), charts, AI contribution (the rule book), recommendations, fix-it prompts,
                 the badge, GitHub's plans (the published allowances), plan and usage (the questions, the
                 reading of their answers, the packages, the findings against the lexicon, the commands
                 filled in, the record)
  Lexicon/       the GitHub usage lexicon: problems, signals, causes and resolutions (JSON, embedded)
  Analysis/      history reader, diff scanner, HEAD snapshot, secret rules, report builder and scoring
  Models/        the repository reference and the report
  Views/         Razor pages; charts are inline SVG drawn on the server
  wwwroot/       CSS, a little vanilla JavaScript, brand marks
tests/ArkRepoTracer.Tests/
```

## Tests

```bash
dotnet test
```

The tests cover the input parser, the secret rules and masking, the line and path classifiers, the
private-address guard, the device flow against a scripted GitHub, the AI rule book (what counts, and the
people and mentions that must not), the recommendations and their prompts, the badge (its address options, what it refuses to draw, and that a private one gives away nothing but the grade), report
addresses and the store behind them (the folder layout, the newest report kept as the evidence for the badge, who may delete), the
host's record (one key per repository and a separate one for its badge, public or private, each request with
its address and browser, and that text sent by a browser stays text), the
host gate and the API client against a scripted host (pacing, rate limits, conditional requests, debounce), plan
and usage against a scripted GitHub (what is asked with and without access, that a private repository seen
through this host's own token is never shown, what a refusal says to grant, the bill added up, the pace of the
month, and that the token is kept nowhere), the packages step (one list per registry, the version reads, the
call budget, nothing asked without `read:packages`, a fine-grained token never offered them, a rate limit not read as
a refusal), storage by repository from the bill, the account's other repositories (which are read, which never are,
a name from the bill that is not the owner's), the retention setting (read, refused, not asked without access),
where to start (artifacts by what deleting spares, packages by repository), the usage lexicon (every reference
resolves, every placeholder and variable is declared and used, it names no account), the advice filled in from the
look (encoded, never filled twice, whole sentences when nothing was read), the findings on an artifact-heavy case and on partial or someone else's view of
the packages, the commands (a hostile value is never filled in, nothing token-shaped, a delete names only a package
that fits), the record (only for the browser that holds the look), that nothing of packages or findings reaches a
stored report, the ledger or a log, the score rule book (bands, coverage, rounding, the cap, the changelog), a
whole trace from clone to stored report with the clone checked gone, and the whole pipeline over small
repositories that the tests build themselves (so `git` must be on the PATH). Credential-shaped test values are
put together at run time; no token-shaped literal is written anywhere in this repository.

---

<div align="center">

<a href="https://ark-repo-tracer.immanuel.co/"><img src="src/ArkRepoTracer/wwwroot/brand/ARK-RAPID%20Repository%20Quality%20Check.png" alt="ARK-RAPID Repo Tracer" width="260"></a>

[![ARK score](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer/ark-badge.svg?size=l)](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer)

**ARK Repo Tracer**, by ARK-RAPID ·
[Trace a repository](https://ark-repo-tracer.immanuel.co/) ·
[This repository's report](https://ark-repo-tracer.immanuel.co/github/ir-dev/ark-repo-tracer)

<sub>Scores are a reading of the history, not a verdict on the people in it.</sub>

</div>
