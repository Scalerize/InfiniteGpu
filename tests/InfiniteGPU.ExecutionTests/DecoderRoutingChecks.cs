using System.Text;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.ExecutionTests;

internal static class DecoderRoutingChecks
{
    private const long MiB = 1L << 20;
    private static readonly HubRevision Model = new("test/weights", new string('a', 40), false, new DecoderConfig
    {
        ModelType = "llama", NumHiddenLayers = 3, HiddenSize = 32, IntermediateSize = 64,
        NumAttentionHeads = 4, MaxPositionEmbeddings = 512, VocabSize = 128
    });

    internal static void Verify()
    {
        VerifyBinding();
        VerifyPlacement();
        VerifyDeadlines();
        VerifyCapacity();
        Console.WriteLine("PASS decoder input limits, optional modalities, placement preferences, cold transfer budgets and capacity diagnostics.");
    }

    private static void VerifyBinding()
    {
        var signature = new ModelSignature("pipeline", Model.Repository,
            [new("audio", "audio", Optional: true), new("prompt", "text"), new("image", "image", Optional: true)],
            [new("text", "text")], Model.Commit, "audio-text-to-text");
        var definition = new TemplateDefinition(signature.Source, signature.Model, signature.Inputs, signature.Outputs,
            signature.Revision, signature.Pipeline, MaxNewTokens: 3, MaxItems: 2, Partitioning: new()
            { Enabled = true, RequestedStageCount = 2, TargetStageMemoryBytes = 256 * MiB });
        var bundle = new PipelineBundle(Model.Repository, Model.Commit, signature.Pipeline!, "fixture", "test", [])
        {
            Program = new("fixture", ["audio-text-to-text", "text-generation"]), Decoder = Model
        };
        var policy = new LanguageOptions { MaxNewTokens = 6, MaxContext = 1024, MaxInferenceSequences = 2, MaxPromptBytes = 256 };
        static Dictionary<string, JsonElement> Text(string text) => new() { ["prompt"] = JsonSerializer.SerializeToElement(text) };
        var inputs = new BoundInputs([Text("first\nline"), Text("été")], 0);
        var selected = new PipelineSelection(ModelInspector.ForInputs(signature, inputs), bundle);
        var id = Guid.NewGuid();
        DecoderSubmission? Map(TemplateDefinition d, PipelineSelection? s, BoundInputs rows) =>
            DecoderSubmission.Create(id, "two items", d, rows, s, policy);
        var native = Map(definition, selected, inputs) ?? throw new InvalidDataException("Missing native text route.");
        Require(native.Command is { JsonLines: true, WorkerCount: 0 } && native.Command.TaskId == id);
        Require(native.Command.Prompt.Split('\n').Select(x => JsonSerializer.Deserialize<string>(x))
            .SequenceEqual(["first\nline", "été"]));
        Require(native.Pipeline?.Preference == new DecoderPreference(2, 256 * MiB));
        var direct = Map(definition with { Source = "language", WorkerCount = 2 }, null, inputs)!;
        Require(direct.Pipeline == null && direct.Command == (native.Command with { WorkerCount = 2 }));
        Require(Map(definition, selected with { Bundle = bundle with { Decoder = null } }, inputs) == null);
        Require(Map(definition, selected with { Bundle = bundle with { Program = null } }, inputs) == null);
        Require(Map(definition with { MaxNewTokens = 4 }, selected, inputs) == null);
        Require(Map(definition with { ContextTokens = 513 }, selected, inputs) == null);
        Require(Map(definition with { Precision = "bfloat16" }, selected, inputs) == null);
        Require(Map(definition, selected, new([Text("  ")], 0)) == null);
        Require(Map(definition, selected, new([], 0)) == null);
        var extra = signature with { Outputs = [.. signature.Outputs, new("scores", "json")] };
        Require(ModelInspector.ForInputs(extra, inputs) == extra);
        policy.MaxPromptBytes = Encoding.UTF8.GetByteCount(native.Command.Prompt);
        Require(Map(definition, selected, inputs) != null);
        --policy.MaxPromptBytes;
        Require(Map(definition, selected, inputs) == null);
        policy.MaxPromptBytes = 256;
        policy.MaxInferenceSequences = 1;
        Require(Map(definition, selected, inputs) == null);
    }

