using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Factory.Core.GitHub;
using Factory.Core.Notify;
using Factory.Core.Transitions;

namespace Factory.Core.Stages;

/// <summary>
/// Where a design lives (ADR-063): a folder of the product repo for the issue, on the issue's own
/// design branch. The names come from the issue number only, so no issue text reaches a path.
/// </summary>
public static class DesignFiles
{
    public const string Mockup = "mockup";
    public const string Screens = "screens";
    public const string Brief = "brief.md";
    public const string TokensJson = "tokens.json";
    public const string TokensCss = "tokens.css";

    /// <summary>The mockup's files may be only these, and at most this many and this large.</summary>
    public static readonly IReadOnlySet<string> MockupExtensions = new HashSet<string>(StringComparer.Ordinal) { ".html", ".css", ".svg" };

    public const int MaxMockupFiles = 12;
    public const long MaxMockupBytes = 200_000;

    /// <summary>`design/issue-N`, from the repository's root.</summary>
    public static string Dir(int issue) => $"design/issue-{issue.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>`factory/N-design`: the branch the design is pushed to, apart from the developer's.</summary>
    public static string Branch(int issue) => $"{Workspace.BranchPrefix}{issue.ToString(CultureInfo.InvariantCulture)}-design";

    /// <summary>The issue's worktree in the sandbox on `factory/N-design`, from main.</summary>
    public static Workspace Work(ProductRegistration product, int issue) => Workspace.For(product, issue, "design");

    /// <summary>A screen's screenshot: `design/issue-N/screens/&lt;page&gt;-desktop.png` or `-mobile.png`.</summary>
    public static string Screenshot(int issue, string page, string size) =>
        $"{Dir(issue)}/{Screens}/{page[..^".html".Length]}-{size}.png";

    public static readonly IReadOnlyList<string> Sizes = ["desktop", "mobile"];
}

/// <summary>
/// The design's tokens as files (ADR-063): the schema-checked output as tokens.json, and as CSS
/// custom properties in tokens.css, which the developer's code uses. Every name and value is
/// checked again here, so nothing the model wrote can close a declaration or a rule.
/// </summary>
public static partial class DesignTokens
{
    /// <summary>The output's token groups and the CSS prefix of each, in the order tokens.css lists them.</summary>
    public static readonly IReadOnlyList<(string Group, string Prefix)> Groups =
    [
        ("color", "color"), ("font", "font"), ("font_size", "font-size"), ("font_weight", "font-weight"),
        ("line_height", "line-height"), ("space", "space"), ("radius", "radius"), ("shadow", "shadow"),
    ];

    public static string Json(JsonObject tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var ordered = new JsonObject();
        foreach (var (group, _) in Groups)
        {
            if (tokens[group] is JsonObject values)
            {
                ordered[group] = new JsonObject(Pairs(group, values).Select(p => KeyValuePair.Create(p.Name, (JsonNode?)JsonValue.Create(p.Value))));
            }
        }

        return ordered.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    public static string Css(JsonObject tokens, int issue)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"/* Design tokens for #{issue.ToString(CultureInfo.InvariantCulture)}, written by the factory from the design (ADR-063). Use these; don't add raw values. */\n");
        sb.Append(":root {\n");
        foreach (var (group, prefix) in Groups)
        {
            if (tokens[group] is not JsonObject values)
            {
                continue;
            }

            foreach (var (name, value) in Pairs(group, values))
            {
                sb.Append(CultureInfo.InvariantCulture, $"  --{prefix}-{name}: {value};\n");
            }
        }

        return sb.Append("}\n").ToString();
    }

    /// <summary>The group's (name, value) pairs, each checked; a FormatException for anything a declaration can't hold.</summary>
    public static IReadOnlyList<(string Name, string Value)> Pairs(string group, JsonObject values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var pairs = new List<(string, string)>();
        foreach (var (name, node) in values)
        {
            var value = node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            if (!TokenName().IsMatch(name) || value is null || !TokenValue().IsMatch(value))
            {
                throw new FormatException($"the {group} token '{Shorten(name)}' isn't a plain name with a plain value");
            }

            pairs.Add((name, value));
        }

        return pairs;
    }

    private static string Shorten(string s) => s.Length <= 40 ? s : s[..40] + "…";

    [GeneratedRegex("^[a-z][a-z0-9-]{0,30}$")]
    private static partial Regex TokenName();

    // letters, digits, spaces and the punctuation a colour, length, font stack or shadow needs; never ; { } < > \ or a newline
    [GeneratedRegex("^[A-Za-z0-9 .,#()%\"'-]{1,200}$")]
    private static partial Regex TokenValue();
}

