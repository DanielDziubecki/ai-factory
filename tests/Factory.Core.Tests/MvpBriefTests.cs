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
}