    private static void VerifyPlacement()
    {
        var limits = new LanguageOptions { FrameMiB = 4, MaxRelayMiB = 64, MaxWorkers = 4, OfferLimit = 4 };
        var work = new Workload(128, 16);
        WorkerOffer[] offers = [new("a", 512 * MiB, 1e9, 1e6, .001), new("b", 512 * MiB, 1e9, 1e6, .001)];
        PlacementAttempt Place(DecoderPreference? preference) => DecoderPlacement.Fit(Model, work, offers, 0,
            new PlacementOptions(2), false, limits, null, default, preference);
        Require(Place(new(2, 256 * MiB)).Placement is { Stages.Count: 2 });
        Require(Place(new(2, 1)).Placement == null);
        Require(offers.All(o => o.MemoryBytes == 512 * MiB) && Place(null).Placement != null);
    }

    private static void VerifyDeadlines()
    {
        var limits = new LanguageOptions { ConnectSeconds = 120, StartupSeconds = 14400, WorkSeconds = 14400,
            AdditionalTransferSeconds = 57600, IdleSeconds = 180, BandwidthWeight = 1.6, WeightTransferMbps = 20 };
        var work = new Workload(128, 127) { StreamWeights = true, PhaseWeights = true };
        var job = new ClusterJob(Guid.NewGuid(), Model, work, [new(0, 1), new(1, 2)], 1, 0, 0, 10, 4 << 20);
        var original = new WorkerAssignment(job, 0, Guid.NewGuid(), "test", 14400, 14400, 180);
        var small = new DecoderDeadlines(limits);
        small.Include(new(2048, 1024), null);
        Require(small.Apply(original, 1) == original);
        Require(!JsonSerializer.Serialize(original, JsonSerializerOptions.Web).Contains("weightReadSeconds"));
        var large = new DecoderDeadlines(limits);
        // Initial downloads overlap. The second pass visits each PC in turn.
        large.Include(new(30_000_000_000, 10_000_000_000), 20);
        large.Include(new(20_000_000_000, 20_000_000_000), 100);
        var group = large.Apply(original, 2);
        Require(group is { StartupSeconds: 19200, WorkSeconds: 38400, LinkSeconds: 19200, IdleSeconds: 180 });
        var second = large.Apply(original with { Index = 1, Prompt = null }, 2);
        Require(second.StartupSeconds == group.StartupSeconds && second.WorkSeconds == group.WorkSeconds);
        Require(large.Apply(original with { Job = job with { Epochs = 1 } }, 2).WorkSeconds == limits.WorkSeconds);
        var limited = new DecoderDeadlines(limits);
        limited.Include(new(24_159_189_970, 86_890_247_168), 2);
        var slow = limited.Apply(original, 3);
        Require(slow.StartupSeconds is > 18000 and < 19000 && slow.StartupSeconds + slow.WorkSeconds == 86400);
        Require(slow.LinkSeconds == slow.WorkSeconds);
        limits.AdditionalTransferSeconds = 0;
        Require(limited.Apply(original, 3) == original);
    }

    private static void VerifyCapacity()
    {
        var network = new PipelineNetwork(PipelineFamily.Whole, 0, 1, 1, 1, 1);
        var layout = new PipelineLayout(network, [new(100 * MiB, 50 * MiB)], default, 0);
        static PipelineDevice Offer(long ram, long disk) => new(Guid.NewGuid(), ram * MiB, disk * MiB, 1, 1, 1, false);
        string Failure(params PipelineDevice[] pcs)
        {
            var planner = new DevicePlanner(layout, 10 * MiB, [0], pcs, 2 * MiB, MiB);
            try { planner.Plan(0, 0, 4, 1); }
            catch (StageCapacityException e)
            {
                Require(e.Block == 0 && e.RequiredDisk == 53 * MiB && e.Stage.MemoryBytes == 110 * MiB);
                return PipelineSchedule.CapacityMessage(e);
            }
            throw new InvalidDataException("An impossible placement was accepted.");
        }
        Require(Failure(Offer(100, 54)).Contains("110 MiB of usable RAM"));
        Require(Failure(Offer(112, 50)).Contains("53 MiB of usable storage"));
        Require(Failure(Offer(100, 50)).Contains("Both exceed"));
        Require(Failure(Offer(112, 50), Offer(100, 54)).Contains("same PC"));
    }
}
