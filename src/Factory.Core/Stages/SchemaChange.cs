using System.Text.RegularExpressions;
using Factory.Core.Risk;

namespace Factory.Core.Stages;

/// <summary>What a change does to a table or a column.</summary>
public enum SchemaEdit
{
    Added,
    Changed,
    Removed,
}

public sealed record ColumnChange(string Name, string Type, SchemaEdit Edit);

/// <summary>One table a change touches; <c>Edit</c> is about the table itself, <c>References</c> the tables its new foreign keys point to.</summary>
public sealed record TableChange(string Name, SchemaEdit Edit, IReadOnlyList<ColumnChange> Columns, IReadOnlyList<string> References);

/// <summary>
/// What a change's migrations do to the database (ADR-172), read by code from the files it adds. It reads two kinds: SQL
/// and Entity Framework Core. It reads the common statements only and never decides anything: a statement it doesn't know
/// counts as unread, so the overview says that there is more.
/// </summary>
public sealed partial record SchemaChange(IReadOnlyList<TableChange> Tables, int Unread)
{
    /// <summary>The files that hold a migration's steps forward; generated snapshots and steps back say nothing new.</summary>
    public static bool IsMigration(string path) =>
        Glob.IsMatch(path, "**/{migrations,migration}/**") && !NotSteps.Any(g => Glob.IsMatch(path, g));

    // the glob's alternation takes plain words only
    private static readonly string[] NotSteps =
        ["**/*.Designer.cs", "**/*ModelSnapshot.cs", "**/*.down.sql", "**/down.sql", "**/*.{md,lock,toml,json}"];

