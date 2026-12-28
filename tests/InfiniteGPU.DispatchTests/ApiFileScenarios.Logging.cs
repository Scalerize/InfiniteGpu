using System.Collections.Concurrent;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Compute.Hub;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    // Prevent any network lookup by this fixture. Metadata seeded in the real cache still exercises
    // the production reader. A deliberately unsafe exception message must never escape the filter.
    private sealed class OfflineCatalog(ModelCatalogReader reader, PipelineMetadataCache cache) : IModelCatalogReader
    {
        internal const string Marker = "confidential-test-upstream-token";
        public Task<PipelineBundle> ReadAsync(string model, string? revision, CancellationToken ct)
        {
            if (model == "fixture/unavailable") throw new HttpRequestException(Marker);
            if (!cache.TryGet(model, revision, out _))
                throw new InvalidOperationException("The offline fixture requires pinned, cached metadata.");
            return reader.ReadAsync(model, revision, ct);
        }
    }

    private sealed class ApiJournal : ILoggerProvider, ILogger
    {
        private sealed record Entry(int Id, LogLevel Level, string? Trace, string? Operation, string? Outcome,
            int? StatusCode, double? Elapsed, string Message, bool Restricted);
        private readonly ConcurrentQueue<Entry> _entries = new();

        public ILogger CreateLogger(string categoryName) =>
            categoryName.StartsWith("InfiniteGPU.Backend.Features.Templates.", StringComparison.Ordinal) ||
            categoryName.StartsWith("InfiniteGPU.Backend.Features.Delegation.", StringComparison.Ordinal)
                ? this : NullLogger.Instance;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Dispose() { }

        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? error,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id is not (4701 or 4703 or 4704)) return;
            var values = (IReadOnlyList<KeyValuePair<string, object?>>)state!;
            object? Value(string name) => values.FirstOrDefault(e => e.Key == name).Value;
            _entries.Enqueue(new Entry(eventId.Id, level, Value("TraceId") as string, Value("Operation") as string,
                Value("Outcome") as string, Value("StatusCode") as int?, Value("ElapsedMs") as double?,
                formatter(state, error) + error?.Message,
                error == null && values.All(v => v.Key is "{OriginalFormat}" or "Operation" or "TraceId" or
                    "Outcome" or "StatusCode" or "ElapsedMs")));
        }

        internal void VerifyRegions(params string[] secrets)
        {
            var entries = _entries.ToArray();
            Require(entries.All(e => e.Restricted && e.Trace is { Length: 32 } && e.Trace.All(char.IsAsciiHexDigit) &&
                secrets.All(value => !e.Message.Contains(value, StringComparison.Ordinal))));
            foreach (var operation in new[] { "QuoteRegion", "SubmitRegion", "CloseRegion" })
            {
                Require(entries.Any(e => e.Operation == operation && e.Id == 4704 &&
                    e is { Outcome: "Succeeded", StatusCode: >= 200 and < 300, Elapsed: >= 0 }));
            }
            Require(entries.Any(e => e is { Operation: "QuoteRegion", Outcome: "Rejected", StatusCode: 422 }));
            Require(entries.Any(e => e is { Operation: "SubmitRegion", Outcome: "Rejected", StatusCode: 409 }));
            foreach (var span in entries.GroupBy(e => (e.Trace, e.Operation)))
                Require(span.Select(e => e.Id).SequenceEqual([4703, 4704]));
        }

        internal void Verify(params string[] secrets)
        {
            var entries = _entries.ToArray();
            Require(entries.All(e => !string.IsNullOrWhiteSpace(e.Trace) && !e.Message.Contains("sig=") &&
                !e.Message.Contains(OfflineCatalog.Marker) && secrets.All(s => !e.Message.Contains(s, StringComparison.Ordinal))));
            Require(entries.Count(e => e is { Id: 4701, Level: LogLevel.Error, StatusCode: 503 }) == 1);
            Require(entries.Any(e => e is { Id: 4704, Outcome: "Rejected", StatusCode: 403 }));
            Require(entries.Any(e => e is { Id: 4704, Outcome: "Succeeded", StatusCode: 202 }));
            foreach (var span in entries.Where(e => e.Id is 4703 or 4704).GroupBy(e => (e.Trace, e.Operation)))
                Require(span.Select(e => e.Id).SequenceEqual([4703, 4704]));
        }
    }

    private sealed partial class FileScenarios
    {
        internal async Task JournalAsync(ApiJournal journal)
        {
            var failure = await PostAsync(_general, "/v1/models/inspect", 503, new { model = "fixture/unavailable" });
            Require(!failure.GetRawText().Contains(OfflineCatalog.Marker));
            journal.Verify(_general, _restricted, _foreign, _sibling, _owner, _outsider, _provider);
            Console.WriteLine("PASS correlated API mutation events, scoped denials and a redacted dependency failure.");
        }
    }
}
