using System.Text.Json.Nodes;
using Factory.Core.Stages;
using Xunit;

namespace Factory.Core.Tests;

// The block at the top of a developer's PR (ADR-172): what the migrations do, and how it is drawn.

public sealed class ChangeOverviewTests
{
    private const string Ef = """
        public partial class AddThings : Migration
        {
            protected override void Up(MigrationBuilder migrationBuilder)
            {
                migrationBuilder.CreateTable(
                    name: "facts",
                    columns: table => new
                    {
                        Id = table.Column<Guid>(type: "uuid", nullable: false),
                        Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false)
                    },
                    constraints: table =>
                    {
                        table.PrimaryKey("PK_facts", x => x.Id);
                        table.ForeignKey(name: "FK_facts_sources", column: x => x.Id, principalTable: "sources", principalColumn: "Id");
                    });
                migrationBuilder.AddColumn<Guid>(name: "Id", table: "events", type: "uuid", nullable: true);
                migrationBuilder.AlterColumn<Guid>(name: "Id", table: "events", type: "uuid", nullable: false, oldClrType: typeof(Guid));
                migrationBuilder.AlterColumn<DateOnly>(name: "Date", table: "events", type: "date", nullable: true);
                migrationBuilder.DropColumn(name: "Old", table: "events");
                migrationBuilder.CreateIndex(name: "IX_events", table: "events", column: "Id");
                migrationBuilder.Sql("UPDATE events SET \"Id\" = \"SourceId\"");
            }

            protected override void Down(MigrationBuilder migrationBuilder)
            {
                migrationBuilder.DropTable(name: "facts");
            }
        }
        """;

    private static SchemaChange Read(string path, string text) => SchemaChange.Read([(path, text)]);

    [Fact]
    public void An_entity_framework_migration_is_read_forward_only()
    {
        var schema = Read("src/Data/Migrations/1_AddThings.cs", Ef);

        Assert.Equal(["facts", "events"], schema.Tables.Select(t => t.Name));
        Assert.Equal(SchemaEdit.Added, schema.Tables[0].Edit);
        Assert.Equal([new("Id", "uuid", SchemaEdit.Added), new("Name", "character varying(100)", SchemaEdit.Added)], schema.Tables[0].Columns);
        Assert.Equal(["sources"], schema.Tables[0].References);
        // added and altered in one change is still new
        Assert.Equal([new("Id", "uuid", SchemaEdit.Added), new("Date", "date", SchemaEdit.Changed), new("Old", "", SchemaEdit.Removed)], schema.Tables[1].Columns);
        Assert.Equal(1, schema.Unread);   // its own SQL: the overview says that there is more
    }

    [Fact]
    public void A_sql_migration_is_read_the_same_way()
    {
        var schema = Read("db/migrations/002_things.sql", """
            -- a comment; with a semicolon
            BEGIN;
            CREATE TABLE IF NOT EXISTS "public"."facts" (
                id uuid PRIMARY KEY,
                price numeric(10, 2) NOT NULL DEFAULT 0,
                note text DEFAULT 'a;b,c',
                source_id uuid REFERENCES sources (id),
                CONSTRAINT facts_price CHECK (price >= 0)
            );
            ALTER TABLE events ADD COLUMN paid boolean NOT NULL DEFAULT false, DROP COLUMN old;
            ALTER TABLE events RENAME COLUMN a TO b;
            ALTER TABLE events ALTER COLUMN day TYPE date;
            DROP TABLE legacy;
            CREATE UNIQUE INDEX ix ON events (b);
            UPDATE events SET paid = true;
            COMMIT;
            """);

        Assert.Equal(["facts", "events", "legacy"], schema.Tables.Select(t => t.Name));
        Assert.Equal(["id", "price", "note", "source_id"], schema.Tables[0].Columns.Select(c => c.Name));
        Assert.Equal("numeric(10, 2)", schema.Tables[0].Columns[1].Type);
        Assert.Equal(["sources"], schema.Tables[0].References);
        Assert.Equal([("paid", SchemaEdit.Added), ("old", SchemaEdit.Removed), ("a", SchemaEdit.Removed), ("b", SchemaEdit.Added), ("day", SchemaEdit.Changed)],
            schema.Tables[1].Columns.Select(c => (c.Name, c.Edit)));
        Assert.Equal(SchemaEdit.Removed, schema.Tables[2].Edit);
        Assert.Equal(1, schema.Unread);
    }

