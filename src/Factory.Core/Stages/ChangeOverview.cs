using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Factory.Core.Risk;

namespace Factory.Core.Stages;

/// <summary>What code read from a change's commits (ADR-172): its size by kind, the packages it adds, and what it does to the database.</summary>
public sealed record ChangeFacts(PrSize Size, IReadOnlyList<string> NewPackages, IReadOnlyList<string> Manifests, SchemaChange Schema)
{
    private static readonly string[] ManifestGlobs =
    [
        "**/*.{csproj,fsproj}", "**/{Directory.Packages.props,package.json,pyproject.toml,go.mod,Cargo.toml,pom.xml,Gemfile,composer.json}",
        "**/requirements*.txt", "**/build.gradle", "**/build.gradle.kts",
    ];

    /// <summary>A file that names the product's dependencies.</summary>
    public static bool IsManifest(string path) => ManifestGlobs.Any(g => Glob.IsMatch(path, g));
}

/// <summary>
/// The block at the top of a developer's PR (ADR-172): what changed, for the person who decides, in a table and diagrams.
/// The facts come from code. The diagram of how it works is the developer's, given as data and drawn here, so no text of
/// a model or a file reaches GitHub as Mermaid or Markdown of its own. It decides nothing.
/// </summary>
public static partial class ChangeOverview
{
    /// <summary>Around the block, so a later round replaces it and nothing else of the description.</summary>
    public const string Start = "<!-- factory:changes -->";
    public const string End = "<!-- /factory:changes -->";

    public const int MaxTables = 8;
    public const int MaxColumns = 12;
    private const int MaxNodes = 12;
    private const int MaxEdges = 16;

