using System.Text;
using Factory.Core.Stages;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Factory.Cli;

/// <summary>
/// Sends the executor's traces to Langfuse over OTLP/HTTP (ADR-015, verified 2026-12-05):
/// endpoint {host}/api/public/otel/v1/traces, Basic auth with public:secret key, and
/// x-langfuse-ingestion-version 4. The keys live in a file only the factory's user can read
/// (FACTORY_LANGFUSE_ENV, or ~/.config/factory/langfuse.env); without that file, no traces.
/// </summary>
public static class Telemetry
{
    public static TracerProvider? Start(TextWriter log)
    {
        var path = Environment.GetEnvironmentVariable("FACTORY_LANGFUSE_ENV")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "factory", "langfuse.env");
        if (!File.Exists(path))
        {
            log.WriteLine($"note: no {path}, so no Langfuse traces (docs/SETUP.md)");
            return null;
        }

        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & (UnixFileMode.GroupRead | UnixFileMode.OtherRead | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            {
                throw new InvalidOperationException($"{path} is readable by others; run: chmod 600 {path}");
            }
        }

        var values = File.ReadAllLines(path)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#') && l.Contains('=', StringComparison.Ordinal))
            .ToDictionary(l => l[..l.IndexOf('=', StringComparison.Ordinal)], l => l[(l.IndexOf('=', StringComparison.Ordinal) + 1)..].Trim('"'), StringComparer.Ordinal);
        var host = values.GetValueOrDefault("LANGFUSE_HOST", "https://cloud.langfuse.com").TrimEnd('/');
        if (!values.TryGetValue("LANGFUSE_PUBLIC_KEY", out var pk) || !values.TryGetValue("LANGFUSE_SECRET_KEY", out var sk))
        {
            throw new InvalidOperationException($"{path} needs LANGFUSE_PUBLIC_KEY and LANGFUSE_SECRET_KEY");
        }

        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{pk}:{sk}"));
        return Sdk.CreateTracerProviderBuilder()
            .SetResourceBuilder(ResourceBuilder.CreateDefault().AddService("ai-factory"))
            .AddSource(StageRunner.Source.Name)
            .AddOtlpExporter(o =>
            {
                o.Endpoint = new Uri($"{host}/api/public/otel/v1/traces");
                o.Protocol = OtlpExportProtocol.HttpProtobuf;
                o.Headers = $"Authorization=Basic {auth},x-langfuse-ingestion-version=4";
            })
            .Build();
    }
}
