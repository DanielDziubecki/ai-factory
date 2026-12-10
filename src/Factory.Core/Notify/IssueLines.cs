using System.Globalization;
using System.Text;

namespace Factory.Core.Notify;

/// <summary>
/// Marks each line a stage writes with its issue (<c>#N </c>), so stages that one tick runs at
/// once (ADR-034) share one log and it still reads. The issue flows with the stage's async calls;
/// lines written outside a stage stay as they are.
/// </summary>
public sealed class IssueLines
{
    private readonly AsyncLocal<int?> _issue = new();

    /// <summary>Console's out and error marked from now on.</summary>
    public static IssueLines Install()
    {
        var lines = new IssueLines();
        Console.SetOut(lines.Wrap(Console.Out));
        Console.SetError(lines.Wrap(Console.Error));
        return lines;
    }

    /// <summary>Lines written in this async flow carry the issue until disposed.</summary>
    public IDisposable For(int issue)
    {
        var before = _issue.Value;
        _issue.Value = issue;
        return new Restore(this, before);
    }

    /// <summary>The text with every line marked, when the current flow belongs to an issue.</summary>
    public string? Mark(string? text)
    {
        if (_issue.Value is not { } issue || text is null)
        {
            return text;
        }

        var mark = "#" + issue.ToString(CultureInfo.InvariantCulture) + " ";
        return mark + text.Replace("\n", "\n" + mark, StringComparison.Ordinal);
    }

    public TextWriter Wrap(TextWriter inner) => new Writer(inner, this);

    private sealed class Restore(IssueLines lines, int? before) : IDisposable
    {
        public void Dispose() => lines._issue.Value = before;
    }

    /// <summary>Whole lines, one at a time; a line's mark and text never interleave with another stage's.</summary>
    private sealed class Writer(TextWriter inner, IssueLines lines) : TextWriter(CultureInfo.InvariantCulture)
    {
        private readonly Lock _gate = new();

        public override Encoding Encoding => inner.Encoding;

        public override void Write(char value)
        {
            lock (_gate)
            {
                inner.Write(value);
            }
        }

        public override void Write(string? value)
        {
            lock (_gate)
            {
                inner.Write(value);
            }
        }

        public override void WriteLine(string? value)
        {
            lock (_gate)
            {
                inner.WriteLine(lines.Mark(value));
                inner.Flush();
            }
        }

        public override void WriteLine()
        {
            lock (_gate)
            {
                inner.WriteLine();
            }
        }

        public override void Flush()
        {
            lock (_gate)
            {
                inner.Flush();
            }
        }
    }
}
