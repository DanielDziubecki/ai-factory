using System.Text.RegularExpressions;
using Factory.Core.Stages;
using Factory.Core.Ui;

namespace Factory.Core.Notify;

/// <summary>
/// A push opens the panel's chat for its issue (ADR-067): a link to a registered product's issue on
/// GitHub becomes https://&lt;panel&gt;/#chat-&lt;product&gt;-&lt;issue&gt;, which the page opens. The panel's
/// address is the tailnet name `factory ui --tailnet-host` was started with, kept in the state dir;
/// without it, or for any other link (a PR, another repo), the push keeps its GitHub link.
/// </summary>
public static partial class PanelLinks
{
    /// <summary>The file in the factory's state dir that holds the panel's tailnet name.</summary>
    public const string FileName = "panel-host";

    /// <summary>The panel's chat for a registered product's GitHub issue link, or null.</summary>
    public static Uri? ChatFor(Uri? link, string? panelHost, IReadOnlyList<ProductRegistration> products)
    {
        ArgumentNullException.ThrowIfNull(products);
        if (link is null || panelHost is null)
        {
            return null;
        }

        var m = IssueUrl().Match(link.AbsoluteUri);
        if (!m.Success)
        {
            return null;
        }

        var repo = m.Groups["repo"].Value;
        var product = products.FirstOrDefault(p => p.Repos.Count > 0 && p.IsMainRepo(repo));
        return product is null ? null : new Uri($"https://{panelHost}/#chat-{product.Name}-{m.Groups["n"].Value}");
    }

    /// <summary>The panel's tailnet name from the state dir, or null when there is none or it isn't one.</summary>
    public static string? ReadHost(string path)
    {
        try
        {
            return File.Exists(path) ? UiGuard.TailnetHost(File.ReadAllText(path)) : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>Records the panel's tailnet name, or forgets it when the panel runs without one.</summary>
    public static void WriteHost(string path, string? host)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (host is null)
        {
            File.Delete(path);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, UiGuard.TailnetHost(host) + "\n");
    }

    // an issue (not a PR: the chat is per issue), with or without a comment's anchor
    [GeneratedRegex(@"^https://github\.com/(?<repo>[A-Za-z0-9-]{1,39}/[A-Za-z0-9._-]{1,100})/issues/(?<n>[1-9][0-9]{0,8})/?(#[A-Za-z0-9_-]*)?$")]
    private static partial Regex IssueUrl();
}
