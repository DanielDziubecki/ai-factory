using System.Text;
using Factory.Core.Notify;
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
        var path = SecretFile.PathFor("langfuse.env", "FACTORY_LANGFUSE_ENV");
        var values = SecretFile.Read(path);
        if (values is null)
        {
            log.WriteLine($"note: no {path}, so no Langfuse traces (docs/SETUP.md)");
            return null;
        }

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
