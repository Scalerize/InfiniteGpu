using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.DispatchTests;

internal static class EncoderWindowChecks
{
    internal static void Verify()
    {
        const int rows = 1500, width = 384, rate = 16000, chunk = 256;
        const string task = "automatic-speech-recognition";
        const string embedding = "decoder.embed_tokens.weight";
        var network = new PipelineNetwork(PipelineFamily.SpeechEncoder, 4, width, 1536, 6, rows, SampleRate: rate)
        {
            SpeechEncoder = new("model.", true, false, false, 80, 512, 0) { Languages = ["en", "fr"], Vocabulary = 128 }
        };
        var geometry = new CrossAttentionGeometry("decoder.", embedding, embedding, rows, network.Blocks - 1, 4,
            false, true, false, true, new string((char)8191, 4), false) { AutomaticPrefix = ".?.." };
        var config = new DecoderConfig
        {
            ModelType = "cross_attention", NumHiddenLayers = 4, HiddenSize = width, IntermediateSize = 1536,
            NumAttentionHeads = 6, MaxPositionEmbeddings = 448, VocabSize = 128, TieWordEmbeddings = true,
            AttentionBias = true, MlpBias = true, CrossAttention = geometry
        };
        var model = new HubRevision("local/encoder", new string('a', 40), false, config);
        var bundle = new PipelineBundle(model.Repository, model.Commit, task, "", "", [])
            { Network = network, Decoder = model };
        var template = new TemplateDefinition("pipeline", model.Repository, [], [], model.Commit, task,
            WorkerCount: 2, MaxNewTokens: 192, MaxItems: 3);
        var policy = new PipelineLimits
        {
            MaxActivationMiB = 256, MaxAudioInputSeconds = 120, MaxParallelWindows = 2,
            MaxStages = 6, MinSampleRateHz = 16000, MaxSampleRateHz = 48000
        };
        var inputs = new BoundInputs(
            [new(), new() { ["language"] = JsonSerializer.SerializeToElement("fr") }, new()], 5_760_044)
        {
            Waves = [Wave(30, 16000), Wave(60, 48000), Wave(30, 16000)]
        };
        var (limits, budget) = MediaPlanning.Prepare(template, bundle, inputs, policy);
        const int frame = 24 + rows * width * sizeof(float);
        Require(limits.InputAudioSamples == 60 * rate && budget is { Sequences: 3, SourceWindows: 4, DecoderSequences: 4 }
            && budget.ExpectedWindows is [1, 2, 1] && budget.FileBytes == 4L * (9 + frame));
        var layout = MediaLayout.ForCrossAttention(config);
        var job = new ClusterJob(Guid.NewGuid(), model, new(448, chunk, ReturnToEmbedding: true)
            { LeaderMediaFileBytes = budget!.FileBytes }, [new(0, 2), new(2, 2)], 192, 0, 0, 1, 1 << 20,
            JsonLines: true, SequenceCount: 3) { SourceWindows = 4 };
        job.ValidatePurpose();
        Require(new MediaDecoder(job, layout, []).PromptField == "language" && layout.ResolveText(null) == "");
        var single = new ProjectedInput(null, [Part(1)]);
        var pair = new ProjectedInput("fr", [Part(2)]);
        ProjectedInput[] ordered = [single, pair, single];
        Require(ProjectedMedia.Windows(job, ordered, budget.ExpectedWindows) is { Count: 4, Explicit: 2, Rows: null, PerItem: null });
        Require(ProjectedMedia.Windows(job, [single, pair with { Files = [Part(1), Part(1)] }, single]) is { Count: 4, Explicit: 2, Rows: null, PerItem: null });
        Require(ProjectedMedia.Windows(job, [single, single, single], [1, 0, 1]) is { Count: 3, Explicit: 0 });
        Reject(() => ProjectedMedia.Windows(job, [single, single, pair], budget.ExpectedWindows));
        Reject(() => ProjectedMedia.Windows(job, [single, pair, pair]));
        Reject(() => ProjectedMedia.Windows(job, [single, pair with { Files = [] }, single]));
        Reject(() => ProjectedMedia.Windows(job, [single, pair with { Files = [Part(1, -1), Part(1, 1)] }, single]));
        Reject(() => (job with { SourceWindows = 2 }).ValidatePurpose());
        Reject(() => (job with { ExplicitLanguageWindows = 5 }).ValidatePurpose());
        var actual = job with { ExplicitLanguageWindows = 2 };
        Require(actual.Source() == new SourceTransfer(6000, 24, 2, 2));
        Require(actual.MaximumGenerationCalls() == 4 * (2 + 192) + 24 + 2);
        Console.WriteLine("PASS 3 ordered recording inputs, 4 decoder windows, 2 explicit languages and precise IGPA limits.");

        VerifyText(model, policy);

        static WaveHeader Wave(int seconds, int sampleRate) =>
            new(WaveEncoding.Pcm, 1, sampleRate, 16, 2, 44, seconds * sampleRate);
        static ProjectedFile Part(int count, int extra = 0) =>
            new(Guid.NewGuid(), Guid.NewGuid(), 9L + count * frame + extra, new string('a', 64));
    }

