using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Factory.Core.Notify;
using Factory.Core.Stages;

namespace Factory.Core.Deploy;

/// <summary>What a Railway deployment's status means to the deploy step.</summary>
public enum DeploymentState
{
    /// <summary>Queued, waiting, building or deploying: look again later.</summary>
    Pending,

    /// <summary>Live: SUCCESS (or SLEEPING, a live service that idles).</summary>
    Succeeded,

    /// <summary>FAILED, CRASHED, REMOVED or SKIPPED: it won't go live.</summary>
    Failed,
}

/// <summary>One Railway deployment, as its status says.</summary>
public sealed record RailwayDeployment(string Id, string Status)
{
    public DeploymentState State => Status switch
    {
        "SUCCESS" or "SLEEPING" => DeploymentState.Succeeded,
        "FAILED" or "CRASHED" or "REMOVED" or "SKIPPED" => DeploymentState.Failed,
        _ => DeploymentState.Pending,
    };
}

/// <summary>Railway answered with an error, or not at all: the platform's fault, not the product's.</summary>
public sealed class RailwayException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Railway for the deploy step (ADR-062); the seam the tests replace with a fake.</summary>
public interface IRailway
{
    /// <summary>
    /// The environment the target names, with the services it must have, checked against what its
    /// token may reach: a token for another environment or a missing service is a <see cref="RailwayException"/>.
    /// </summary>
    Task<IRailwayEnvironment> OpenAsync(DeployTarget target, IReadOnlyList<string> services, CancellationToken cancellationToken);
}

/// <summary>One Railway environment, reached with its own project token.</summary>
public interface IRailwayEnvironment
{
    /// <summary>The environment's name in Railway (staging, production).</summary>
    string Name { get; }

    /// <summary>The service's live deployment (its latest successful one), or null when it has none.</summary>
    Task<RailwayDeployment?> ActiveAsync(string service, CancellationToken cancellationToken);

    /// <summary>The service's latest deployment, whatever its status, or null.</summary>
    Task<RailwayDeployment?> LatestAsync(string service, CancellationToken cancellationToken);

    /// <summary>Deploys the commit of the service's connected GitHub repo; the new deployment's id.</summary>
    Task<string> DeployAsync(string service, string commitSha, CancellationToken cancellationToken);

    Task<RailwayDeployment> DeploymentAsync(string deploymentId, CancellationToken cancellationToken);

    /// <summary>Makes an earlier deployment live again (Railway keeps its image for 72 h on Hobby).</summary>
    Task RollbackAsync(string deploymentId, CancellationToken cancellationToken);

    /// <summary>The last lines of a deployment's build and run logs, for a bug issue's evidence. Untrusted.</summary>
    Task<string> LogsAsync(string deploymentId, CancellationToken cancellationToken);
}

/// <summary>
/// The Railway tokens in ~/.config/factory/railway.env (mode 600, ADR-062), one project token per
/// product and environment: <c>RAILWAY_TOKEN_&lt;PRODUCT&gt;_&lt;STAGING|PRODUCTION&gt;</c>, the product's
/// name in capitals with '-' as '_'. Only the executor reads it; each token is registered with
/// <see cref="SecretMasker.Known"/> as it is loaded, so no log, event or comment of this process can carry it.
/// </summary>
public sealed partial class RailwayTokens
{
    private readonly Dictionary<string, string> _tokens;

    private RailwayTokens(Dictionary<string, string> tokens) => _tokens = tokens;

    public static string Key(string product, string environmentKey) =>
        $"RAILWAY_TOKEN_{product.ToUpperInvariant().Replace('-', '_')}_{environmentKey.ToUpperInvariant()}";

    /// <summary>
    /// A token for each environment deploy.yml has (production is optional, ADR-092), or null when the
    /// file doesn't exist; a file without one of them throws.
    /// </summary>
    public static RailwayTokens? Load(string path, string product, bool hasProduction)
    {
        var values = SecretFile.Read(path);
        if (values is null)
        {
            return null;
        }

        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var env in hasProduction ? new[] { "staging", "production" } : ["staging"])
        {
            var key = Key(product, env);
            if (!values.TryGetValue(key, out var token) || !TokenShape().IsMatch(token))
            {
                throw new InvalidOperationException($"{path} has no {key} that looks like a Railway project token (bash scripts/setup-railway.sh {product})");
            }

            SecretMasker.Known(token);
            tokens[env] = token;
        }

        if (hasProduction && tokens["staging"] == tokens["production"])
        {
            throw new InvalidOperationException($"{path}: staging and production need their own project tokens");
        }

        return new RailwayTokens(tokens);
    }

    /// <summary>The project token for the environment key (staging, production).</summary>
    public string For(string environmentKey) =>
        _tokens.TryGetValue(environmentKey, out var token) ? token : throw new InvalidOperationException($"no Railway token for {environmentKey}");

    [GeneratedRegex("^[A-Za-z0-9_-]{20,100}$")]
    private static partial Regex TokenShape();
}

