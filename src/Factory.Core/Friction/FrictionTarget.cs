using System.Text.Json.Nodes;

namespace Factory.Core.Friction;

/// <summary>A comment on a friction issue: who wrote it and what.</summary>
public sealed record FrictionComment(string Author, string Body);

/// <summary>
/// The friction issue factory-ops works on (ADR-057), read from `gh issue view --json
/// number,title,state,author,body,comments`: only an open issue the factory's own account opened,
/// with a judge's marker, is one. Its fingerprint comes from that marker; the finding's evidence is
/// rebuilt from the event log, never read from the issue's text.
/// </summary>
public sealed record FrictionTarget(int Number, string Title, string Fingerprint, IReadOnlyList<FrictionComment> Comments)
{
    public static FrictionTarget Parse(string json, string factoryLogin)
    {
        var o = JsonNode.Parse(json) as JsonObject ?? throw new FormatException("gh gave no issue");
        var number = o["number"]?.GetValue<int>() ?? throw new FormatException("gh gave no issue number");
        if (!string.Equals(o["author"]?["login"]?.ToString(), factoryLogin, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"#{number} wasn't opened by the factory's account ({factoryLogin}): factory-ops works only on the judge's friction issues");
        }

        if (!string.Equals(o["state"]?.ToString(), "OPEN", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"#{number} is closed");
        }

        var marker = FrictionIssues.Marker(o["body"]?.ToString() ?? "")
            ?? throw new ArgumentException($"#{number} has no friction marker: it isn't one of the judge's issues");
        var comments = (o["comments"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(c => new FrictionComment(c["author"]?["login"]?.ToString() ?? "", c["body"]?.ToString() ?? ""))
            .ToList();
        return new FrictionTarget(number, o["title"]?.ToString() ?? "", marker.Fingerprint, comments);
    }
}
