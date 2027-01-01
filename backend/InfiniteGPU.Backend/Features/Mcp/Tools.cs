using System.Diagnostics;
using static InfiniteGPU.Mcp.ServerSettings;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace InfiniteGPU.Mcp;

internal sealed class Tools(IHttpContextAccessor accessor, PublicApi api, ILogger<Tools> logger)
{
    internal ValueTask<ListToolsResult> ListAsync(RequestContext<ListToolsRequestParams> request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var caller = Principal.Current(accessor.HttpContext);
        if (!string.IsNullOrEmpty(request.Params?.Cursor))
            throw new McpProtocolException("Invalid tool cursor.", McpErrorCode.InvalidParams);
        return ValueTask.FromResult(new ListToolsResult
        {
            Tools = [.. Catalog.All.Where(t => t.Allowed(caller)).Select(op => Catalog.Tools[op])]
        });
    }

    internal async ValueTask<CallToolResult> CallAsync(RequestContext<CallToolRequestParams> request, CancellationToken ct)
    {
        var call = request.Params;
        if (call == null || !Catalog.ByName.TryGetValue(call.Name, out var op))
            throw new McpProtocolException("Unknown tool.", McpErrorCode.InvalidParams);
        var started = Stopwatch.GetTimestamp();
        int status = 500;
        try
        {
            using var timeout = Deadline(ct);
            var principal = Principal.Current(accessor.HttpContext);
            if (!op.Allowed(principal) || op.Effect == Effect.Run &&
                call.Meta?.ContainsKey("infinitegpu.app/parentExchange") == true)
                throw new ApiFailure(403);
            var args = JsonSerializer.SerializeToElement(call.Arguments ?? new Dictionary<string, JsonElement>());
            if (JsonMarshal.GetRawUtf8Value(args).Length > RequestLimitBytes) throw new ApiFailure(413);
            Submission submission;
            try { submission = Admission.Parse(op, args); }
            catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
            { throw new InvalidArguments(); }
            var data = await api.InvokeAsync(op, principal, submission, timeout.Token);
            var result = JsonSerializer.SerializeToElement(data);
            var text = result.GetRawText();
            if (text.Contains(principal.Key, StringComparison.Ordinal) ||
                text.Contains("sig=", StringComparison.OrdinalIgnoreCase) && text.Contains("https://", StringComparison.OrdinalIgnoreCase))
                throw new ApiFailure(502);
            status = data["status"]!.GetValue<int>();
            return new CallToolResult
            {
                StructuredContent = result,
                Content = [new TextContentBlock { Text = text }]
            };
        }
        catch (InvalidArguments)
        {
            status = 400;
            throw new McpProtocolException("Check the tool arguments, spending limit and replay identity.", McpErrorCode.InvalidParams);
        }
        catch (ApiFailure ex) { return Error(status = ex.Status, ex.Retry); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Error(status = 504); }
        catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
        { return Error(status = 502); }
        finally
        {
            logger.LogInformation(new EventId(8702, "ToolResult"), "Tool {Tool} returned {Status} after {DurationMs} ms",
                op.Name, status, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private static CallToolResult Error(int status, int? retry = null)
    {
        var error = new JsonObject { ["status"] = status, ["error"] = status switch
        {
            401 => "An active API key is required.",
            402 => "Check the balance and approved spending limit.",
            403 => "The caller or parent exchange does not authorize this operation.",
            404 => "Resource unavailable to this key.",
            409 => "Check the previous request, quote and resource version before continuing.",
            410 => "Transfer expired. Renew the file reference.",
            413 => "Payload too large.",
            429 => "Capacity or key budget reached.",
            >= 500 => "Operation outcome uncertain. Check status and preserve the original replay identity.",
            _ => "The public API rejected this input."
        } };
        if (retry.HasValue) error["retryAfterSeconds"] = retry;
        return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = error.ToJsonString() }] };
    }

    private static CancellationTokenSource Deadline(CancellationToken ct)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        source.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
        return source;
    }
}