/// <summary>
/// Railway's public GraphQL API (https://backboard.railway.com/graphql/v2), one project token per
/// environment in the <c>Project-Access-Token</c> header. Plain HTTP from the executor: no CLI to
/// install, nothing runs in a shell, and every value travels as a GraphQL variable, never inside
/// the query. Errors come back masked; a 200 with an <c>errors</c> array is an error too.
/// </summary>
public sealed class RailwayClient(HttpClient http, RailwayTokens tokens) : IRailway
{
    public static readonly Uri Endpoint = new("https://backboard.railway.com/graphql/v2");

    public async Task<IRailwayEnvironment> OpenAsync(DeployTarget target, IReadOnlyList<string> services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(services);
        var api = new RailwayGraphQl(http, tokens.For(target.Key));
        var scope = await api.QueryAsync("query { projectToken { projectId environmentId } }", new JsonObject(), cancellationToken);
        var projectId = Text(scope, "projectToken", "projectId");
        var environmentId = Text(scope, "projectToken", "environmentId");
        var project = await api.QueryAsync(
            "query project($id: String!) { project(id: $id) { services { edges { node { id name } } } environments { edges { node { id name } } } } }",
            new JsonObject { ["id"] = projectId }, cancellationToken);
        var environments = Edges(project, "project", "environments");
        var name = environments.FirstOrDefault(e => e.Id == environmentId).Name
            ?? throw new RailwayException("the project token's environment isn't in its project");
        if (name != target.RailwayEnvironment)
        {
            throw new RailwayException($"the {target.Key} token is for Railway environment '{name}', not '{target.RailwayEnvironment}' (deploy.yml)");
        }

        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var known = Edges(project, "project", "services");
        foreach (var service in services)
        {
            ids[service] = known.FirstOrDefault(s => s.Name == service).Id
                ?? throw new RailwayException($"Railway project has no service '{service}' (deploy.yml railway.services)");
        }

        return new Environment(api, name, projectId, environmentId, ids);
    }

    /// <summary>The API operations the deploy step uses (ADR-062); `factory deploy --check` asks Railway's schema for each.</summary>
    public static readonly IReadOnlyList<string> Operations =
        ["serviceInstanceDeployV2", "deploymentRollback", "deployment", "deployments", "projectToken", "project", "buildLogs", "deploymentLogs"];

    private static readonly string[] TypeAliases = ["q", "m"];

    /// <summary>Which of <see cref="Operations"/> Railway's schema lacks, read with the environment's token.</summary>
    public async Task<IReadOnlyList<string>> MissingOperationsAsync(DeployTarget target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        var api = new RailwayGraphQl(http, tokens.For(target.Key));
        var data = await api.QueryAsync("query { q: __type(name: \"Query\") { fields { name } } m: __type(name: \"Mutation\") { fields { name } } }", new JsonObject(), cancellationToken);
        var names = TypeAliases
            .SelectMany(t => data[t]?["fields"] as JsonArray ?? [])
            .Select(f => f?["name"]?.ToString())
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        return [.. Operations.Where(o => !names.Contains(o))];
    }

    private static string Text(JsonNode data, params string[] path)
    {
        var node = path.Aggregate((JsonNode?)data, (n, p) => n?[p]);
        return node is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : throw new RailwayException($"Railway's answer has no {string.Join('.', path)}");
    }

    private static List<(string? Id, string? Name)> Edges(JsonNode data, params string[] path)
    {
        var node = path.Aggregate((JsonNode?)data, (n, p) => n?[p]);
        return node?["edges"] is JsonArray edges
            ? [.. edges.Select(e => (e?["node"]?["id"]?.GetValue<string>(), e?["node"]?["name"]?.GetValue<string>()))]
            : throw new RailwayException($"Railway's answer has no {string.Join('.', path)}");
    }

    private sealed class Environment(RailwayGraphQl api, string name, string projectId, string environmentId, Dictionary<string, string> services) : IRailwayEnvironment
    {
        private const int LogLines = 60;

        public string Name => name;

        public Task<RailwayDeployment?> ActiveAsync(string service, CancellationToken cancellationToken) => FirstAsync(service, successfulOnly: true, cancellationToken);

        public Task<RailwayDeployment?> LatestAsync(string service, CancellationToken cancellationToken) => FirstAsync(service, successfulOnly: false, cancellationToken);

        public async Task<string> DeployAsync(string service, string commitSha, CancellationToken cancellationToken)
        {
            if (!PullRequests.IsSha(commitSha))
            {
                throw new ArgumentException("a deploy names a full commit sha");
            }

            var data = await api.QueryAsync(
                "mutation deploy($serviceId: String!, $environmentId: String!, $commitSha: String!) { serviceInstanceDeployV2(serviceId: $serviceId, environmentId: $environmentId, commitSha: $commitSha) }",
                new JsonObject { ["serviceId"] = Id(service), ["environmentId"] = environmentId, ["commitSha"] = commitSha }, cancellationToken);
            return data["serviceInstanceDeployV2"] is JsonValue v && v.TryGetValue<string>(out var id) && id.Length > 0
                ? id
                : throw new RailwayException("Railway didn't return the new deployment's id");
        }

