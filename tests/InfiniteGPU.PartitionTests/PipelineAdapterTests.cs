using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class PipelineAdapterTests
{
    private static readonly string Commit = new('a', 40);
    private static readonly PipelineAdapter Selection =
        new("org/library/denoiser@" + Commit, "tuned/v1.safetensors", "alphaOverRank", 0.75, 4);

    [Fact]
    public void OnlyTheInspectorMayResolveAnExplicitPublicBase()
    {
        var choice = Selection with { Basis = "org/library" };
        Assert.True(choice.CanInspect());
        Assert.False(choice.IsValid());
        Assert.Throws<InvalidDataException>(() => choice.Pin());
        Assert.Throws<ArgumentException>(() => ComponentSelection.Key(null, choice));
        foreach (var invalid in new[]
        {
            choice with { Basis = "org/library@latest" }, choice with { Basis = "https://org/library" },
            choice with { Basis = "org/../folder" }, choice with { Basis = "org/library/path.gz/.." },
            choice with { File = "tuned/../v1.safetensors" }, choice with { Scale = double.NaN },
            choice with { Scale = double.PositiveInfinity }, choice with { Scaling = "baked" },
            choice with { Version = 2 }, choice with { Alpha = -1 }
        })
            Assert.False(invalid.CanInspect());
    }

    [Fact]
    public void RetryUsesOnlyTheDeclaredRepositoryRevisionAndKeepsTheFolder()
    {
        var choice = Selection with { Basis = "org/library/denoiser" };
        Assert.Equal(Selection, choice.AtRevision("org/library@" + Commit.ToUpperInvariant()));
        foreach (var source in new string?[] { null, "", "org/library@latest", "org/library@" + new string('z', 40),
            "org/Library@" + Commit, choice.Basis + "@" + Commit, "another/library@" + Commit })
            Assert.Null(choice.AtRevision(source));
        Assert.Null(Selection.AtRevision("org/library@" + new string('b', 40)));
    }

    [Fact]
    public void PinnedCacheKeyIncludesTheFileAndCompleteScalingRule()
    {
        var (key, pin) = Selection.Pin();
        var pins = new Dictionary<string, string> { [key] = pin };
        var policy = ComponentSelection.Apply(new(), null, Selection);
        Assert.True(ComponentSelection.Pinned(Selection, pins, policy.PinnedComponents));
        string suffix = ComponentSelection.Key(pins, Selection);
        Assert.Equal(suffix, ComponentSelection.Key(null, Selection));
        Assert.NotEqual(suffix, ComponentSelection.Key(pins));
        var all = new HashSet<string> { suffix };
        foreach (var variant in new[]
        {
            Selection with { Scale = Math.BitIncrement(Selection.Scale) }, Selection with { Alpha = null },
            Selection with { File = "tuned/v2.safetensors" }, Selection with { Basis = "org/library@" + Commit },
            Selection with { Basis = "org/library/denoiser@" + new string('b', 40) },
            Selection with { Scaling = "baked", Alpha = null }
        })
        {
            Assert.True(all.Add(ComponentSelection.Key(null, variant)));
            Assert.Throws<ArgumentException>(() => ComponentSelection.Check(pins, pins, Selection, variant));
        }
        var wrong = new Dictionary<string, string> { [key] = "org/library@" + new string('c', 40) };
        Assert.False(ComponentSelection.Pinned(Selection, wrong, pins));
        Assert.False(ComponentSelection.Pinned(Selection, pins, wrong));
        Assert.Throws<ArgumentException>(() => ComponentSelection.Apply(new(PinnedComponents: wrong), pins, Selection));
        Assert.Throws<ArgumentException>(() => ComponentSelection.Key(wrong, Selection));
        Assert.Throws<ArgumentException>(() => ComponentSelection.Check(pins, pins, Selection, null));
    }

    [Fact]
    public void WorkerUsesOnlyAgreedComponentsEvenWhenItNeedsNoPinnedHeaders()
    {
        var (key, pin) = Selection.Pin();
        var selected = new Dictionary<string, string> { [key] = pin };
        var server = new Dictionary<string, string>(selected) { ["lab/unrelated"] = "lab/unrelated@" + Commit };
        var policy = new HubReadPolicy(PinnedComponents: server) { LegacyProbeBytes = 8192 };
        var worker = ComponentSelection.Replay(policy, selected, Selection, null);
        Assert.False(worker.AutoResolveComponents);
        Assert.Equal(0, worker.LegacyProbeBytes);
        Assert.Empty(worker.CheckpointHeaders!);
        Assert.Equal(selected, worker.PinnedComponents!);
        Assert.Equal(selected, worker.SelectedComponents!);
        Assert.Equal(Selection, worker.Adapter);
        Assert.Equal(2, server.Count);
        Assert.True(policy.AutoResolveComponents);
        var headers = new Dictionary<string, byte[]> { ["merged"] = [5, 6, 7] };
        Assert.Same(headers, ComponentSelection.Replay(policy, null, null, headers).CheckpointHeaders);
        Assert.Throws<InvalidDataException>(() => ComponentSelection.Replay(policy, null, Selection, null));
        Assert.Throws<InvalidDataException>(() => ComponentSelection.Replay(new(), selected, null, null));
        selected[key] = "org/library@" + new string('b', 40);
        Assert.Throws<InvalidDataException>(() => ComponentSelection.Replay(policy, selected, null, null));
        selected[key] = "";
        Assert.Throws<InvalidDataException>(() => ComponentSelection.Replay(policy, selected, null, null));
    }

    [Fact]
    public void AssignmentTransmitsTheRuleOnlyOnceAndRetainsItOnReplay()
    {
        var (key, pin) = Selection.Pin();
        var limits = new PipelineRuntimeLimits { Adapter = Selection, PinnedComponents = new() { [key] = pin } };
        var job = new PipelineJob("org/adapter", new string('d', 40), "text-to-video", 42, [], [],
            1, PipelineBundle.ComponentRuntime, limits) { ComponentPins = limits.PinnedComponents };
        var json = JsonSerializer.Serialize(job, JsonSerializerOptions.Web);
        Assert.Equal(2, json.Split("\"adapter\":").Length);
        var replay = JsonSerializer.Deserialize<PipelineJob>(json, JsonSerializerOptions.Web)!;
        Assert.Equal(Selection, replay.Adapter);
        Assert.True(ComponentSelection.Pinned(replay.Adapter!, replay.ComponentPins, replay.Limits!.PinnedComponents));
        Assert.Equal(ComponentSelection.Uri(job.Model, job.Revision, job.ComponentPins, job.Adapter),
            ComponentSelection.Uri(replay.Model, replay.Revision, replay.ComponentPins, replay.Adapter));
    }
}