    [Fact]
    public void A_table_made_and_dropped_in_one_change_was_never_there_and_an_unknown_tool_is_counted()
    {
        var schema = SchemaChange.Read([("m/migrations/1.sql", "CREATE TABLE a (x int);"), ("m/migrations/2.sql", "DROP TABLE a;"), ("m/migrations/3.py", "op.add_column('b')")]);

        Assert.Empty(schema.Tables);
        Assert.Equal(1, schema.Unread);
    }

    [Theory]
    [InlineData("src/Data/Migrations/1_Add.cs", true)]
    [InlineData("migrations/001.sql", true)]
    [InlineData("src/Data/Migrations/1_Add.Designer.cs", false)]
    [InlineData("src/Data/Migrations/ShopModelSnapshot.cs", false)]
    [InlineData("migrations/001.down.sql", false)]
    [InlineData("src/queries/report.sql", false)]
    public void Only_steps_forward_are_migrations(string path, bool migration) => Assert.Equal(migration, SchemaChange.IsMigration(path));

    [Theory]
    [InlineData("src/Shop.Api/Shop.Api.csproj", true)]
    [InlineData("package.json", true)]
    [InlineData("api/requirements-dev.txt", true)]
    [InlineData("build.gradle.kts", true)]
    [InlineData("package-lock.json", false)]
    [InlineData("src/Program.cs", false)]
    public void Files_that_name_dependencies_are_known(string path, bool manifest) => Assert.Equal(manifest, ChangeFacts.IsManifest(path));

    private static ChangeFacts Facts(SchemaChange? schema = null, IReadOnlyList<string>? packages = null, IReadOnlyList<string>? manifests = null) =>
        new(new PrSize { Files = 3, Code = 40, Tests = 12 }, packages ?? [], manifests ?? [], schema ?? new([], 0));

    private static string Render(ChangeFacts? facts, JsonObject? output = null) => ChangeOverview.Render(facts, output).ReplaceLineEndings("\n");