/// <summary>
/// The UX designer's tools in the product's sandbox (ADR-063): factory/design's pinned packages (the
/// Awwwards MCP server and Playwright) installed with `npm ci` before every run, so what a developer's
/// bash may have changed there since never runs; the role's MCP servers written into the agent's Pi
/// `mcp.json`; and the screenshots, in the pinned Playwright image without a network.
/// </summary>
public sealed class DesignTools(ISandbox sandbox, string designFolder)
{
    /// <summary>mcr.microsoft.com/playwright:v1.66.0-noble, by its image id (kept by `docker save` and `docker load`).</summary>
    public const string Image = "sha256:34fd38488e4367bb217f88795119f8f07eb2822ee8684d7f24d3430945319bbe";

    public const string Folder = IncusAgentRunner.AgentHome + "/design-tools";
    public const string McpConfig = IncusAgentRunner.AgentHome + "/.pi/agent/mcp.json";

    /// <summary>The files of factory/design the sandbox gets; nothing else of the factory.</summary>
    public static readonly IReadOnlyList<string> Files = ["package.json", "package-lock.json", "screenshot.mjs"];

    private static readonly TimeSpan Short = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Install = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ShotsTimeout = TimeSpan.FromMinutes(5);

    // the path and the text are arguments of the script, never spliced into it
    private const string WriteScript = "mkdir -p -- \"$(dirname -- \"$1\")\" && printf '%s' \"$2\" > \"$1\"";

    /// <summary>
    /// Installs the tools and writes the MCP config; an InvalidOperationException when the sandbox
    /// can't run the stage (no Playwright image, npm failed), before any model runs.
    /// </summary>
    public async Task PrepareAsync(string box, ModelsConfig models, RoleConfig role, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(role);
        foreach (var file in Files)
        {
            await WriteAsync(box, $"{Folder}/{file}", await File.ReadAllTextAsync(Path.Combine(designFolder, file), cancellationToken), cancellationToken);
        }

        await RequireAsync(box, ["npm", "ci", "--ignore-scripts", "--omit=dev", "--omit=optional", "--no-audit", "--no-fund", "--loglevel=error"], Folder, Install, "npm ci of factory/design", cancellationToken);
        foreach (var folder in role.Mcp.SelectMany(s => models.McpServers[s].Fresh))
        {
            await RequireAsync(box, ["rm", "-rf", "--", folder], IncusAgentRunner.AgentHome, Short, $"emptying {folder}", cancellationToken);
        }

        await WriteAsync(box, McpConfig, McpJson(models, role), cancellationToken);
        await RequireAsync(box, ["docker", "image", "inspect", "--format", "{{.Id}}", Image], IncusAgentRunner.AgentHome, Short,
            "the Playwright image isn't in the sandbox's Docker (on the VPS: `sudo bash scripts/sandbox.sh images <product>`); checking it", cancellationToken);
    }

    /// <summary>
    /// Pi's `mcp.json` with only the role's servers: their tools are declared directly and every other
    /// tool of theirs is hidden, on top of the run's `--tools` list (ADR-063).
    /// </summary>
    public static string McpJson(ModelsConfig models, RoleConfig role)
    {
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(role);
        var servers = new JsonObject();
        foreach (var name in role.Mcp)
        {
            var s = models.McpServers[name];
            servers[name] = new JsonObject
            {
                ["command"] = s.Command,
                ["args"] = new JsonArray([.. s.Args.Select(a => (JsonNode?)JsonValue.Create(a))]),
                ["env"] = new JsonObject(s.Env.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => KeyValuePair.Create(e.Key, (JsonNode?)JsonValue.Create(e.Value)))),
                ["description"] = s.Description,
                ["exposure"] = "hidden",
                ["toolExposure"] = new JsonObject(s.Tools.Select(t => KeyValuePair.Create(t, (JsonNode?)JsonValue.Create("direct")))),
            };
        }