    private static void VerifyText(HubRevision source, PipelineLimits policy)
    {
        const int rows = 256, width = 384, chunk = 128;
        const string task = "text2text-generation";
        var network = new PipelineNetwork(PipelineFamily.Sequence, 4, width, 1536, 6, 512);
        var geometry = source.Config.CrossAttention! with
        {
            VariableRows = true, SourceRows = network.Positions, Boundary = network.Blocks - 1,
            PrefixTokens = 1, AutomaticPrefix = null
        };
        var model = source with { Config = source.Config with { CrossAttention = geometry } };
        var bundle = new PipelineBundle(model.Repository, model.Commit, task, "", "", [])
            { Network = network, Decoder = model };
        var template = new TemplateDefinition("pipeline", model.Repository, [], [], model.Commit, task,
            WorkerCount: 2, MaxNewTokens: 12, MaxItems: 2);
        var inputs = new BoundInputs(
        [
            new() { ["text"] = JsonSerializer.SerializeToElement(new string('a', 510)) },
            new() { ["text"] = JsonSerializer.SerializeToElement("x") }
        ], 0);
        var (_, budget) = MediaPlanning.Prepare(template, bundle, inputs, policy with { MaxEmbeddingTokens = rows });
        Require(budget is { Sequences: 2, SourceWindows: 4, ExpectedWindows: null, Model.Config.CrossAttention.SourceRows: rows }
            && budget.FileBytes == new SourceLayout(3, 64).Bytes(width, rows, 2) +
                new SourceLayout(1, 65).Bytes(width, rows, 1));
        var job = new ClusterJob(Guid.NewGuid(), budget!.Model, new(13, 13, ReturnToEmbedding: true)
            { LeaderMediaFileBytes = budget.FileBytes }, [new(0, 1), new(1, 3)], 12, 0, 0, 1, 1 << 20,
            JsonLines: true, SequenceCount: 2) { SourceWindows = 4 };
        job.ValidatePurpose(estimate: true);
        Reject(() => job.ValidatePurpose());
        Require(new MediaDecoder(job, budget.Layout, []).PromptField == null);

        var first = new ProjectedInput(null, [Part(1, rows), Part(2, 19)]);
        var second = new ProjectedInput(null, [Part(1, 7)]);
        var windows = ProjectedMedia.Windows(job, [first, second]);
        Require(windows is { Count: 4, Explicit: 0, PerItem: [3, 1], Rows: [rows, rows, 19, 7] });
        var actual = job with { WindowsByItem = windows.PerItem, SourceRowsByWindow = windows.Rows };
        actual.ValidatePurpose();
        Require(SourceTransfer.For(actual.Model.Config.CrossAttention, chunk, 4, 0, windows.Rows) ==
            new SourceTransfer(538, 6, 0, 0));
        Require(actual.MaximumOutputSteps() == 26);
        var receipt = new GenerationUsage(4, [3, 5, 5, 1], ["stop", "length", "length", "stop"],
            [1, 1, 1, 1], [2, null, null, 2]);
        Require(GenerationWork.Units(actual, receipt) == (536, 13));
        Reject(() => ProjectedMedia.Windows(job, [first with { Prompt = "duplicate" }, second]));
        Reject(() => ProjectedMedia.Windows(job, [first with { Files = [Part(2, 19), Part(1, rows)] }, second]));
        Reject(() => ProjectedMedia.Windows(job, [first with { Files = [Part(2, rows), Part(1, 1)] }, second]));
        Reject(() => (actual with { WindowsByItem = [1, 3] }).ValidatePurpose());
        Reject(() => (actual with { SourceRowsByWindow = [rows, 7, 19, 7] }).ValidatePurpose());
        Reject(() => (actual with { MaxNewTokens = 2 }).ValidatePurpose());
        Console.WriteLine("PASS 2 text inputs, 4 ordered windows, 6 source chunks, shared output budget and original input counts.");

        static ProjectedFile Part(int count, int last) => new(Guid.NewGuid(), Guid.NewGuid(),
            new SourceLayout(count, last).Bytes(width, rows, 1), new string('a', 64));
    }

    private static void Reject(Action run)
    {
        try { run(); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("Accepted inconsistent encoder windows.");
    }

    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("Invalid encoder window accounting.");
    }
}