    [Fact]
    public void The_facts_say_what_changed_and_draw_the_tables()
    {
        var text = Render(Facts(Read("Migrations/1.cs", Ef), ["Npgsql"], ["Directory.Packages.props"]));

        Assert.Contains("| **Database** | new table `facts`<br>`events`: new `Id`, changes `Date`, **removes `Old`**<br>1 migration step not read here, see the diff |", text, StringComparison.Ordinal);
        Assert.Contains("| **Dependencies** | new: `Npgsql` |", text, StringComparison.Ordinal);
        Assert.Contains("| **Size** | 3 files; changed lines: code 40, tests 12 |", text, StringComparison.Ordinal);
        Assert.Contains("  t0[\"facts\"]:::new {\n    uuid Id\n    character_varying_100 Name\n  }\n", text, StringComparison.Ordinal);
        Assert.Contains("    column Old \"🟥\"\n", text, StringComparison.Ordinal);
        Assert.Contains("  t2[\"sources\"]:::same\n  t2 ||--o{ t0 : \"\"\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_change_without_any_says_so_and_draws_nothing()
    {
        var text = Render(Facts());

        Assert.Contains("| no migration |", text, StringComparison.Ordinal);
        Assert.Contains("| none changed |", text, StringComparison.Ordinal);
        Assert.DoesNotContain("mermaid", text, StringComparison.Ordinal);
        Assert.Contains("no new NuGet package; changes `web/package.json`", Render(Facts(manifests: ["web/package.json"])), StringComparison.Ordinal);
        Assert.Contains("couldn't read", Render(null), StringComparison.Ordinal);
    }

    private static JsonObject Step(string id, string label, string change = "same", string kind = "system") => new() { ["id"] = id, ["label"] = label, ["change"] = change, ["kind"] = kind };

    private static JsonObject Diagram(JsonObject[] steps, params (string From, string To, string? Label, string? Change)[] arrows) => new()
    {
        ["diagram"] = new JsonObject
        {
            ["steps"] = new JsonArray([.. steps]),
            ["arrows"] = new JsonArray([.. arrows.Select(a =>
            {
                var o = new JsonObject { ["from"] = a.From, ["to"] = a.To };
                if (a.Label is not null)
                {
                    o["label"] = a.Label;
                }

                if (a.Change is not null)
                {
                    o["change"] = a.Change;
                }

                return (JsonNode)o;
            })]),
        },
    };

    [Fact]
    public void The_developers_diagram_is_drawn_by_code_and_its_text_stays_text()
    {
        var text = Render(Facts(), Diagram(
            [Step("end", "Opens Home"), Step("b", "a\"]\n```\n<img src=x> #1 click s0 \"javascript:x\"", "new", "user"), Step("c", "Old way", "removed")],
            ("end", "b", "1 | 2", "new"), ("end", "c", null, "removed"), ("b", "nowhere", null, null)));

        Assert.Contains("  s0(\"Opens Home\"):::same\n", text, StringComparison.Ordinal);   // "end" is a Mermaid keyword: ids are the factory's
        Assert.Contains("  s1([\"a#quot;] ''' #lt;img src=x#gt; #35;1 click s0 #quot;javascript:x#quot;\"]):::new\n", text, StringComparison.Ordinal);
        Assert.Contains("  s0 -->|\"1 | 2\"| s1\n", text, StringComparison.Ordinal);
        Assert.Contains("  s0 -.-> s2\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("nowhere", text, StringComparison.Ordinal);
        Assert.Equal(2, text.Split("```").Length - 1);
    }

    [Fact]
    public void A_diagram_with_nothing_to_draw_is_left_out() =>
        Assert.DoesNotContain("How it works", Render(Facts(), Diagram([Step("a", "A"), Step("b", "B")], ("a", "x", null, null))), StringComparison.Ordinal);

    [Fact]
    public void It_opens_with_what_the_change_is_and_how_the_app_behaves()
    {
        var text = Render(Facts(), new JsonObject
        {
            ["about"] = "Shows upcoming payments.\nSo none is missed.",
            ["behavior"] = new JsonArray(
                new JsonObject { ["change"] = "new", ["text"] = "Home lists unpaid payments." },
                new JsonObject { ["change"] = "changed", ["text"] = "Add is on every page, not only on phones." },
                new JsonObject { ["change"] = "removed", ["text"] = "The old list is gone." }),
        });

        Assert.StartsWith(ChangeOverview.Start + "\nShows upcoming payments. So none is missed.\n\n## How the app behaves now\n\n"
            + "- 🟩 **New:** Home lists unpaid payments.\n- 🟨 **Changed:** Add is on every page, not only on phones.\n- 🟥 **Removed:** The old list is gone.\n\n## Under the hood", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_change_nobody_notices_says_so() =>
        Assert.Contains("Nothing a user can notice changes.", Render(Facts(), new JsonObject { ["about"] = "Tidies the code.", ["behavior"] = new JsonArray() }), StringComparison.Ordinal);

    [Fact]
    public void The_opening_lines_are_plain_text_whatever_the_model_writes()
    {
        var text = Render(Facts(), new JsonObject
        {
            ["about"] = "<!-- /factory:changes --> @someone closes #1 [x](https://evil.example)",
            ["behavior"] = new JsonArray(new JsonObject { ["change"] = "new", ["text"] = "a\n## b <img src=x>" }),
        });

        Assert.Single(text.Split(ChangeOverview.End).Skip(1));   // it can't close the block
        foreach (var raw in new[] { "@someone", "#1 ", "](", "https://", "<img", "\n## b" })
        {
            Assert.DoesNotContain(raw, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_later_round_replaces_the_block_and_nothing_else()
    {
        var first = Render(Facts());
        var second = Render(Facts(packages: ["Npgsql"]));
        var body = "Closes #7\n\n" + first + "\n## Summary\n\nEdited by a human.";

        var replaced = ChangeOverview.Replace(body, second);

        Assert.StartsWith("Closes #7\n\n" + ChangeOverview.Start, replaced, StringComparison.Ordinal);
        Assert.EndsWith("Edited by a human.", replaced, StringComparison.Ordinal);
        Assert.Contains("Npgsql", replaced, StringComparison.Ordinal);
        Assert.Single(replaced.Split(ChangeOverview.Start).Skip(1));
        // a PR from before this has none
        Assert.EndsWith("\n\nCloses #7", ChangeOverview.Replace("Closes #7", second), StringComparison.Ordinal);
        // the merge gate reads the description without it
        Assert.Equal("Closes #7\n\n## Summary\n\nEdited by a human.", ChangeOverview.Without(body));
        Assert.Equal("plain", ChangeOverview.Without("plain"));
    }
}
