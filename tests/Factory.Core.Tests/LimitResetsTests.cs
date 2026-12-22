using System.Text.Json.Nodes;
using Factory.Core.Stages;

namespace Factory.Core.Tests;

// ADR-152: a provider that says when its limit resets comes last until then.

public sealed class LimitResetsTests
{
    private const string Qwen = "qwen-token-plan-individual";

    /// <summary>What Qwen answered on 2026-12-22.</summary>
    private const string Refusal = """429: {"message":"Your token-plan 1-month quota has been exhausted. The quota will reset at 01-20 16:00:00 UTC.","type":"insufficient_quota","code":"insufficient_quota"}""";

    private static readonly DateTimeOffset Now = new(2026, 12, 22, 15, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Reset = new(2027, 1, 20, 16, 0, 0, TimeSpan.Zero);

    private static readonly ModelsConfig Models = ModelsConfig.Load(Path.Combine(FactoryPaths.Discover(AppContext.BaseDirectory).Config, "models.yml"));

    private static JsonObject Run(double hoursAgo, string family, bool refused = false, string? error = null)
    {
        var e = new JsonObject { ["ts"] = Now.AddHours(-hoursAgo).ToString("o"), ["model"] = family + "/m", ["family"] = family, ["outcome"] = "done" };
        if (refused)
        {
            e["limit_resets"] = new JsonObject { [Qwen] = Reset.ToString("o") };
        }

        if (error is not null)
        {
            e["error"] = error;
        }

        return e;
    }

    [Fact]
    public void A_date_without_a_year_is_the_next_one() => Assert.Equal(Reset, LimitResets.Read(Refusal, Now));

    [Theory]
    [InlineData("reset at 12-22 18:30:00 UTC", "2026-12-22T18:30:00Z")]
    [InlineData("reset at 2027-01-05 00:00:00 UTC", "2027-01-05T00:00:00Z")]
    public void The_same_year_and_a_written_year_are_read(string text, string expected) =>
        Assert.Equal(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), LimitResets.Read(text, Now));

    [Theory]
    [InlineData(null)]
    [InlineData("Codex error: The usage limit has been reached")]
    [InlineData("reset at 12-22 14:00:00 UTC")]   // passed an hour ago
    [InlineData("reset at 06-01 00:00:00 UTC")]   // no plan window is that long
    [InlineData("reset at 2099-01-01 00:00:00 UTC")]
    [InlineData("reset at 13-45 99:00:00 UTC")]
    public void Anything_else_is_no_date(string? text) => Assert.Null(LimitResets.Read(text, Now));

    [Fact]
    public void A_known_reset_puts_the_provider_last_and_leaves_none_out()
    {
        var known = LimitResets.Known([Run(1, "claude-code", refused: true)], Now);

        Assert.Equal(Reset, known[Qwen].Until);
        Assert.Equal(["codex", "claude", "qwen"], LimitResets.Last(Models, ["qwen", "codex", "claude"], known, Now));
        Assert.Equal(["qwen"], LimitResets.Last(Models, ["qwen"], known, Now));
    }

    [Fact]
    public void A_day_after_the_refusal_one_run_asks_again()
    {
        var known = LimitResets.Known([Run(25, "claude-code", refused: true)], Now);

        Assert.Equal(Reset, known[Qwen].Until);   // the panel still shows it
        Assert.Equal(["qwen", "claude"], LimitResets.Last(Models, ["qwen", "claude"], known, Now));
    }

    [Fact]
    public void The_reset_or_an_answer_ends_it()
    {
        Assert.Empty(LimitResets.Known([Run(1, "claude-code", refused: true)], Reset));
        Assert.Empty(LimitResets.Known([Run(2, "claude-code", refused: true), Run(1, Qwen)], Now));
        // a run that ended on the limit again is no answer
        Assert.NotEmpty(LimitResets.Known([Run(2, "claude-code", refused: true), Run(1, Qwen, error: "error: 429: quota exceeded")], Now));
    }
}