    public static SchemaChange Read(IEnumerable<(string Path, string Text)> migrations)
    {
        ArgumentNullException.ThrowIfNull(migrations);
        var schema = new Builder();
        foreach (var (path, text) in migrations.OrderBy(m => m.Path, StringComparer.Ordinal))
        {
            if (path.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            {
                Sql(text, schema);
            }
            else if (text.Contains("MigrationBuilder", StringComparison.Ordinal))
            {
                EntityFramework(text, schema);
            }
            else
            {
                schema.Unread++;
            }
        }

        return schema.Build();
    }

    private static void EntityFramework(string text, Builder schema)
    {
        var up = text.IndexOf("void Up(", StringComparison.Ordinal);
        var down = text.IndexOf("void Down(", StringComparison.Ordinal);
        var body = up < 0 ? text : down > up ? text[up..down] : text[up..];
        var starts = EfCall().Matches(body);
        for (var i = 0; i < starts.Count; i++)
        {
            var call = body[starts[i].Index..(i + 1 < starts.Count ? starts[i + 1].Index : body.Length)];
            var name = Argument(call, "name");
            var table = Argument(call, "table");
            switch (starts[i].Groups["op"].Value)
            {
                case "CreateTable" when name is not null:
                    var columns = EfColumn().Matches(call).Select(m => (m.Groups["name"].Value, Argument(m.Groups["args"].Value, "type") ?? m.Groups["clr"].Value));
                    schema.Create(name, columns, EfPrincipal().Matches(call).Select(m => m.Groups["table"].Value));
                    break;
                case "DropTable" when name is not null:
                    schema.Drop(name);
                    break;
                case "RenameTable" when name is not null && Argument(call, "newName") is { } renamed:
                    schema.Rename(name, renamed);
                    break;
                case "AddColumn" when name is not null && table is not null:
                    schema.Column(table, name, Argument(call, "type") ?? starts[i].Groups["clr"].Value, SchemaEdit.Added);
                    break;
                case "AlterColumn" when name is not null && table is not null:
                    schema.Column(table, name, Argument(call, "type") ?? starts[i].Groups["clr"].Value, SchemaEdit.Changed);
                    break;
                case "DropColumn" when name is not null && table is not null:
                    schema.Column(table, name, "", SchemaEdit.Removed);
                    break;
                case "RenameColumn" when name is not null && table is not null && Argument(call, "newName") is { } renamed:
                    schema.Column(table, name, "", SchemaEdit.Removed);
                    schema.Column(table, renamed, "", SchemaEdit.Added);
                    break;
                case "AddForeignKey" when table is not null && Argument(call, "principalTable") is { } principal:
                    schema.Reference(table, principal);
                    break;
                // keys, indexes and constraints are details of the tables above
                case "CreateIndex" or "DropIndex" or "RenameIndex" or "AddPrimaryKey" or "DropPrimaryKey" or "DropForeignKey"
                    or "AddUniqueConstraint" or "DropUniqueConstraint" or "AddCheckConstraint" or "DropCheckConstraint":
                    if (table is not null)
                    {
                        schema.Touch(table);
                    }

                    break;
                default:
                    schema.Unread++;
                    break;
            }
        }
    }

    private static string? Argument(string call, string name)
    {
        var m = Regex.Match(call, $@"(?<![A-Za-z]){name}:\s*""(?<v>[^""]*)""", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return m.Success ? m.Groups["v"].Value : null;
    }

    private static void Sql(string text, Builder schema)
    {
        foreach (var statement in Split(SqlComment().Replace(text, " "), ';').Select(s => s.Trim()).Where(s => s.Length > 0))
        {
            if (SqlCreate().Match(statement) is { Success: true } create)
            {
                var parts = Split(create.Groups["body"].Value, ',').Select(p => p.Trim()).ToList();
                var columns = parts.Where(p => !SqlConstraint().IsMatch(p)).Select(p => SqlColumn().Match(p)).Where(m => m.Success)
                    .Select(m => (Name(m.Groups["name"].Value), m.Groups["type"].Value.Trim()));
                schema.Create(Name(create.Groups["table"].Value), columns, References(create.Groups["body"].Value));
            }
            else if (SqlDrop().Match(statement) is { Success: true } drop)
            {
                schema.Drop(Name(drop.Groups["table"].Value));
            }
            else if (SqlAlter().Match(statement) is { Success: true } alter)
            {
                var table = Name(alter.Groups["table"].Value);
                schema.Touch(table);
                foreach (var action in Split(alter.Groups["body"].Value, ',').Select(p => p.Trim()))
                {
                    if (SqlRename().Match(action) is { Success: true } rename)
                    {
                        if (rename.Groups["old"].Success)
                        {
                            schema.Column(table, Name(rename.Groups["old"].Value), "", SchemaEdit.Removed);
                            schema.Column(table, Name(rename.Groups["new"].Value), "", SchemaEdit.Added);
                        }
                        else
                        {
                            schema.Rename(table, Name(rename.Groups["new"].Value));
                        }
                    }
                    else if (SqlAction().Match(action) is { Success: true } change && !SqlConstraint().IsMatch(change.Groups["rest"].Value))
                    {
                        var verb = change.Groups["verb"].Value.ToUpperInvariant();
                        if (SqlColumn().Match(change.Groups["rest"].Value) is { Success: true } column)
                        {
                            schema.Column(table, Name(column.Groups["name"].Value), verb == "ADD" ? column.Groups["type"].Value.Trim() : "",
                                verb switch { "ADD" => SchemaEdit.Added, "DROP" => SchemaEdit.Removed, _ => SchemaEdit.Changed });
                        }
                    }

                    foreach (var other in References(action))
                    {
                        schema.Reference(table, other);
                    }
                }
            }
            else if (!SqlDetail().IsMatch(statement))
            {
                schema.Unread++;
            }
        }
    }

    private static IEnumerable<string> References(string sql) => SqlReferences().Matches(sql).Select(m => Name(m.Groups["table"].Value));

    /// <summary>The last part of a possibly quoted and schema-qualified name.</summary>
    private static string Name(string sql) => sql.Split('.')[^1].Trim('"', '`', '[', ']', ' ');

    /// <summary>Splits outside brackets and quotes.</summary>
    private static List<string> Split(string text, char at)
    {
        var parts = new List<string>();
        var (depth, start, quote) = (0, 0, '\0');
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0')
            {
                quote = c == quote ? '\0' : quote;
            }
            else if (c is '\'' or '"' or '`')
            {
                quote = c;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
            }
            else if (c == at && depth <= 0)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
        }

        parts.Add(text[start..]);
        return parts;
    }

    /// <summary>Several migrations, or several steps of one, can touch the same table: one entry each, in the order first seen.</summary>
    private sealed class Builder
    {
        private readonly List<string> _order = [];
        private readonly Dictionary<string, (SchemaEdit Edit, List<ColumnChange> Columns, List<string> References)> _tables = new(StringComparer.Ordinal);

        public int Unread { get; set; }

        public void Create(string table, IEnumerable<(string Name, string Type)> columns, IEnumerable<string> references)
        {
            Remove(table);
            Add(table, SchemaEdit.Added);
            _tables[table].Columns.AddRange(columns.Select(c => new ColumnChange(c.Name, c.Type, SchemaEdit.Added)));
            foreach (var other in references)
            {
                Reference(table, other);
            }
        }

        public void Drop(string table)
        {
            var created = _tables.TryGetValue(table, out var t) && t.Edit == SchemaEdit.Added;
            Remove(table);
            if (!created)
            {
                Add(table, SchemaEdit.Removed);
            }
        }

        public void Rename(string table, string renamed)
        {
            Drop(table);
            Remove(renamed);
            Add(renamed, SchemaEdit.Added);
        }

        public void Touch(string table) => Add(table, SchemaEdit.Changed);

        public void Column(string table, string name, string type, SchemaEdit edit)
        {
            Touch(table);
            var columns = _tables[table].Columns;
            var i = columns.FindIndex(c => c.Name == name);
            if (i < 0)
            {
                columns.Add(new(name, type, edit));
            }
            else if (columns[i].Edit == SchemaEdit.Added)
            {
                // added here and then altered is still new; added here and then dropped was never there
                if (edit == SchemaEdit.Removed)
                {
                    columns.RemoveAt(i);
                }
                else
                {
                    columns[i] = columns[i] with { Type = type.Length > 0 ? type : columns[i].Type };
                }
            }
            else
            {
                columns[i] = new(name, type, edit == SchemaEdit.Added ? SchemaEdit.Changed : edit);
            }
        }

        public void Reference(string table, string other)
        {
            Touch(table);
            if (other != table && !_tables[table].References.Contains(other))
            {
                _tables[table].References.Add(other);
            }
        }

        public SchemaChange Build() => new([.. _order.Select(t => new TableChange(t, _tables[t].Edit, _tables[t].Columns, _tables[t].References))], Unread);

        private void Add(string table, SchemaEdit edit)
        {
            if (_tables.TryAdd(table, (edit, [], [])))
            {
                _order.Add(table);
            }
        }

        private void Remove(string table)
        {
            _tables.Remove(table);
            _order.Remove(table);
        }
    }

    [GeneratedRegex(@"\bmigrationBuilder\s*\.\s*(?<op>\w+)\s*(?:<(?<clr>[^>]+)>)?\s*\(")]
    private static partial Regex EfCall();

    [GeneratedRegex(@"(?<name>\w+)\s*=\s*table\.Column<(?<clr>[^>]+)>\((?<args>(?:[^()""]|""[^""]*""|\([^()]*\))*)\)")]
    private static partial Regex EfColumn();

    [GeneratedRegex(@"principalTable:\s*""(?<table>[^""]+)""")]
    private static partial Regex EfPrincipal();

    [GeneratedRegex(@"--[^\n]*|/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex SqlComment();

    [GeneratedRegex(@"^CREATE\s+(?:UNLOGGED\s+)?TABLE\s+(?:IF\s+NOT\s+EXISTS\s+)?(?<table>[^\s(]+)\s*\((?<body>.*)\)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SqlCreate();

    [GeneratedRegex(@"^DROP\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?<table>[^\s,]+)", RegexOptions.IgnoreCase)]
    private static partial Regex SqlDrop();

    [GeneratedRegex(@"^ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?(?<table>\S+)\s+(?<body>.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SqlAlter();

    [GeneratedRegex(@"^(?<verb>ADD|DROP|ALTER|MODIFY)\s+(?:COLUMN\s+)?(?:IF\s+(?:NOT\s+)?EXISTS\s+)?(?<rest>.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SqlAction();

    [GeneratedRegex(@"^RENAME\s+(?:(?:COLUMN\s+)?(?<old>(?!TO\b)\S+)\s+)?TO\s+(?<new>\S+)$", RegexOptions.IgnoreCase)]
    private static partial Regex SqlRename();

    [GeneratedRegex(@"^(?:CONSTRAINT|PRIMARY|FOREIGN|UNIQUE|CHECK|EXCLUDE|KEY|INDEX|LIKE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SqlConstraint();

    [GeneratedRegex(@"^(?<name>""[^""]+""|`[^`]+`|\[[^\]]+\]|\w+)(?:\s+(?<type>\w+(?:\s+(?:precision|varying|with(?:out)?\s+time\s+zone))?(?:\s*\([^)]*\))?(?:\[\])?))?", RegexOptions.IgnoreCase)]
    private static partial Regex SqlColumn();

    [GeneratedRegex(@"\bREFERENCES\s+(?<table>[^\s(,]+)", RegexOptions.IgnoreCase)]
    private static partial Regex SqlReferences();

    [GeneratedRegex(@"^(?:BEGIN|COMMIT|SET|CREATE\s+(?:UNIQUE\s+)?INDEX|DROP\s+INDEX|COMMENT)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SqlDetail();
}