        return new JsonObject { ["mcpServers"] = servers }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>Writes a file in the sandbox as the agent, making its folder.</summary>
    public async Task WriteAsync(string box, string path, string text, CancellationToken cancellationToken) =>
        await RequireAsync(box, ["sh", "-c", WriteScript, "write", path, text], IncusAgentRunner.AgentHome, Short, $"writing {path}", cancellationToken);

    /// <summary>
    /// The screenshots of every page in the design's mockup folder, at desktop and mobile size, into
    /// the screens folder: the pinned image, no network, the design folder and the tools read-only.
    /// </summary>
    public Task<AgentResult> ScreenshotsAsync(string box, string design, string screens, CancellationToken cancellationToken) =>
        sandbox.ExecAsync(box, ShotsCommand(design, screens), IncusAgentRunner.AgentHome, ShotsTimeout, cancellationToken);

    public static IReadOnlyList<string> ShotsCommand(string design, string screens) =>
    [
        "sh", "-c",
        "mkdir -p -- \"$2\" && exec docker run --rm --network none --user \"$(id -u):$(id -g)\" -e HOME=/tmp "
            + "-v \"$3:/tools:ro\" -v \"$1:/design:ro\" -v \"$2:/out\" -w /tmp \"$4\" node /tools/screenshot.mjs /design /out",
        "screenshots", design, screens, Folder, Image,
    ];

    private async Task<AgentResult> RequireAsync(string box, IReadOnlyList<string> command, string directory, TimeSpan timeout, string what, CancellationToken cancellationToken)
    {
        var result = await sandbox.ExecAsync(box, command, directory, timeout, cancellationToken);
        return result.ExitCode == 0 && !result.TimedOut
            ? result
            : throw new InvalidOperationException($"{what} failed: {Tail(SecretMasker.Mask(result.Stderr + result.Stdout))}");
    }

    private static string Tail(string text) => text.Length <= 500 ? text.Trim() : text[^500..].Trim();
}

/// <summary>The issue's earlier design in the designer's worktree (ADR-185): its commit, or null with why there is none.</summary>
public sealed record EarlierDesign(string? Commit, string Reason)
{
    public static EarlierDesign None(string reason) => new(null, reason);
}

/// <summary>What a designer run ended in: the executor's check, the move, the comment, and the design's commit when pushed.</summary>
public sealed record DesignOutcome(WorkCheck Check, IssueDecision Decision, string Comment, bool Posted);