    public static string Render(ChangeFacts? facts, JsonObject? output)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Start).AppendLine("## What changed").AppendLine();
        if (facts is null)
        {
            sb.AppendLine("The factory couldn't read the facts of this change.").AppendLine();
        }
        else
        {
            sb.AppendLine("| | |").AppendLine("| --- | --- |");
            sb.AppendLine(CultureInfo.InvariantCulture, $"| **Database** | {Database(facts.Schema)} |");
            sb.AppendLine(CultureInfo.InvariantCulture, $"| **Dependencies** | {Dependencies(facts)} |");
            sb.AppendLine(CultureInfo.InvariantCulture, $"| **Size** | {Size(facts.Size)} |").AppendLine();
        }

        if (Flow(output?["diagram"] as JsonObject) is { } flow)
        {
            sb.AppendLine("### How it works now").AppendLine().AppendLine(flow);
        }

        if (facts is not null && Tables(facts.Schema) is { } tables)
        {
            sb.AppendLine("### Database").AppendLine().AppendLine(tables);
        }

        sb.AppendLine(End);
        return sb.ToString();
    }

    /// <summary>The PR's description with this round's block: in the old one's place, or first when it has none.</summary>
    public static string Replace(string body, string block)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(block);
        var start = body.IndexOf(Start, StringComparison.Ordinal);
        var end = start < 0 ? -1 : body.IndexOf(End, start, StringComparison.Ordinal);
        return end < 0
            ? block.TrimEnd() + "\n\n" + body
            : body[..start] + block.TrimEnd() + body[(end + End.Length)..];
    }

    /// <summary>The description without the block, for the merge gate: Jev reads the diff itself, as before (ADR-013).</summary>
    public static string Without(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var start = body.IndexOf(Start, StringComparison.Ordinal);
        var end = start < 0 ? -1 : body.IndexOf(End, start, StringComparison.Ordinal);
        return end < 0 ? body : body[..start] + body[(end + End.Length)..].TrimStart();
    }

    private static string Database(SchemaChange schema)
    {
        var parts = schema.Tables.Take(MaxTables).Select(t => t.Edit switch
        {
            SchemaEdit.Added => $"new table {Code(t.Name)}",
            SchemaEdit.Removed => $"**removes table {Code(t.Name)}**",
            _ when t.Columns.Count == 0 => $"{Code(t.Name)}: keys or indexes",
            _ => $"{Code(t.Name)}: {string.Join(", ", t.Columns.Take(MaxColumns).Select(Column))}{More(t.Columns.Count, MaxColumns)}",
        }).ToList();
        if (schema.Tables.Count > MaxTables)
        {
            parts.Add($"{Num(schema.Tables.Count - MaxTables)} more tables");
        }

        if (schema.Unread > 0)
        {
            parts.Add($"{Num(schema.Unread)} migration step{(schema.Unread == 1 ? "" : "s")} not read here, see the diff");
        }

        return parts.Count == 0 ? "no migration" : string.Join("<br>", parts);

        static string Column(ColumnChange c) => c.Edit switch
        {
            SchemaEdit.Added => $"new {Code(c.Name)}",
            SchemaEdit.Removed => $"**removes {Code(c.Name)}**",
            _ => $"changes {Code(c.Name)}",
        };
    }

    private static string Dependencies(ChangeFacts facts) =>
        facts.NewPackages.Count > 0 ? "new: " + string.Join(", ", facts.NewPackages.Take(MaxColumns).Select(Code)) + More(facts.NewPackages.Count, MaxColumns)
        : facts.Manifests.Count > 0 ? "no new NuGet package; changes " + string.Join(", ", facts.Manifests.Take(3).Select(Code)) + More(facts.Manifests.Count, 3)
        : "none changed";

    private static string Size(PrSize size)
    {
        var kinds = new[] { ("code", size.Code), ("tests", size.Tests), ("docs", size.Docs), ("design", size.Design), ("generated", size.Generated) };
        return $"{Num(size.Files)} file{(size.Files == 1 ? "" : "s")}; changed lines: "
            + string.Join(", ", kinds.Where(k => k.Item2 > 0).Select(k => $"{k.Item1} {Num(k.Item2)}").DefaultIfEmpty("none"));
    }

    private static string? Tables(SchemaChange schema)
    {
        var tables = schema.Tables.Take(MaxTables).ToList();
        if (tables.Count == 0)
        {
            return null;
        }

        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var sb = new StringBuilder("```mermaid\nerDiagram\n");
        foreach (var t in tables)
        {
            var word = t.Edit switch { SchemaEdit.Added => "new", SchemaEdit.Removed => "removed", _ => "changed" };
            sb.Append(CultureInfo.InvariantCulture, $"  {Id(t.Name)}[\"{Label(t.Name)} ({word})\"]");
            if (t.Columns.Count == 0)
            {
                sb.Append('\n');
                continue;
            }

            sb.Append(" {\n");
            foreach (var c in t.Columns.Take(MaxColumns))
            {
                // in a new table every column is new, so only a changed table's columns say so
                var note = t.Edit == SchemaEdit.Added ? "" : c.Edit switch { SchemaEdit.Added => " \"new\"", SchemaEdit.Removed => " \"removed\"", _ => " \"changed\"" };
                sb.Append(CultureInfo.InvariantCulture, $"    {Word(c.Type, "column")} {Word(c.Name, "unnamed")}{note}\n");
            }

            sb.Append("  }\n");
        }

        foreach (var (table, other) in tables.SelectMany(t => t.References.Take(MaxTables).Select(r => (t.Name, r))))
        {
            if (!ids.ContainsKey(other))
            {
                sb.Append(CultureInfo.InvariantCulture, $"  {Id(other)}[\"{Label(other)}\"]\n");
            }

            sb.Append(CultureInfo.InvariantCulture, $"  {Id(other)} ||--o{{ {Id(table)} : \"\"\n");
        }

        return sb.Append("```\n").ToString();

        string Id(string name)
        {
            if (!ids.TryGetValue(name, out var id))
            {
                ids[name] = id = "t" + Num(ids.Count);
            }

            return id;
        }
    }

    /// <summary>The developer's diagram; null without one worth drawing. An arrow to a step that isn't there is left out.</summary>
    private static string? Flow(JsonObject? diagram)
    {
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var sb = new StringBuilder();
        foreach (var n in (diagram?["steps"] as JsonArray ?? []).OfType<JsonObject>().Take(MaxNodes))
        {
            if (Text(n["id"]) is { } id && Text(n["label"]) is { } label && ids.TryAdd(id, "s" + Num(ids.Count)))
            {
                sb.Append(CultureInfo.InvariantCulture, $"  {ids[id]}[\"{Label(label)}\"]:::{Change(n)}\n");
            }
        }

        var arrows = 0;
        foreach (var e in (diagram?["arrows"] as JsonArray ?? []).OfType<JsonObject>().Take(MaxEdges))
        {
            if (Text(e["from"]) is { } from && Text(e["to"]) is { } to && ids.TryGetValue(from, out var a) && ids.TryGetValue(to, out var b))
            {
                var label = Text(e["label"]) is { } l ? $"|\"{Label(l)}\"|" : "";
                sb.Append(CultureInfo.InvariantCulture, $"  {a} {(Change(e) == "removed" ? "-.->" : "-->")}{label} {b}\n");
                arrows++;
            }
        }

        if (ids.Count < 2 || arrows == 0)
        {
            return null;
        }

        return "Drawn by the developer. Green is new, amber is changed, red and dashed is removed, grey was there before.\n\n"
            + "```mermaid\nflowchart TD\n"
            + "  classDef same fill:#eaeef2,stroke:#8c959f,color:#1f2328\n"
            + "  classDef new fill:#dafbe1,stroke:#1a7f37,color:#1f2328,stroke-width:2px\n"
            + "  classDef changed fill:#fff8c5,stroke:#9a6700,color:#1f2328,stroke-width:2px\n"
            + "  classDef removed fill:#ffebe9,stroke:#cf222e,color:#1f2328,stroke-dasharray:4\n"
            + sb + "```\n";

        static string Change(JsonObject o) => Text(o["change"]) is { } c and ("new" or "changed" or "removed") ? c : "same";
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    /// <summary>Text inside a Mermaid label's quotes: one line, and every character with a meaning there as its entity.</summary>
    private static string Label(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in SecretMasker.Mask(text).ReplaceLineEndings(" "))
        {
            sb.Append(c switch
            {
                '"' => "#quot;",
                '#' => "#35;",
                '<' => "#lt;",
                '>' => "#gt;",
                '`' => "'",
                _ when char.IsControl(c) => " ",
                _ => c.ToString(),
            });
        }

        return sb.ToString();
    }

    /// <summary>A column's name or type as Mermaid reads one: a single word that starts with a letter.</summary>
    private static string Word(string text, string otherwise)
    {
        var word = NotWord().Replace(text.Trim(), "_").Trim('_');
        return word.Length == 0 ? otherwise : char.IsAsciiLetter(word[0]) ? word : "c_" + word;
    }

    private static string Code(string text) =>
        $"`{SecretMasker.Mask(text).ReplaceLineEndings(" ").Replace("`", "", StringComparison.Ordinal).Replace("|", "\\|", StringComparison.Ordinal)}`";

    private static string More(int count, int shown) => count > shown ? $" and {Num(count - shown)} more" : "";

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);

    [GeneratedRegex("[^A-Za-z0-9_]+")]
    private static partial Regex NotWord();
}
