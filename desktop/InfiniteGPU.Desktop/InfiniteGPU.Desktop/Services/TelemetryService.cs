using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.Extensibility;

namespace InfiniteGPU.Desktop.Services;

/// <summary>Local diagnostics by default. Remote diagnostics require explicit, separate opt-in.</summary>
public sealed class TelemetryService : IDisposable, IProviderTelemetry
{
    private readonly TelemetryConfiguration? _configuration;
    private readonly TelemetryClient? _client;

    public TelemetryService()
    {
        if (!bool.TryParse(Environment.GetEnvironmentVariable("INFINITEGPU_DIAGNOSTICS_ENABLED"), out var enabled)
            || !enabled) return;
        var destination = Environment.GetEnvironmentVariable("INFINITEGPU_DIAGNOSTICS_CONNECTION_STRING");
        if (string.IsNullOrWhiteSpace(destination)) return;

        TelemetryConfiguration? configuration = null;
        try
        {
            configuration = TelemetryConfiguration.CreateDefault();
            configuration.TelemetryInitializers.Clear();
            configuration.ConnectionString = destination;
            if (!Uri.TryCreate(configuration.TelemetryChannel.EndpointAddress, UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme != Uri.UriSchemeHttps || !endpoint.IsDefaultPort || endpoint.UserInfo.Length != 0)
            {
                configuration.Dispose();
                return;
            }

            var client = new TelemetryClient(configuration);
            client.Context.Component.Version = typeof(TelemetryService).Assembly.GetName().Version?.ToString();
            _configuration = configuration;
            _client = client;
        }
        catch (Exception)
        {
            configuration?.Dispose();
            Debug.WriteLine("Remote diagnostics unavailable.");
        }
    }

    // Only constants cross this boundary. Never send exception messages, stack traces, IDs or arbitrary properties.
    internal static (string Area, string Kind) Classify(Exception error, IDictionary<string, string>? properties)
    {
        var area = properties is not null && properties.TryGetValue("context", out var context)
            ? context switch
            {
                "RunConnectionLoopAsync" => "connection",
                "RunConnectionLoopAsync.Finally" or "DisposeHubConnectionAsync" => "disconnect",
                "RunWorkerLoopAsync" => "worker",
                "ProcessExecutionRequestAsync" => "execution",
                _ => "other"
            }
            : "other";
        var kind = error switch
        {
            HttpRequestException => "network",
            TimeoutException => "timeout",
            IOException => "io",
            InvalidOperationException => "state",
            UnauthorizedAccessException => "access",
            _ => "other"
        };
        return (area, kind);
    }

    public void TrackException(Exception exception, IDictionary<string, string>? properties = null)
    {
        if (exception is OperationCanceledException) return;
        var (area, kind) = Classify(exception, properties);
        Debug.WriteLine($"Worker failure in {area} ({kind}).");
        if (_client is null) return;
        try
        {
            _client.TrackEvent("WorkerFailure", new Dictionary<string, string>
            {
                ["area"] = area,
                ["kind"] = kind
            });
        }
        catch (Exception) { Debug.WriteLine("Remote diagnostics unavailable."); }
    }

    public void Dispose()
    {
        try { _client?.Flush(); }
        finally { _configuration?.Dispose(); }
    }
}