/// <summary>
/// The end of a UX designer run with a valid output (ADR-063). The model wrote only the mockup; the
/// executor checks that nothing else changed and the screens it names exist, writes the brief and
/// the tokens from the output, takes the screenshots, commits all of it on `factory/N-design`, runs
/// the workspace's checks (the secret scan; only the design's folder), pushes the branch and asks
/// Daniel: the comment shows the screenshots, and the move to needs-human records the design's
/// commit, which is what `/approve` approves and the developer later builds on. A failed check
/// moves the issue to needs-human by system on <c>checks_failed</c> and pushes nothing.
/// In a redesign the worktree began with the earlier design (ADR-185): what the executor writes itself
/// is cleared before the check, and so are the pages the output no longer names.
/// </summary>
public sealed class DesignRun(TransitionRules rules, IssueStage stage, ISandbox sandbox, IGitHubTokenSource? tokens,
    DevelopmentWorkspace workspace, DesignTools tools, Workspace work, string baseSha, bool redesign = false)
{
    public const string ChecksFailed = DevelopmentRun.ChecksFailed;

    /// <summary>The outcome an MVP's design in an approved style moves on (transitions.yml, by system, ADR-098).</summary>
    public const string StyleApproved = "style_approved";
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(2);

    public async Task<DesignOutcome> FinishAsync(StageRequest request, StageResult result, string from, bool post, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(result);
        var output = result.Output ?? throw new InvalidOperationException("a designer run without output has nothing to check");
        var repo = request.Product.MainRepo;
        var check = await PrepareCommitAsync(request, output, cancellationToken);
        if (check.Passed)
        {
            check = await workspace.CheckAsync(request.Product, work, baseSha, TimeSpan.Zero, DevelopmentRun.PublicUrl(repo), cancellationToken, onlyUnder: DesignFiles.Dir(request.Issue));
        }

        if (!check.Passed)
        {
            var stop = rules.Resolve(from, TransitionRules.SystemActor, ChecksFailed);
            var decision = new IssueDecision(stop.To is null ? null : ChecksFailed, stop.To, check.Reason, [], null)
            {
                Summary = stop.To == TransitionRules.NeedsHuman ? HumanBrief.Clean($"The UX designer's work failed the factory's checks ({check.Reason}), so nothing was pushed. Send it back with a hint (/answer) or end it (/reject).") : null,
            };
            var failed = DesignMarkdown.Failed(check, work.Branch, result.TraceId);
            if (post)
            {
                await stage.ApplyAsync(repo, request.Issue, request.Role, from, decision, failed, cancellationToken, actor: TransitionRules.SystemActor);
            }

            return new(check, decision, failed, post);
        }

        var asked = stage.Decide(repo, request.Issue, from, request.Role, result) with { HeadSha = check.Head };
        // ADR-098: an MVP's design in a style Daniel already approved goes on without him
        if (stage.Mvp && asked.On == "done" && await ApprovedStyleAsync(request, cancellationToken) is { } style
            && rules.Resolve(from, TransitionRules.SystemActor, StyleApproved) is { To: { } onward })
        {
            asked = new IssueDecision(StyleApproved, onward, $"its tokens are those of {style}, a design Daniel approved, and the product is an MVP", [],
                $"The product is an MVP and this design keeps the approved style of `{style}` (the same tokens), so it goes on to development without waiting for you (ADR-098). Say `/answer` on the PR later if a screen should change.")
            {
                Actor = TransitionRules.SystemActor,
                HeadSha = check.Head,
            };
        }

        var comment = DesignMarkdown.ForReview(output, repo, request.Issue, check.Head!, result.TraceId);
        if (!post)
        {
            return new(check, asked, comment, false);
        }

        if (asked.To is null)
        {
            throw new InvalidOperationException($"transitions.yml has no move for a finished design: {asked.Reason}");
        }

        var token = await (tokens ?? throw new InvalidOperationException("pushing the design needs the factory's GitHub token")).TokenAsync(repo, cancellationToken);
        await workspace.PushAsync(work, check.Head!, DevelopmentRun.PublicUrl(repo), token, cancellationToken);
        await stage.ApplyAsync(repo, request.Issue, request.Role, from, asked, comment, cancellationToken);
        return new(check, asked, comment, true);
    }

    /// <summary>
    /// In the sandbox: only the mockup changed, and as the rules allow; then the executor's own files,
    /// the screenshots, and one commit. Passed means a commit is ready for the workspace's checks.
    /// </summary>
    private async Task<WorkCheck> PrepareCommitAsync(StageRequest request, JsonObject output, CancellationToken cancellationToken)
    {
        var box = request.Product.Sandbox;
        var dir = DesignFiles.Dir(request.Issue);
        var screens = DesignMarkdown.Screens(output);
        if (redesign && await ClearEarlierAsync(box, $"{work.Worktree}/{dir}", screens, cancellationToken) is { } stuck)
        {
            return stuck;
        }

        var status = await sandbox.ExecAsync(box, ["git", "status", "--porcelain=v1", "-z", "--untracked-files=all"], work.Worktree, GitTimeout, cancellationToken);
        if (status.ExitCode != 0)
        {
            return Fail("git status failed in the worktree");
        }

        var sizes = await sandbox.ExecAsync(box, ["sh", "-c", "[ -d \"$1\" ] && find \"$1\" -type f -printf '%s %P\\n' || true", "sizes", $"{work.Worktree}/{dir}/{DesignFiles.Mockup}"], work.Worktree, GitTimeout, cancellationToken);
        if (DesignCheck.Changes(status.Stdout, sizes.Stdout, dir, screens) is { } wrong)
        {
            return Fail(wrong, status.Stdout.Replace('\0', '\n'));
        }

        string css, json;
        try
        {
            var tokensNode = output["tokens"] as JsonObject ?? throw new FormatException("the output has no tokens");
            css = DesignTokens.Css(tokensNode, request.Issue);
            json = DesignTokens.Json(tokensNode);
        }
        catch (FormatException ex)
        {
            return Fail(ex.Message);
        }

        var root = $"{work.Worktree}/{dir}";
        await tools.WriteAsync(box, $"{root}/{DesignFiles.Brief}", DesignMarkdown.BriefFile(output, request.Issue), cancellationToken);
        await tools.WriteAsync(box, $"{root}/{DesignFiles.TokensJson}", json, cancellationToken);
        await tools.WriteAsync(box, $"{root}/{DesignFiles.TokensCss}", css, cancellationToken);

        var shots = await tools.ScreenshotsAsync(box, root, $"{root}/{DesignFiles.Screens}", cancellationToken);
        if (shots.TimedOut || shots.ExitCode != 0)
        {
            return Fail($"the screenshots failed (exit {shots.ExitCode.ToString(CultureInfo.InvariantCulture)}{(shots.TimedOut ? ", timed out" : "")})", shots.Stderr + shots.Stdout);
        }

        var add = await sandbox.ExecAsync(box, ["git", "add", "--", dir], work.Worktree, GitTimeout, cancellationToken);
        var commit = add.ExitCode == 0
            ? await sandbox.ExecAsync(box, ["git", "commit", "-q", "-m", $"Design for #{request.Issue.ToString(CultureInfo.InvariantCulture)} (ux_designer, ADR-063)"], work.Worktree, GitTimeout, cancellationToken)
            : add;
        return commit.ExitCode == 0
            ? new WorkCheck(true, "the design is committed", null, [])
            : Fail("git add or commit failed in the worktree", commit.Stderr);
    }

    // the folder and the page names are arguments, never spliced into the script
    private const string DropPagesScript =
        """
        cd -- "$1/mockup" 2>/dev/null || exit 0
        shift
        for page in *.html; do
          [ -e "$page" ] || continue
          keep=
          for name in "$@"; do if [ "$page" = "$name" ]; then keep=1; fi; done
          [ -n "$keep" ] || rm -f -- "$page" || exit 1
        done
        """;

    /// <summary>
    /// The earlier design's files that aren't the designer's to keep (ADR-185): the executor's own, which it writes again
    /// from this output, and the pages the output doesn't name, which the designer has no tool to delete.
    /// </summary>
    private async Task<WorkCheck?> ClearEarlierAsync(string box, string root, IReadOnlyList<string> screens, CancellationToken cancellationToken)
    {
        string[] own = [DesignFiles.Brief, DesignFiles.TokensJson, DesignFiles.TokensCss, DesignFiles.Screens];
        var cleared = await sandbox.ExecAsync(box, ["rm", "-rf", "--", .. own.Select(f => $"{root}/{f}")], work.Worktree, GitTimeout, cancellationToken);
        if (cleared.ExitCode == 0)
        {
            cleared = await sandbox.ExecAsync(box, ["sh", "-c", DropPagesScript.ReplaceLineEndings("\n"), "drop-pages", root, .. screens], work.Worktree, GitTimeout, cancellationToken);
        }

        return cleared.ExitCode == 0 ? null : Fail("clearing the earlier design's files failed in the worktree", cleared.Stderr);
    }

    /// <summary>
    /// The design folder on main whose tokens.json is byte for byte this design's (ADR-098), or null. Every design on
    /// main was approved by Daniel before it was built, so the same tokens mean the same, approved style.
    /// </summary>
    private async Task<string?> ApprovedStyleAsync(StageRequest request, CancellationToken cancellationToken)
    {
        var box = request.Product.Sandbox;
        var mine = $"{DesignFiles.Dir(request.Issue)}/{DesignFiles.TokensJson}";
        var all = await sandbox.ExecAsync(box, ["git", "ls-tree", "-r", "--name-only", baseSha, "--", "design"], work.Worktree, GitTimeout, cancellationToken);
        if (all.ExitCode != 0)
        {
            return null;
        }

        var ours = await sandbox.ExecAsync(box, ["git", "show", "HEAD:" + mine], work.Worktree, GitTimeout, cancellationToken);
        if (ours.ExitCode != 0)
        {
            return null;
        }

        foreach (var path in DesignCheck.ApprovedTokens(all.Stdout, mine))
        {
            var theirs = await sandbox.ExecAsync(box, ["git", "show", $"{baseSha}:{path}"], work.Worktree, GitTimeout, cancellationToken);
            if (theirs.ExitCode == 0 && theirs.Stdout == ours.Stdout)
            {
                return path[..path.LastIndexOf('/')];
            }
        }

        return null;
    }

    private static WorkCheck Fail(string reason, string? output = null) => new(false, reason, null, [], output);
}

