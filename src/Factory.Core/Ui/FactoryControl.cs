using System.Globalization;
using System.Text.Json;

namespace Factory.Core.Ui;

/// <summary>A stage the running tick has under way: its issue, role, when it started, and its product ("" when unnamed).</summary>
public sealed record RunningStage(int Issue, string Role, DateTimeOffset Since, string Product = "");

/// <summary>A stop asked from `factory ui`: the product ("" when the request named none) and the issue.</summary>
public sealed record StopRequest(string Product, int Issue);

/// <summary>
/// How `factory ui` and the tick talk (ADR-043): files in one directory of the factory's state, so
/// the page never runs a stage itself and the tick keeps its lock, limits and order.
/// <list type="bullet">
/// <item><c>paused</c>: while it exists the tick starts nothing new on any product; the stages that run finish.</item>
/// <item><c>paused-P</c>: the same for product P only (ADR-060).</item>
/// <item><c>stop-P-N</c>: the tick stops the stage it runs on product P's issue N, and records that it did
/// (<c>stop-N</c>, from before products had names here, names no product).</item>
/// <item><c>running.json</c>: the stages the tick runs now, written by the tick each round.</item>
/// </list>
/// </summary>
public sealed class FactoryControl(string directory)
{
    private const string PausedFile = "paused";
    private const string ProductPausedPrefix = "paused-";
    private const string StopPrefix = "stop-";
    private const string RunningFile = "running.json";

    public string Directory { get; } = directory;

    /// <summary>The whole factory is paused.</summary>
    public bool Paused => File.Exists(Path.Combine(Directory, PausedFile));

    /// <summary>The product itself is paused, whatever the whole factory is.</summary>
    public bool ProductPaused(string product) => File.Exists(Path.Combine(Directory, ProductPausedPrefix + Checked(product)));

    /// <summary>Nothing new starts on the product: the factory or the product is paused.</summary>
    public bool PausedFor(string product) => Paused || ProductPaused(product);

    public void Pause() => Touch(PausedFile);

    public void Resume() => Remove(PausedFile);

    public void Pause(string product) => Touch(ProductPausedPrefix + Checked(product));

    public void Resume(string product) => Remove(ProductPausedPrefix + Checked(product));

    public void RequestStop(int issue) => RequestStop("", issue);

    public void RequestStop(string product, int issue)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(issue);
        var n = issue.ToString(CultureInfo.InvariantCulture);
        Touch(StopPrefix + (product.Length == 0 ? n : Checked(product) + "-" + n));
    }

    /// <summary>The stops asked for; each request is gone once read.</summary>
    public IReadOnlyList<StopRequest> TakeStops()
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            return [];
        }

        var stops = new List<StopRequest>();
        foreach (var path in System.IO.Directory.GetFiles(Directory, StopPrefix + "*"))
        {
            var name = Path.GetFileName(path)[StopPrefix.Length..];
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                continue;
            }

            // product names hold '-', issue numbers don't: the issue is after the last one
            var dash = name.LastIndexOf('-');
            var product = dash < 0 ? "" : name[..dash];
            if (int.TryParse(name[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var issue) && issue > 0
                && (dash < 0 || Stages.ProductRegistration.IsValidName(product)))
            {
                stops.Add(new StopRequest(product, issue));
            }
        }

        return [.. stops.Distinct().OrderBy(s => s.Product, StringComparer.Ordinal).ThenBy(s => s.Issue)];
    }

    /// <summary>Written by the tick each round; an empty list once nothing runs.</summary>
    public void WriteRunning(IEnumerable<RunningStage> running)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var path = Path.Combine(Directory, RunningFile);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(running.Select(r => new Dictionary<string, object>
        {
            ["issue"] = r.Issue,
            ["role"] = r.Role,
            ["since"] = r.Since.ToString("O", CultureInfo.InvariantCulture),
            ["product"] = r.Product,
        })));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>What the tick last wrote; nothing when the file is missing or broken. A stage written without a product has "".</summary>
    public IReadOnlyList<RunningStage> ReadRunning()
    {
        var path = Path.Combine(Directory, RunningFile);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return [.. doc.RootElement.EnumerateArray().Select(e => new RunningStage(
                e.GetProperty("issue").GetInt32(),
                e.GetProperty("role").GetString() ?? "",
                DateTimeOffset.Parse(e.GetProperty("since").GetString() ?? "", CultureInfo.InvariantCulture),
                e.TryGetProperty("product", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : ""))];
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return [];
        }
    }

    private static string Checked(string product) =>
        Stages.ProductRegistration.IsValidName(product) ? product : throw new ArgumentException($"not a product name: {product}", nameof(product));

    private void Touch(string name)
    {
        System.IO.Directory.CreateDirectory(Directory);
        File.WriteAllText(Path.Combine(Directory, name), "");
    }

    private void Remove(string name)
    {
        var path = Path.Combine(Directory, name);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