        public async Task<RailwayDeployment> DeploymentAsync(string deploymentId, CancellationToken cancellationToken)
        {
            var data = await api.QueryAsync("query deployment($id: String!) { deployment(id: $id) { id status } }",
                new JsonObject { ["id"] = deploymentId }, cancellationToken);
            return Parse(data["deployment"]) ?? throw new RailwayException("Railway has no such deployment");
        }

        public async Task RollbackAsync(string deploymentId, CancellationToken cancellationToken)
        {
            // the guide shows the mutation with a selection, the schema has had it as a scalar: either answer is a rollback
            try
            {
                await api.QueryAsync("mutation rollback($id: String!) { deploymentRollback(id: $id) }", new JsonObject { ["id"] = deploymentId }, cancellationToken);
            }
            catch (RailwayException ex) when (ex.Message.Contains("selection", StringComparison.OrdinalIgnoreCase))
            {
                await api.QueryAsync("mutation rollback($id: String!) { deploymentRollback(id: $id) { id } }", new JsonObject { ["id"] = deploymentId }, cancellationToken);
            }
        }

        public async Task<string> LogsAsync(string deploymentId, CancellationToken cancellationToken)
        {
            var sb = new StringBuilder();
            foreach (var (field, title) in new[] { ("buildLogs", "build"), ("deploymentLogs", "run") })
            {
                try
                {
                    var data = await api.QueryAsync($"query logs($id: String!, $limit: Int) {{ {field}(deploymentId: $id, limit: $limit) {{ message }} }}",
                        new JsonObject { ["id"] = deploymentId, ["limit"] = LogLines }, cancellationToken);
                    var lines = (data[field] as JsonArray ?? []).Select(l => l?["message"]?.ToString() ?? "").ToList();
                    sb.AppendLine(CultureInfo.InvariantCulture, $"--- {title} log, last {lines.Count.ToString(CultureInfo.InvariantCulture)} lines ---");
                    foreach (var line in lines)
                    {
                        sb.AppendLine(line);
                    }
                }
                catch (RailwayException ex)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"--- {title} log: not read ({ex.Message}) ---");
                }
            }

            return sb.ToString();
        }

        private async Task<RailwayDeployment?> FirstAsync(string service, bool successfulOnly, CancellationToken cancellationToken)
        {
            var input = new JsonObject { ["projectId"] = projectId, ["serviceId"] = Id(service), ["environmentId"] = environmentId };
            if (successfulOnly)
            {
                // the live deployment: Railway's DeploymentStatusInput filters by status (`in`, `notIn`)
                input["status"] = new JsonObject { ["in"] = new JsonArray("SUCCESS") };
            }

            var data = await api.QueryAsync(
                "query deployments($input: DeploymentListInput!, $first: Int) { deployments(input: $input, first: $first) { edges { node { id status } } } }",
                new JsonObject { ["input"] = input, ["first"] = 1 }, cancellationToken);
            return data["deployments"]?["edges"] is JsonArray { Count: > 0 } edges ? Parse(edges[0]?["node"]) : null;
        }

        private string Id(string service) =>
            services.TryGetValue(service, out var id) ? id : throw new ArgumentException($"{service} isn't a service deploy.yml names");

        private static RailwayDeployment? Parse(JsonNode? node) =>
            node?["id"]?.ToString() is { Length: > 0 } id ? new RailwayDeployment(id, node["status"]?.ToString() ?? "") : null;
    }
}

/// <summary>One GraphQL request to Railway with one project token; its <c>data</c>, or a masked <see cref="RailwayException"/>.</summary>
public sealed class RailwayGraphQl(HttpClient http, string token)
{
    public async Task<JsonNode> QueryAsync(string query, JsonObject variables, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, RailwayClient.Endpoint)
        {
            Content = new StringContent(new JsonObject { ["query"] = query, ["variables"] = variables }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Project-Access-Token", token);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("ai-factory-deploy", "1"));
        string body;
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken);
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new RailwayException("Railway didn't answer: " + SecretMasker.Mask(ex.Message), ex);
        }

        using (response)
        {
            JsonNode? root;
            try
            {
                root = JsonNode.Parse(body);
            }
            catch (JsonException)
            {
                root = null;
            }

            if (root?["errors"] is JsonArray { Count: > 0 } errors)
            {
                var messages = string.Join("; ", errors.Select(e => e?["message"]?.ToString() ?? "?"));
                throw new RailwayException("Railway refused: " + Cut(SecretMasker.Mask(messages)));
            }

            if (!response.IsSuccessStatusCode || root?["data"] is not JsonObject data)
            {
                throw new RailwayException($"Railway answered HTTP {((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)} without data");
            }

            return data;
        }
    }

    private static string Cut(string text) => text.Length > 300 ? text[..300] + "…" : text;
}