/// <summary>The deterministic rules for what a designer may leave in its worktree (ADR-063).</summary>
public static partial class DesignCheck
{
    /// <summary>
    /// The tokens.json files of other designs in a `git ls-tree -r --name-only` listing of main (ADR-098), the newest
    /// issue first: design/issue-&lt;N&gt;/tokens.json only, never <paramref name="mine"/>.
    /// </summary>
    public static IReadOnlyList<string> ApprovedTokens(string listing, string mine)
    {
        ArgumentNullException.ThrowIfNull(listing);
        return [.. listing.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => (Path: p, Match: TokensPath().Match(p)))
            .Where(x => x.Match.Success && x.Path != mine)
            .OrderByDescending(x => int.Parse(x.Match.Groups[1].Value, CultureInfo.InvariantCulture))
            .Select(x => x.Path)];
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^design/issue-([0-9]{1,9})/tokens\.json$")]
    private static partial System.Text.RegularExpressions.Regex TokensPath();

    /// <summary>
    /// Why an earlier design can't be put back (ADR-185), or null when it can: <paramref name="listing"/> is
    /// `git ls-tree -r -l -z` of its folder, which must hold only plain files (no link, no submodule) where a design has
    /// them, with the mockup inside the limits of <see cref="Changes"/>.
    /// </summary>
    public static string? Earlier(string listing, string dir)
    {
        ArgumentNullException.ThrowIfNull(listing);
        var mockup = 0;
        foreach (var entry in listing.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            // <mode> SP <type> SP <object> SP <size, padded> TAB <path>
            var tab = entry.IndexOf('\t', StringComparison.Ordinal);
            string[] fields = tab < 0 ? [] : entry[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 4)
            {
                return "git ls-tree printed something the factory can't read";
            }

            var path = entry[(tab + 1)..];
            if (fields[0] is not ("100644" or "100755") || fields[1] != "blob" || !long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var bytes))
            {
                return $"{Shown(path)} isn't a plain file";
            }

            var name = path.StartsWith(dir + "/", StringComparison.Ordinal) ? path[(dir.Length + 1)..] : "";
            var parts = name.Split('/');
            if (name is DesignFiles.Brief or DesignFiles.TokensJson or DesignFiles.TokensCss
                || (parts is [DesignFiles.Screens, var shot] && Path.GetExtension(shot) == ".png"))
            {
                continue;
            }

            if (parts is not [DesignFiles.Mockup, var page] || !DesignFiles.MockupExtensions.Contains(Path.GetExtension(page)))
            {
                return $"{Shown(path)} isn't a design's file";
            }

            if (bytes > DesignFiles.MaxMockupBytes)
            {
                return $"{Shown(path)} is larger than {(DesignFiles.MaxMockupBytes / 1000).ToString(CultureInfo.InvariantCulture)} kB";
            }

            mockup++;
        }

