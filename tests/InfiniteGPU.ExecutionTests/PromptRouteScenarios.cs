using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.DispatchTests;

namespace InfiniteGPU.ExecutionTests;

internal static class PromptRouteScenarios
{
    private static readonly ModelSignature Published = new("pipeline", "fixture/visual",
        [new("image", "image", "png", Optional: true), new("prompt", "text", Optional: true, MaxBytes: 512)],
        [new("text", "text")], new string('a', 40), "image-text-to-text", 10_000);
    private static Dictionary<string, JsonElement> Prompt(string text) => new()
    {
        ["prompt"] = JsonSerializer.SerializeToElement(text)
    };

    internal static void Verify()
    {
        DecoderRoutingChecks.Verify();
        VerifyMediaLimits();
        VerifyTextWindows();
        BoundInputs batch = new([Prompt("first"), Prompt("second")], 0);
        var selected = ModelInspector.ForInputs(Published, batch);
        if (selected.Pipeline != "text-generation" || selected.Inputs is not [{ Name: "prompt", Optional: false, MaxBytes: 512 }] ||
            selected.Outputs != Published.Outputs || selected.Revision != Published.Revision || selected.Source != Published.Source)
            throw new InvalidDataException("Text-only routing changed the published contract.");
        var reordered = Published with { Inputs = [Published.Inputs[1], Published.Inputs[0]] };
        Require(ModelInspector.ForInputs(reordered, batch).Pipeline == "text-generation");
        Require(ModelInspector.ForInputs(Published, new([], 0)) == Published);
        var required = Published with { Inputs = [Published.Inputs[0] with { Optional = false }, Published.Inputs[1]] };
        if (ModelInspector.ForInputs(required, batch) != required) throw new InvalidDataException("A required image was dropped.");
        batch.Items[1]["image"] = JsonSerializer.SerializeToElement("media");
        if (ModelInspector.ForInputs(Published, batch) != Published)
            throw new InvalidDataException("A mixed batch dropped the visual branch.");
        Console.WriteLine("PASS optional image omitted for prompts only, preserving mixed and required inputs.");
    }

    private static void VerifyTextWindows()
    {
        var row = new Dictionary<string, JsonElement>
        {
            ["text"] = JsonSerializer.SerializeToElement("été"),
            ["other"] = JsonSerializer.SerializeToElement("rain")
        };
        var inputs = new BoundInputs([row], 0);
        var encoder = new PipelineNetwork(PipelineFamily.Encoder, 2, 32, 64, 4, 512)
            { TextEncoder = new(0, false, TextPositionBias.None) };
        var tables = new SequenceTables("", true, true, false, true, null);
        var generator = new PipelineNetwork(PipelineFamily.Sequence, 2, 32, 64, 4, 512) { SequenceTables = tables };
        var vectors = generator with { SequenceTables = tables with { EncoderOnly = true } };
        TextInputBudget Budget(PipelineNetwork model, string task) =>
            TextInputBudget.Measure(model, task, inputs, 32, 3) ?? throw new InvalidDataException("Missing input budget.");

        // A BERT pair retains 7 + 6 rows. T5 windows use the prompt allowance and
        // one extra EOS for each non-terminal segment, giving 71 and 70 rows.
        Require(Budget(encoder, "sentence-similarity") == new TextInputBudget(7, 2, 1730));
        Require(Budget(vectors, "feature-extraction") == new TextInputBudget(32, 3, 9187));
        Require(Budget(vectors, "sentence-similarity") == new TextInputBudget(32, 6, 18219));
        Require(Budget(generator, "text2text-generation") ==
            new TextInputBudget(32, 3, 9187) { DecoderWindows = 3, ProjectedBytes = 9187 });

        var paired = generator with { SequenceTables = null, SequenceClassifier = new("model.", "head.", 2, false, 32, 3) };
        Require(Budget(paired, "text-classification") == new TextInputBudget(7, 1, 1845));
        row["labels"] = JsonSerializer.SerializeToElement(new[] { "red", "bleu" });
        Require(Budget(paired, "zero-shot-classification") == new TextInputBudget(30, 2, 15210));
        row["text"] = JsonSerializer.SerializeToElement(new string('x', 73));
        Require(Budget(paired, "text-classification") == new TextInputBudget(32, 3, 20383));
    }

