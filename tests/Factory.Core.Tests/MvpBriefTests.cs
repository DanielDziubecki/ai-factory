using Factory.Core.Stages;
using Xunit;

namespace Factory.Core.Tests;

// ADR-106: in an MVP every role stops for Daniel only on what is critical.
public sealed class MvpBriefTests
{
    [Fact]
    public void An_mvp_tells_every_role_to_escalate_only_what_is_critical()
    {
        var brief = new ProductRegistration("shop", ["o/shop"]) { Stage = ProductStage.Mvp }.StageRules();
        Assert.NotNull(brief);
        Assert.Contains("`escalate` (stop for Daniel) only for a security hole", brief!, StringComparison.Ordinal);
        Assert.Contains("take the option you would recommend", brief, StringComparison.Ordinal);
        Assert.Contains("Reviewer: checks that only staging can show", brief, StringComparison.Ordinal);
        Assert.Contains("Plan critic:", brief, StringComparison.Ordinal);
        Assert.Contains("never copy them into a spec, plan or PR", brief, StringComparison.Ordinal);
        Assert.Null(new ProductRegistration("shop", ["o/shop"]).StageRules());   // production judges as before
    }

    [Fact]
    public void An_mvp_blocks_only_security_or_data_findings_its_real_use_reaches_and_still_blocks_a_secret_a_normal_run_leaks()
    {
        // ADR-124: hard links outside Linux or a wrong manual rollback step cost rounds on a one-user MVP on Linux
        var brief = new ProductRegistration("shop", ["o/shop"]) { Stage = ProductStage.Mvp }.StageRules()!;

        Assert.Contains("only when it happens on the main path, on the product's real platform", brief, StringComparison.Ordinal);
        Assert.Contains("unusual precondition (another OS, a crafted or aliased path or link", brief, StringComparison.Ordinal);
        Assert.Contains("is `minor`, with the precondition named, for the beta", brief, StringComparison.Ordinal);
        Assert.Contains("A secret that a normal run prints, logs or sends stays a `blocker`", brief, StringComparison.Ordinal);
    }

    [Fact]
    public void An_mvp_keeps_two_parallel_tickets_on_the_same_schema_a_major_for_the_critics()
    {
        // ADR-157: job-radar #300 and #301 both added application_helper_submits.kind in parallel after a `minor` note
        var brief = new ProductRegistration("shop", ["o/shop"]) { Stage = ProductStage.Mvp }.StageRules()!;

        Assert.Contains("Plan critic and spec critic: two tickets that can be built in parallel and touch the same database table, column, constraint or migration are `major`", brief, StringComparison.Ordinal);
        Assert.Contains("Only a plan that misses the milestone, breaks security or data, or plans two parallel tickets on the same schema (next line) is `changes`.", brief, StringComparison.Ordinal);
        Assert.Null(new ProductRegistration("shop", ["o/shop"]).StageRules());   // production judges as before
    }
}
