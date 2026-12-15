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

    public static bool HostAllowed(string? host, int port, string? tailnetHost = null)
    {
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        var p = port.ToString(CultureInfo.InvariantCulture);
        return string.Equals(host, $"localhost:{p}", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, $"127.0.0.1:{p}", StringComparison.Ordinal)
            || (tailnetHost is not null && string.Equals(host, tailnetHost, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>An <c>Origin</c> a POST may carry: none (same-origin fetches may omit it), or this server's own.</summary>
    public static bool OriginAllowed(string? origin, int port, string? tailnetHost = null)
    {
        if (string.IsNullOrEmpty(origin))
        {
            return true;
        }

        var p = port.ToString(CultureInfo.InvariantCulture);
        return string.Equals(origin, $"http://localhost:{p}", StringComparison.OrdinalIgnoreCase)
            || string.Equals(origin, $"http://127.0.0.1:{p}", StringComparison.Ordinal)
            || (tailnetHost is not null && string.Equals(origin, $"https://{tailnetHost}", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The machine's own name on Daniel's tailnet (ADR-049), for `tailscale serve` to proxy HTTPS to the
    /// page: lowercase labels of letters, digits and hyphens under `.ts.net`, nothing else, so the
    /// option can't open the page to a public name.
    /// </summary>
    public static string TailnetHost(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var host = name.Trim().TrimEnd('.').ToLowerInvariant();
        var labels = host.Split('.');
        if (!host.EndsWith(".ts.net", StringComparison.Ordinal) || labels.Length < 4
            || labels.Any(l => l.Length is 0 or > 63 || l[0] == '-' || l[^1] == '-' || !l.All(ch => ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-')))
        {
            throw new ArgumentException($"--tailnet-host must be this machine's MagicDNS name, like ai-factory.tail1234.ts.net; got '{name}'");
        }

        return host;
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
