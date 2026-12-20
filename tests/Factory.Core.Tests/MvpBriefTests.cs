using Factory.Core.Stages;
using Xunit;

namespace Factory.Core.Tests;

// ADR-106: in an MVP every role stops for Daniel only on what is critical.
public sealed class MvpBriefTests
{
    [Fact]
    public void An_mvp_tells_every_role_to_escalate_only_what_is_critical()
    {
        var brief = new ProductRegistration("shop", ["o/shop"]) { Stage = ProductStage.Mvp }.StageBrief();
        Assert.NotNull(brief);
        Assert.Contains("`escalate` (stop for Daniel) only for a security hole", brief!.Text, StringComparison.Ordinal);
        Assert.Contains("take the option you would recommend", brief.Text, StringComparison.Ordinal);
        Assert.Contains("Reviewer: checks that only staging can show", brief.Text, StringComparison.Ordinal);
        Assert.Contains("Plan critic:", brief.Text, StringComparison.Ordinal);
        Assert.Contains("never copy them into a spec, plan or PR", brief.Text, StringComparison.Ordinal);
        Assert.Null(new ProductRegistration("shop", ["o/shop"]).StageBrief());   // production judges as before
    }
}
