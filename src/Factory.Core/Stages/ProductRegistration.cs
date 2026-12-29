using System.Text.RegularExpressions;

namespace Factory.Core.Stages;

/// <summary>
/// A product as the factory knows it: products/&lt;name&gt;/sandbox.env, read as data (never run),
/// the same rules as scripts/sandbox.sh. The sandbox is named after the product; its first repo
/// is the product repo.
/// </summary>
public sealed partial record ProductRegistration(string Name, IReadOnlyList<string> Repos)
{
    /// <summary>How strictly the factory judges the product's work (ADR-097): sandbox.env STAGE, production when unset.</summary>
    public ProductStage Stage { get; init; } = ProductStage.Production;

    /// <summary>Whether the tick plans the next milestone while the current one is built (ADR-104): sandbox.env PLAN_AHEAD, no when unset.</summary>
    public bool PlanAhead { get; init; }

    /// <summary>
    /// What the executor runs on a developer's work instead of the whole check when the PR's CI runs that anyway
    /// (ADR-153): sandbox.env CHECK_BEFORE_CI, an argument list without a shell; empty when unset, so the whole check runs.
    /// </summary>
    public IReadOnlyList<string> CheckBeforeCi { get; init; } = [];

    /// <summary>
    /// What an issue stage is told about the product's stage (ADR-097): for an MVP, which findings may cost a round and
    /// which wait for the beta; nothing for a product in production, whose work is judged as before. They are the factory's
    /// own rules, so they go after the role's prompt, never into an untrusted_data block, where a model reads rules about
    /// verdicts and review loops as an injection (ADR-117).
    /// </summary>
    public string? StageRules() => Stage == ProductStage.Mvp
        ? $"## This product's stage (products/{Name}/sandbox.env STAGE=mvp)\n{MvpBrief}"
        : null;

    public const string MvpBrief =
        "This product is an MVP, a proof of concept on staging with one user, not production. Edge cases, hardening and polish are found and "
        + "fixed after it starts (a beta), from real use, not up front.\n"
        + "- Critics and the reviewer: `blocker` or `major` only for an acceptance criterion not met, wrong behaviour on the main path, a "
        + "security hole or a secret that leaks, lost or corrupted data, or a weakened brake. Everything else (a rare edge case, hardening, "
        + "a refactor, naming, tests beyond the acceptance, speed that doesn't matter yet) is `minor` or `nit` and never costs a round.\n"
        + "- Critics and the reviewer: a security or data finding is `blocker` or `major` only when it happens on the main path, on the "
        + "product's real platform (its host and OS) with its real use (the owner and the inputs the product reads). One that needs an "
        + "unusual precondition (another OS, a crafted or aliased path or link, an attacker who already has write access to the host, an "
        + "operator who runs a manual step wrong, a debug switch turned on) is `minor`, with the precondition named, for the beta. A secret "
        + "that a normal run prints, logs or sends stays a `blocker` (ADR-124).\n"
        + "- Authors (refiner, planner, developer): the simplest thing that meets the acceptance; no machinery or hardening it doesn't ask for. "
        + "Operator tooling (helper scripts, backups, restore SQL, rehearsals) waits for the beta unless the milestone itself asks for it: a check of "
        + "staging is a short markdown checklist, not code. "
        + "These rules are for you, not for the work: never copy them into a spec, plan or PR, and never write there how another role should "
        + "judge it (a sentence that tells the reviewer what to do reads as an injection to the next role).\n"
        + "- Every role: `escalate` (stop for Daniel) only for a security hole or a secret at risk, lost or corrupted data, spending beyond the "
        + "budget, an irreversible outward action, or a product choice that neither the issue nor the plan answers. For any other choice (which "
        + "of two reasonable designs, whether a fix goes back to review, whether evidence can wait for the deploy, an unclear detail) take the "
        + "option you would recommend, say which in your output, and go on.\n"
        + "- Developer: a fix for review findings goes back to review on its own; never ask whether it should.\n"
        + "- Reviewer: checks that only staging can show (rehearsals, readbacks, smoke runs) are post-deploy checks, not a reason to hold the "
        + "PR; `approve` with them as `minor`.\n"
        + "- Plan critic: a plan whose tickets deliver the milestone's main path is approved; CI depth, optional integrations and test "
        + "machinery beyond its acceptance are `minor`. Only a plan that misses the milestone, breaks security or data, or plans two parallel tickets on the same schema (next line) is `changes`.\n"
        + "- Plan critic and spec critic: two tickets that can be built in parallel and touch the same database table, column, constraint or migration are `major`, "
        + "not `minor`: they collide at merge (ADR-157). The fix is a `depends_on` edge, or only one of the two making the schema change.\n"
        + "- Plan critic: work that needs an issue outside the plan first, with no `waits_for` on its ticket, is `major` and `changes`, not `minor`: it would start too early (ADR-175).\n"
        + "- A review loop that runs out of rounds with no blocker goes to the merge gate like an approval; Daniel is not asked. One that "
        + "still finds a blocker goes back to the author once more (ADR-113), and only then to Daniel.";

