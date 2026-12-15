using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Factory.Core.Ui;

/// <summary>
/// The checks `factory ui` makes on every request (ADR-043). It listens on 127.0.0.1 only and is
/// opened through an SSH tunnel, so these stop the browser itself being used against it:
/// a <c>Host</c> other than localhost on its port is a page on another name resolving to 127.0.0.1
/// (DNS rebinding) and gets nothing; an action needs the token the page got when the server started,
/// sent in a header a page on another origin can't set without the browser asking the server first.
/// </summary>
public static class UiGuard
{
    public const string TokenHeader = "X-Factory-Token";

    public static bool HostAllowed(string? host, int port)
    {
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        var p = port.ToString(CultureInfo.InvariantCulture);
        return string.Equals(host, $"localhost:{p}", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, $"127.0.0.1:{p}", StringComparison.Ordinal);
    }

    /// <summary>An <c>Origin</c> a POST may carry: none (same-origin fetches may omit it), or this server's own.</summary>
    public static bool OriginAllowed(string? origin, int port)
    {
        if (string.IsNullOrEmpty(origin))
        {
            return true;
        }

        var p = port.ToString(CultureInfo.InvariantCulture);
        return string.Equals(origin, $"http://localhost:{p}", StringComparison.OrdinalIgnoreCase)
            || string.Equals(origin, $"http://127.0.0.1:{p}", StringComparison.Ordinal);
    }

    /// <summary>A fresh token for one start of the server: 32 random bytes, hex.</summary>
    public static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>The token sent matches the server's, compared in constant time.</summary>
    public static bool TokenMatches(string expected, string? sent)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return sent is not null && expected.Length > 0
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(sent));
    }
}
