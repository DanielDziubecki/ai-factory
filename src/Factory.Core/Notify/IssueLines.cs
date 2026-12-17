using System.Globalization;
using System.Text;

namespace Factory.Core.Notify;

/// <summary>
/// Marks each line a stage writes with its issue (<c>#N </c>), so stages that one tick runs at
/// once (ADR-034) share one log and it still reads. A tick over several products (ADR-060) also
/// names the product: <c>P#N </c> for a stage's lines, <c>P: </c> for the tick's own lines about P.
/// The mark flows with the async calls; lines written outside a stage or product stay as they are.
/// </summary>
public sealed class IssueLines
{
    private readonly AsyncLocal<(string? Product, int? Issue)> _mark = new();

    /// <summary>Console's out and error marked from now on.</summary>
    public static IssueLines Install()
    {
        var lines = new IssueLines();
        Console.SetOut(lines.Wrap(Console.Out));
        Console.SetError(lines.Wrap(Console.Error));
        return lines;
    }

    /// <summary>Lines written in this async flow carry the issue (and the product, when given) until disposed.</summary>
    public IDisposable For(int issue, string? product = null) => Set((product, issue));

    /// <summary>Lines written in this async flow carry the product until disposed.</summary>
    public IDisposable ForProduct(string product) => Set((product, null));

    /// <summary>The text with every line marked, when the current flow belongs to an issue or a product.</summary>
    public string? Mark(string? text)
    {
        var (product, issue) = _mark.Value;
        if (text is null || (product is null && issue is null))
        {
            return text;
        }

        var mark = issue is { } n
            ? (product ?? "") + "#" + n.ToString(CultureInfo.InvariantCulture) + " "
            : product + ": ";
        return mark + text.Replace("\n", "\n" + mark, StringComparison.Ordinal);
    }

    public TextWriter Wrap(TextWriter inner) => new Writer(inner, this);

    private Restore Set((string? Product, int? Issue) mark)
    {
        var before = _mark.Value;
        _mark.Value = mark;
        return new Restore(this, before);
    }

    private sealed class Restore(IssueLines lines, (string? Product, int? Issue) before) : IDisposable
    {
        public void Dispose() => lines._mark.Value = before;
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
