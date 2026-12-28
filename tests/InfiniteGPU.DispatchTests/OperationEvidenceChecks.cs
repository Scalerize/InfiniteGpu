using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Domain;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.DispatchTests;

internal static class OperationEvidenceChecks
{
    private const string Model = "local/encoder", Text = "text-classification", Token = "token-classification",
        Labels = "zero-shot-classification";
    private static readonly string Revision = new('c', 40);

    private sealed class Reader(PipelineBundle bundle) : IModelCatalogReader
    {
        public Task<PipelineBundle> ReadAsync(string model, string? revision, CancellationToken ct) =>
            model == Model && revision == Revision ? Task.FromResult(bundle) : throw new InvalidDataException("Unpinned operation.");
    }

    internal static async Task RunAsync()
    {
        await ImagePortChecks.RunAsync();
        var scope = new RunContext();
        var program = new TensorProgram("bert", [Text, Labels])
        { ReplayOnly = [Token], ComponentTasks = [new(Labels, CanReplayV1: true)] };
        var ambiguous = new TensorProgram("renamed", [Text, Token]) { AmbiguousClassifier = true };
        if (ambiguous.WithDeclaredTask("ner").Tasks is not [Token] ||
            ambiguous.WithDeclaredTask("sentiment-analysis").Tasks is not [Text] ||
            ambiguous.WithDeclaredTask(null).Tasks.Length != 2 || program.WithDeclaredTask("ner") != program)
            throw new InvalidDataException("A tag must disambiguate a classifier only if its structure has not.");
        var network = new PipelineNetwork(PipelineFamily.Encoder, 1, 8, 16, 2, 64)
        { TextEncoder = new(0, false, TextPositionBias.None) };
        var layout = new PipelineLayout(network, Enumerable.Repeat(new BlockFootprint(4096, 4096), network.Blocks).ToArray(),
            default, 1024);
        var cached = new PipelineBundle(Model, Revision, Text, program.Implementation, "fixture", [])
        { Program = program, Network = network, Layout = layout };
        var policy = new PipelineLimits();
        ModelInspector Inspect(PipelineBundle candidate) => new(new Reader(candidate), null!, Options.Create(policy),
            Options.Create(new LanguageOptions()), null!, scope, null!, null!);
        var inspector = Inspect(cached);
        var withoutLabels = Inspect(cached with { Program = new("bert", [Text]) });
        await RefusedAsync(() => withoutLabels.InspectAsync("owner", new(Model, Revision, Labels), default),
            TensorProgram.MissingLabelRoles);
        var withoutVocabulary = Inspect(cached with
        {
            Program = new("whisper", ["audio-feature-extraction"]),
            Network = network with { SpeechEncoder = new("model.", true, true, false, 80, 512, 16) }
        });
        await RefusedAsync(() => withoutVocabulary.InspectAsync("owner",
            new(Model, Revision, "automatic-speech-recognition"), default), TensorProgram.MissingTokenizer);
        var offered = await inspector.InspectAsync("owner", new(Model, Revision, Studio: true), default);
        if (offered.Runtime != PipelineBundle.Runtime || offered.Pipeline != Text ||
            offered.Operations is not [var plain, var labeled] ||
            plain.Runtime != PipelineBundle.Runtime || labeled.Pipeline != Labels ||
            labeled.Runtime != PipelineBundle.ComponentRuntime)
            throw new InvalidDataException("Studio did not preserve the runtime of each operation.");

        var data = new BoundInputs([new()
        {
            ["text"] = JsonSerializer.SerializeToElement("red"),
            ["labels"] = JsonSerializer.SerializeToElement(new[] { "sport" })
        }], 0);
        var template = new TemplateDefinition("pipeline", Model, labeled.Inputs, labeled.Outputs, Revision, Labels);
        var selected = await inspector.SelectAsync(template, data, default);
        if (selected.Bundle.RequiredRuntime != labeled.Runtime || selected.Signature.Runtime != labeled.Runtime ||
            cached.RequiredRuntime != plain.Runtime || cached.Supports(Token))
            throw new InvalidDataException("The selected operation changed its siblings in the catalog.");

        var job = new PipelineJob(Model, Revision, Labels, cached.Bytes, labeled.Inputs, labeled.Outputs, 1,
            labeled.Runtime);
        var waiting = new WaitingPipelineSpec(new(PipelineSizes.Measure(data), 0, 0, 1, null, policy), job, null);
        var device = new PipelineDevice(Guid.NewGuid(), 8L << 30, 32L << 30, 8, 1000, .1, true);
        if (PipelineSchedule.Refit(waiting, cached, [device], 1) == null)
            throw new InvalidDataException("A waiting operation lost its worker protocol.");
        foreach (var invalid in new[]
        {
            job with { Pipeline = Text }, job with { Runtime = "unknown" }, job with { Model = "other/library" },
            job with { Pipeline = "fill-mask", Runtime = PipelineBundle.Runtime }
        })
            if (PipelineSchedule.Refit(waiting with { Pipeline = invalid }, cached, [device], 1) != null)
                throw new InvalidDataException("A waiting job silently changed its model, operation or runtime.");
        var previous = waiting with { Pipeline = job with { Pipeline = Token, Runtime = PipelineBundle.Runtime } };
        if (PipelineSchedule.Refit(previous, cached, [device], 1) == null)
            throw new InvalidDataException("An old waiting job could not recover its label head.");

        var stored = template with { Pipeline = Token, Inputs = plain.Inputs, Outputs = plain.Outputs };
        var original = new BoundInputs([new() { ["text"] = data.Items[0]["text"] }], 0);
        await RefusedAsync(() => inspector.SelectAsync(stored, original, default));
        scope.TemplateId = Guid.NewGuid();
        var replay = await inspector.SelectAsync(stored, original, default);
        if (replay.Signature.Pipeline != Token || !replay.Bundle.Supports(Token) ||
            replay.Bundle.CacheKey != cached.CacheKey || cached.Supports(Token))
            throw new InvalidDataException("A pinned template could not recover its previous label operation.");
        await RefusedAsync(() => inspector.InspectAsync("owner", new(Model, Revision, Token), default));
        Console.WriteLine("PASS Studio operations, isolated component labels, deferred protocol, V1 template and unsupported new request.");
    }

    private static async Task RefusedAsync(Func<Task> action, string message = TensorProgram.WrongTask)
    {
        try { await action(); }
        catch (NotSupportedException error) when (error.Message == message) { return; }
        throw new InvalidDataException("A new request used an unsupported task.");
    }
}