        return mockup switch
        {
            0 => "it has no mockup",
            > DesignFiles.MaxMockupFiles => $"its mockup has more than {DesignFiles.MaxMockupFiles.ToString(CultureInfo.InvariantCulture)} files",
            _ => null,
        };
    }

    /// <summary>
    /// Why the worktree's changes aren't a mockup, or null when they are: `git status -z` shows only new
    /// files under <c>dir/mockup/</c>, of the allowed kinds, sizes and number, and every screen the
    /// output names is one of them. <paramref name="sizes"/> is `find -printf '%s %P\n'` of the mockup folder.
    /// </summary>
    public static string? Changes(string porcelainZ, string sizes, string dir, IReadOnlyList<string> screens)
    {
        ArgumentNullException.ThrowIfNull(porcelainZ);
        ArgumentNullException.ThrowIfNull(screens);
        var mockup = $"{dir}/{DesignFiles.Mockup}/";
        var files = new List<string>();
        foreach (var entry in porcelainZ.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry.Length < 4)
            {
                return "git status printed something the factory can't read";
            }

            var (code, path) = (entry[..2], entry[3..]);
            if (code != "??" || !path.StartsWith(mockup, StringComparison.Ordinal))
            {
                return $"the designer may only add files under {mockup}, but it changed {Shown(path)}";
            }

            var name = path[mockup.Length..];
            if (name.Contains('/', StringComparison.Ordinal) || !DesignFiles.MockupExtensions.Contains(Path.GetExtension(name)))
            {
                return $"the mockup is flat HTML, CSS and SVG files; {Shown(path)} isn't one";
            }

            files.Add(name);
        }

        if (files.Count == 0)
        {
            return $"the designer wrote no mockup under {mockup}";
        }

        if (files.Count > DesignFiles.MaxMockupFiles)
        {
            return $"the mockup has {files.Count.ToString(CultureInfo.InvariantCulture)} files; at most {DesignFiles.MaxMockupFiles.ToString(CultureInfo.InvariantCulture)}";
        }

        foreach (var line in (sizes ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var space = line.IndexOf(' ', StringComparison.Ordinal);
            if (space > 0 && long.TryParse(line[..space], NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) && bytes > DesignFiles.MaxMockupBytes)
            {
                return $"{Shown(mockup + line[(space + 1)..])} is larger than {(DesignFiles.MaxMockupBytes / 1000).ToString(CultureInfo.InvariantCulture)} kB";
            }
        }

        var missing = screens.Where(s => !files.Contains(s, StringComparer.Ordinal)).ToList();
        return missing.Count > 0
            ? $"the output names screens the mockup doesn't have: {string.Join(", ", missing.Take(3).Select(Shown))}"
            : null;
    }

    private static string Shown(string path) => "`" + (path.Length <= 80 ? path : path[..80] + "…").Replace("`", "", StringComparison.Ordinal) + "`";
}