    private static void VerifyMediaLimits()
    {
        var language = new GatedTextGeometry(1, 32, 64, 2, 1, 16, 64, 65536, 16,
            ["full_attention"], [5000], 1e-5, 1e-8, 3.87, .2, 20, "silu", false, false, 1, null);
        var tower = new AxialTowerGeometry(1, 32, 64, 2, 14, 2, 32, 32, 2, "gelu", 1e-5,
            new(10000, "axial"), ["window_attention"]);
        var model = new GatedDecoderGeometry(language, tower, 60, 61, 128, 32, "gelu");
        model.Validate();
        var network = new PipelineNetwork(PipelineFamily.Causal, model.Projection - 1, 32, 64, 2,
            language.MaxPositionEmbeddings) { Gated = model };
        var bundle = new PipelineBundle(Published.Model, Published.Revision!, "video-text-to-text", "gated_decoder",
            "test", []) { Network = network };
        var definition = new TemplateDefinition(Published.Source, Published.Model,
            [new("video", "video", "mp4"), Published.Inputs[1]], Published.Outputs, Published.Revision, bundle.Tag);
        var row = Prompt("été");
        row["video"] = JsonSerializer.SerializeToElement("clip");
        var before = new PipelineLimits { VideoFramesPerPrompt = 256 };
        var selected = MediaPlanning.ForRequest(definition, bundle, new([row], 2048), before);
        int expected = 3 + 128 * (256 + 20) + 5;
        Require(ModelRuns.PromptLimit(row, selected) == expected);
        Require(ModelRuns.PromptLimit(row, null) == 16384 + 64 + 5);
        var frozen = JsonSerializer.SerializeToElement<PipelineRuntimeLimits>(selected, JsonSerializerOptions.Web);
        before.VideoFramesPerPrompt = 2;
        var after = MediaPlanning.ForRequest(definition, bundle, new([row], 2048), before);
        Require(ModelRuns.PromptLimit(row, after) == 3 + 256 + 20 + 5);
        Require(ModelRuns.PromptLimit(row, frozen.Deserialize<PipelineRuntimeLimits>(JsonSerializerOptions.Web)) == expected);
        Require(ModelRuns.PromptLimit(Prompt("été"), selected) == 64 + 5);
        Require(MediaPlanning.MediaTokens(network, null, 1, 0, 0) == 259);
        Require(model.TransferBytes(1, 0, 256) == 9L + 128L * (52 + 1024 * 32 * sizeof(float)));
        VerifyImageGrid(before, network, bundle, definition);
        VerifyVideoGrid(network, bundle, definition, row);
        Console.WriteLine("PASS video token limits follow temporal patches and survive a settings change.");
    }

