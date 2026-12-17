namespace Factory.Core.Ui;

/// <summary>
/// Whether the panel's stream sends the view again: only when it changed since the last one sent
/// (the clock left out), or when <c>anyway</c> passed, so the page's "ago" times still move on.
/// A full view is over 100 KB, and the page rebuilds itself on each one.
/// </summary>
public sealed class StreamPush(TimeSpan anyway)
{
    private string? _last;
    private DateTimeOffset _sent = DateTimeOffset.MinValue;

    /// <summary>True when this view goes out; it then counts as the last one sent.</summary>
    public bool Due(string viewWithoutClock, DateTimeOffset now)
    {
        if (viewWithoutClock == _last && now - _sent < anyway)
        {
            return false;
        }

        _last = viewWithoutClock;
        _sent = now;
        return true;
    }
}