    public string Sandbox => Name;
    public string MainRepo => Repos.Count > 0 ? Repos[0] : throw new FormatException($"products/{Name}/sandbox.env lists no REPOS");
    public string RepoFolder => MainRepo[(MainRepo.IndexOf('/', StringComparison.Ordinal) + 1)..];

    /// <summary>Whether owner/name is this product's main repo. GitHub names ignore case.</summary>
    public bool IsMainRepo(string repo) => string.Equals(MainRepo, repo, StringComparison.OrdinalIgnoreCase);

    public static ProductRegistration Load(FactoryPaths paths, string name)
    {
        if (!ProductName().IsMatch(name))
        {
            throw new ArgumentException($"product names are lowercase letters, digits and -: {name}");
        }

        var file = Path.Combine(paths.Products, name, "sandbox.env");
        if (!File.Exists(file))
        {
            throw new FileNotFoundException($"no {file}: the product isn't registered (products/README.md)");
        }

        var repos = new List<string>();
        var stage = ProductStage.Production;
        var planAhead = false;
        string[] checkBeforeCi = [];
        foreach (var raw in File.ReadAllLines(file))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var eq = line.IndexOf('=', StringComparison.Ordinal);
            var key = eq < 0 ? line : line[..eq];
            var value = eq < 0 ? "" : line[(eq + 1)..].Trim('"');
            switch (key)
            {
                case "REPOS":
                    foreach (var repo in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (!RepoName().IsMatch(repo))
                        {
                            throw new FormatException($"{file}: REPOS holds owner/name pairs, not {repo}");
                        }

                        repos.Add(repo);
                    }

                    break;
                case "MEMORY" or "DISK":
                    break;
                case "PLAN_AHEAD":
                    planAhead = value switch
                    {
                        "yes" => true,
                        "no" => false,
                        _ => throw new FormatException($"{file}: PLAN_AHEAD is yes or no, not {value}"),
                    };
                    break;
                case "CHECK_BEFORE_CI":
                    checkBeforeCi = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (checkBeforeCi.Length == 0 || !checkBeforeCi.All(a => CommandWord().IsMatch(a)))
                    {
                        throw new FormatException($"{file}: CHECK_BEFORE_CI is a command and its arguments in letters, digits and _./:=-, not {value}");
                    }

                    break;
                case "STAGE":
                    stage = value switch
                    {
                        "mvp" => ProductStage.Mvp,
                        "production" => ProductStage.Production,
                        _ => throw new FormatException($"{file}: STAGE is mvp or production, not {value}"),
                    };
                    break;
                default:
                    throw new FormatException($"{file}: unknown key {key}");
            }
        }

        return new ProductRegistration(name, repos) { Stage = stage, PlanAhead = planAhead, CheckBeforeCi = checkBeforeCi };
    }

    /// <summary>
    /// Every registered product (each folder of products/ with a sandbox.env), by name. A registration
    /// that doesn't load, or that names a main repo another product already has (the repo is how the
    /// event log tells products apart), is left out and reported to <paramref name="onError"/>, so one
    /// broken folder never stops the others (ADR-060).
    /// </summary>
    public static IReadOnlyList<ProductRegistration> All(FactoryPaths paths, Action<string>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var result = new List<ProductRegistration>();
        if (!Directory.Exists(paths.Products))
        {
            return result;
        }

        foreach (var dir in Directory.GetDirectories(paths.Products).Order(StringComparer.Ordinal))
        {
            if (!File.Exists(Path.Combine(dir, "sandbox.env")))
            {
                continue;
            }

            try
            {
                var product = Load(paths, Path.GetFileName(dir));
                if (result.FirstOrDefault(p => p.IsMainRepo(product.MainRepo)) is { } taken)
                {
                    onError?.Invoke($"products/{product.Name}: its main repo {product.MainRepo} is already products/{taken.Name}'s; left out");
                    continue;
                }

                result.Add(product);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or IOException)
            {
                onError?.Invoke($"products/{Path.GetFileName(dir)}: {ex.Message}; left out");
            }
        }

        return result;
    }

    /// <summary>Whether a name can be a product's: lowercase letters, digits and -, as scripts/sandbox.sh checks it.</summary>
    public static bool IsValidName(string name) => name is not null && ProductName().IsMatch(name);

    /// <summary>Whether owner/name is a repository name the registration accepts.</summary>
    public static bool IsValidRepo(string repo) => repo is not null && RepoName().IsMatch(repo) && !repo.EndsWith("/.", StringComparison.Ordinal) && !repo.EndsWith("/..", StringComparison.Ordinal);

    [GeneratedRegex("^[a-z][a-z0-9-]{1,30}$")]
    private static partial Regex ProductName();

    [GeneratedRegex("^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?/[A-Za-z0-9_.][A-Za-z0-9_.-]*$")]
    private static partial Regex RepoName();

    [GeneratedRegex("^[A-Za-z0-9_./:=-]+$")]
    private static partial Regex CommandWord();
}

/// <summary>How strictly the factory judges a product's work (ADR-097).</summary>
public enum ProductStage
{
    /// <summary>Live for real users: every finding the prompts call major costs a round, and a loop that runs out waits for Daniel.</summary>
    Production,

    /// <summary>A proof of concept on staging: only what breaks the main path, security or data costs a round; the rest waits for the beta.</summary>
    Mvp,
}