    private static void VerifyVideoGrid(PipelineNetwork network, PipelineBundle bundle, TemplateDefinition definition,
        Dictionary<string, JsonElement> row)
    {
        var processor = new AxialProcessor()
            .Include("video_preprocessor_config.json", JsonSerializer.SerializeToElement(new { max_video_frame_tokens = 128 }))
            .Include("processor_config.json", JsonSerializer.SerializeToElement(new
            {
                video_processor = new { max_video_frame_tokens = 4096, num_frames = 5, temporal_patch_size = 2 }
            }));
        var gated = network.Gated!;
        gated = gated with { VisionConfig = processor.Apply(gated.VisionConfig!) };
        network = network with { Gated = gated };
        bundle = bundle with
        {
            Network = network,
            Layout = new(network, Enumerable.Repeat(new BlockFootprint(8192, 4096), network.Blocks).ToArray(), default, 1024)
        };
        var known = new BoundInputs([row], 2048, 640 * 480) { Resolutions = [new(640, 480)] };
        var policy = new PipelineLimits { VideoFramesPerPrompt = 32, MaxImagePixels = 64_000_000, MaxImageSide = 8192 };
        VerifyMediaAdmission(definition, bundle, known, policy);
        var small = PipelineSchedule.Create(definition, known, bundle, policy, []);
        var large = PipelineSchedule.Create(definition, new([row], 2048), bundle, policy, []);
        int rows = small.ExecutionLimits.InputGridRows;
        Require(small.ExecutionLimits.VideoFramesPerPrompt == 5 && policy.VideoFramesPerPrompt == 32);
        var full = bundle.Layout!;
        var encoder = gated.RetainMedia(full.Encoder(gated.Embedding), rows, 5, policy.SourcePixels, 384L << 20);
        var local = gated.RetainMedia(full, rows, 5, policy.SourcePixels, 384L << 20);
        Require(encoder.Blocks[0] == local.Blocks[0] && encoder.Blocks[0].Resident > (384L << 20));
        Require(encoder.Blocks[1..].SequenceEqual(full.Blocks[1..gated.Embedding]));
        Require(local.Blocks[gated.Embedding].Resident - full.Blocks[gated.Embedding].Resident ==
            3L * rows / 4 * gated.TextConfig.HiddenSize * sizeof(float));
        Require(local.Blocks.Select(c => c.Transfer).SequenceEqual(full.Blocks.Select(c => c.Transfer)));
        Require(rows == 34 * 46 && large.ExecutionLimits.InputGridRows == 4096 * 4);
        Require(small.PeakBytes < large.PeakBytes);
        Require(ModelRuns.PromptLimit(row, small.ExecutionLimits) == 3 * (rows / 4 + 20) + 3 + 5);
        Require(gated.TransferBytes(0, 2, 32, rows) == 9L + 3 * (52 + rows * 32 * sizeof(float)));
        Require(gated.TransferBytes(gated.Embedding - 1, 2, 32, rows) == 9L + 3 * (52 + rows / 4 * 32 * sizeof(float)));
        Console.WriteLine("PASS video processor frame and resolution bounds apply to cost, memory and transfers.");
    }

    private static void VerifyMediaAdmission(TemplateDefinition definition, PipelineBundle bundle,
        BoundInputs known, PipelineLimits policy)
    {
        var language = bundle.Network!.Gated!.TextConfig;
        var decoder = new HubRevision(bundle.Repository, bundle.Revision, false, new()
        {
            ModelType = "llama", NumHiddenLayers = language.NumHiddenLayers, HiddenSize = language.HiddenSize,
            IntermediateSize = language.IntermediateSize, NumAttentionHeads = language.NumAttentionHeads,
            MaxPositionEmbeddings = language.MaxPositionEmbeddings, VocabSize = language.VocabSize
        });
        var (measured, budget) = MediaPlanning.Prepare(definition with { MaxNewTokens = 1 },
            bundle with { Decoder = decoder }, known, policy);
        Require(budget is { OutputTokens: 1, FileBytes: > 0 } && budget.Model == decoder);
        Require(measured.InputGridRows == 34 * 46);
        if (definition.Pipeline == "video-text-to-text") Require(measured.VideoFramesPerPrompt == 5);
        var tower = bundle.Network!.Gated!.VisionConfig!;
        var undersized = policy with { MaxImageSide = tower.PatchSize * tower.MergeSize - 1 };
        Reject(() => MediaPlanning.Prepare(definition, bundle, known, undersized));
        Reject(() => PipelineSchedule.Create(definition, known, bundle, undersized, []));

        static void Reject(Action measure)
        {
            try { measure(); }
            catch (AdmissionException error) when (error.Status == 422) { return; }
            throw new InvalidDataException("A patch exceeded the configured side limit.");
        }
    }

    private static void VerifyImageGrid(PipelineLimits policy, PipelineNetwork network, PipelineBundle bundle,
        TemplateDefinition definition)
    {
        var axial = network.Gated!;
        var geometry = axial with { VisionConfig = axial.VisionConfig! with { MaxImageTokens = 4096 } };
        network = network with { Gated = geometry };
        bundle = bundle with
        {
            Network = network, Tag = Published.Pipeline!,
            Layout = new(network, Enumerable.Repeat(new BlockFootprint(8192, 4096), network.Blocks).ToArray(), default, 1024)
        };
        definition = definition with { Inputs = Published.Inputs, Pipeline = bundle.Tag, MaxNewTokens = 1 };
        var row = Prompt("été");
        row["image"] = JsonSerializer.SerializeToElement("image");
        var known = new BoundInputs([row], 2048, 640 * 480) { Resolutions = [new(640, 480)] };
        var unknown = new BoundInputs([row], 2048);
        policy = policy with { MaxImagePixels = 64_000_000, MaxImageSide = 8192 };
        VerifyMediaAdmission(definition, bundle, known, policy);
        var small = PipelineSchedule.Create(definition, known, bundle, policy, []);
        var large = PipelineSchedule.Create(definition, unknown, bundle, policy, []);
        int rows = small.ExecutionLimits.InputGridRows;
        Require(rows == 34 * 46 && large.ExecutionLimits.InputGridRows == 4096 * 4);
        Require(small.PeakBytes < large.PeakBytes);
        Require(ModelRuns.PromptLimit(row, small.ExecutionLimits) == rows / 4 + 3 + 5);
        Require(geometry.TransferBytes(0, 2, 0, rows) == 9L + 52 + rows * 32 * sizeof(float));
        Require(geometry.TransferBytes(geometry.Embedding - 1, 2, 0, rows) == 9L + 52 + rows / 4 * 32 * sizeof(float));
        Console.WriteLine("PASS dynamic image grid uses the uploaded dimensions and retains the full bound without headers.");
    }