/// <summary>The design's comment for Daniel and its brief.md; the model's text is shown as its own, links only to Awwwards.</summary>
public static partial class DesignMarkdown
{
    /// <summary>The pages the output names, as file names (schema-checked).</summary>
    public static IReadOnlyList<string> Screens(JsonObject output) =>
        output["screens"] is JsonArray screens
            ? [.. screens.OfType<JsonObject>().Select(s => s["file"]?.GetValue<string>() ?? "").Where(f => f.Length > 0)]
            : [];

    public static string BriefFile(JsonObject output, int issue)
    {
        ArgumentNullException.ThrowIfNull(output);
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"# Design brief for #{issue.ToString(CultureInfo.InvariantCulture)}").AppendLine();
        sb.AppendLine("Written by the factory's UX designer (ADR-063). Build the screens in `mockup/` with the tokens in `tokens.css`; the screenshots are in `screens/`.").AppendLine();
        sb.AppendLine(Text(output["design_brief"])).AppendLine();
        Screens(sb, output, null, issue, null);
        References(sb, output);
        return sb.ToString();
    }

    public static string ForReview(JsonObject output, string repo, int issue, string head, string? traceId)
    {
        ArgumentNullException.ThrowIfNull(output);
        var dir = DesignFiles.Dir(issue);
        var sb = new StringBuilder();
        sb.AppendLine("## Design for review").AppendLine();
        sb.AppendLine(Text(output["design_brief"])).AppendLine();
        Screens(sb, output, repo, issue, head);
        sb.AppendLine("### Design tokens").AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"The developer must use these, from [`{dir}/{DesignFiles.TokensCss}`](https://github.com/{repo}/blob/{head}/{dir}/{DesignFiles.TokensCss}).").AppendLine();
        sb.AppendLine("| Token | Value |").AppendLine("| --- | --- |");
        if (output["tokens"] is JsonObject tokens)
        {
            foreach (var (group, prefix) in DesignTokens.Groups)
            {
                if (tokens[group] is JsonObject values)
                {
                    foreach (var (name, value) in DesignTokens.Pairs(group, values))
                    {
                        var swatch = group == "color" ? " ■" : "";
                        sb.AppendLine(CultureInfo.InvariantCulture, $"| `--{prefix}-{name}` | `{value.Replace("|", "/", StringComparison.Ordinal)}`{swatch} |");
                    }
                }
            }
        }

        sb.AppendLine();
        References(sb, output);
        sb.AppendLine(CultureInfo.InvariantCulture, $"Branch `{DesignFiles.Branch(issue)}` at `{head[..12]}`. ");
        sb.AppendLine("Approve the design with `/approve`, or ask for changes with `/answer <what to change>`; `/reject <reason>` ends the ticket. After the approval the developer builds the screens with these tokens, on top of this commit.").AppendLine();
        if (output["injection_suspected"]?.GetValue<bool>() == true)
        {
            sb.AppendLine("> ⚠️ The designer reported text aimed at the factory's agents in its inputs or in what the Awwwards tools returned. It moved nothing; look before approving.").AppendLine();
        }

        sb.AppendLine(OutputMarkdown.FooterStart("ux_designer") + (traceId is null ? "" : $", trace `{traceId}`") + ".</sub>");
        return sb.ToString();
    }

    public static string Failed(WorkCheck check, string branch, string? traceId)
    {
        ArgumentNullException.ThrowIfNull(check);
        var sb = new StringBuilder();
        sb.AppendLine("## The UX designer's work didn't pass the factory's checks").AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"{check.Reason}. Nothing was pushed; the work stays on `{branch}` in the sandbox.").AppendLine();
        if (check.Output is { Length: > 0 } output)
        {
            var text = SecretMasker.Mask(output.Trim());
            text = text.Length <= DevelopmentMarkdown.MaxOutput ? text : "…\n" + text[^DevelopmentMarkdown.MaxOutput..];
            var fence = Diagnosis.Fence(text);
            sb.AppendLine(fence + "text").AppendLine(text).AppendLine(fence).AppendLine();
        }

        sb.AppendLine("Answer with `/answer <what to do>` to send it back to the designer, or `/reject <reason>`.").AppendLine();
        sb.AppendLine(OutputMarkdown.FooterStart("ux_designer") + (traceId is null ? "" : $", trace `{traceId}`") + ".</sub>");
        return sb.ToString();
    }

    /// <summary>Each screen with its purpose; with a repo and commit, its screenshots and its mockup on GitHub.</summary>
    private static void Screens(StringBuilder sb, JsonObject output, string? repo, int issue, string? head)
    {
        sb.AppendLine("### Screens").AppendLine();
        foreach (var screen in (output["screens"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var file = screen["file"]?.GetValue<string>() ?? "";
            if (!PageName().IsMatch(file))
            {
                continue;
            }

            sb.AppendLine(CultureInfo.InvariantCulture, $"**{Line(screen["title"])}**: {Line(screen["purpose"])}").AppendLine();
            if (repo is not null && head is not null)
            {
                var raw = $"https://raw.githubusercontent.com/{repo}/{head}";
                sb.AppendLine(string.Join(" ", DesignFiles.Sizes.Select(size =>
                    $"<img alt=\"{file[..^".html".Length]} at {size} size\" src=\"{raw}/{DesignFiles.Screenshot(issue, file, size)}\" width=\"{(size == "desktop" ? 560 : 200)}\">")));
                sb.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"Mockup: [`{DesignFiles.Mockup}/{file}`](https://github.com/{repo}/blob/{head}/{DesignFiles.Dir(issue)}/{DesignFiles.Mockup}/{file})").AppendLine();
            }
            else
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"`{DesignFiles.Mockup}/{file}`; screenshots `{string.Join("`, `", DesignFiles.Sizes.Select(s => DesignFiles.Screenshot(issue, file, s)[(DesignFiles.Dir(issue).Length + 1)..]))}`").AppendLine();
            }
        }
    }

    /// <summary>The references: a link only to a page on www.awwwards.com (schema and here), any other text as plain text.</summary>
    private static void References(StringBuilder sb, JsonObject output)
    {
        if (output["references"] is not JsonArray { Count: > 0 } references)
        {
            return;
        }

        sb.AppendLine("### References (inspiration only, from Awwwards)").AppendLine();
        foreach (var reference in references.OfType<JsonObject>())
        {
            var url = reference["url"]?.GetValue<string>() ?? "";
            var title = Line(reference["title"]).Replace("[", "(", StringComparison.Ordinal).Replace("]", ")", StringComparison.Ordinal);
            var link = AwwwardsUrl().IsMatch(url) ? $"[{title}]({url})" : title;
            sb.AppendLine(CultureInfo.InvariantCulture, $"- {link}: {Line(reference["takeaway"])}");
        }

        sb.AppendLine();
    }

    private static string Text(JsonNode? node) => (node?.GetValue<string>() ?? "").Trim();

    private static string Line(JsonNode? node) => Text(node).ReplaceLineEndings(" ");

    [GeneratedRegex("^https://www\\.awwwards\\.com/[A-Za-z0-9/_.-]{0,280}$")]
    private static partial Regex AwwwardsUrl();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}\\.html$")]
    private static partial Regex PageName();
}
