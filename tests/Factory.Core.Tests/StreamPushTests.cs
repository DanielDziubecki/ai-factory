using Factory.Core.Ui;
using Xunit;

namespace Factory.Core.Tests;

public sealed class StreamPushTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_first_view_goes_out()
    {
        Assert.True(new StreamPush(TimeSpan.FromSeconds(30)).Due("a", T0));
    }

    [Fact]
    public void An_unchanged_view_waits_until_the_interval_passed()
    {
        var push = new StreamPush(TimeSpan.FromSeconds(30));
        push.Due("a", T0);

        Assert.False(push.Due("a", T0.AddSeconds(2)));
        Assert.False(push.Due("a", T0.AddSeconds(29)));
        Assert.True(push.Due("a", T0.AddSeconds(30)));
        Assert.False(push.Due("a", T0.AddSeconds(32)));   // counted from the last one sent
    }

    [Fact]
    public void A_changed_view_goes_out_at_once_and_becomes_the_last()
    {
        var push = new StreamPush(TimeSpan.FromSeconds(30));
        push.Due("a", T0);

        Assert.True(push.Due("b", T0.AddSeconds(2)));
        Assert.False(push.Due("b", T0.AddSeconds(4)));
        Assert.True(push.Due("a", T0.AddSeconds(6)));
    }
}