    internal static async Task RunAsync(TestDatabase database)
    {
        const string owner = "prompt-route-owner";
        var token = database.Token;
        await using var db = database.Open();
        db.Users.Add(new Entity.ApplicationUser { Id = owner, UserName = owner, Balance = 20, IsActive = true });
        await db.SaveChangesAsync(token);
        db.ChangeTracker.Clear();
        var context = new RunContext();
        var writer = new ModelRunWriter(db, database.Clock, context, null!, null!, Options.Create(new PipelineLimits()));
        var data = new BoundInputs([Prompt("first"), Prompt("second")], 0);
        var selected = ModelInspector.ForInputs(Published, data);
        var definition = new TemplateDefinition(Published.Source, Published.Model, Published.Inputs, Published.Outputs,
            Published.Revision, Published.Pipeline, MaxNewTokens: 7, MaxItems: 2);
        foreach (bool distributed in new[] { false, true })
        {
            PipelineStage[] stages = distributed ? [new(0, 1, 200L << 20, 1200), new(1, 2, 220L << 20, 34)] :
                [new(0, 3, 240L << 20, 1234)];
            var schedule = new PipelineSchedule(stages, data.Items.Select((row, i) => new PipelineInput(i, row, null)).ToArray(), null)
                { ExecutionLimits = new() };
            var price = new RateCard().Tokens(16, 14, schedule.PeakBytes, cpuOnly: true);
            var id = Guid.NewGuid();
            await writer.PipelineAsync(owner, id, "prompt-only", definition, data, selected, schedule, price, token);
            db.ChangeTracker.Clear();
            var job = await db.Tasks.Include(t => t.Items).Include(t => t.Subtasks)
                .Include(t => t.ExecutionPlans).ThenInclude(p => p.Stages).AsSplitQuery().SingleAsync(t => t.Id == id, token);
            Require(job.Type == TaskType.Inference && job.Items.Count == 2 && job.Subtasks.Count == 2);
            Require(job.RequiredRamBytes == schedule.PeakBytes);
            foreach (var item in job.Items)
            {
                var work = job.Subtasks.Single(s => s.ShardIndex == item.Position);
                Require(item.ResultSubtaskId == (distributed ? null : work.Id));
                var request = JsonSerializer.Deserialize<PipelineParameters>(work.Params, JsonSerializerOptions.Web)!;
                Require(request.Pipeline.Pipeline == "text-generation" && request.Pipeline.Revision == Published.Revision);
                Require(request.Pipeline.Inputs.Single() == selected.Inputs.Single());
                Require(request.Pipeline.Outputs.Single() == Published.Outputs.Single() && request.Pipeline.MaxNewTokens == 7);
                Require(request.Inputs["prompt"].GetString() == data.Items[item.Position]["prompt"].GetString());
                Require(distributed == (request.Partition != null));
            }
            if (distributed)
            {
                var plan = job.ExecutionPlans.Single();
                Require(plan.Stages.Single(s => s.Index == 0).InputNamesJson == "[\"prompt\"]");
                Require(plan.Stages.Single(s => s.IsTerminal).OutputNamesJson == "[\"text\"]");
            }
        }
        Console.WriteLine("PASS SQL prompt routing preserves identifiers, ordering, limits and outputs across one and two stages.");
    }
}
