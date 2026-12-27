using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class ComponentReplayTests
{
    private const string Model = "local/library";
    private static readonly string Revision = Model + "@" + new string('a', 40);

    [Fact]
    public void WorkerUsesOnlyItsOwnPinnedSelection()
    {
        var configured = new Dictionary<string, string>
        {
            [Model] = Revision, ["other/example"] = "other/example@" + new string('f', 40)
        };
        var catalog = ComponentSelection.Apply(new() { IncludeAlternatives = true }, configured);
        var empty = ComponentSelection.Replay(catalog, null, null, null);
        Assert.Empty(empty.PinnedComponents!);
        Assert.False(empty.IncludeAlternatives);
        Assert.False(empty.AutoResolveComponents);
        var selection = new Dictionary<string, string> { [Model] = Revision };
        var worker = ComponentSelection.Replay(catalog, selection, null, null);
        selection[Model] = "";
        Assert.Equal(Revision, Assert.Single(worker.PinnedComponents!).Value);
        Assert.Throws<InvalidDataException>(() => ComponentSelection.Replay(catalog, selection, null, null));
        selection[Model] = Model + "@" + new string('b', 40);
        Assert.Throws<InvalidDataException>(() => ComponentSelection.Replay(catalog, selection, null, null));
    }

    [Fact]
    public void AdapterAndCoefficientBelongToTheirOwnLease()
    {
        var choice = new PipelineAdapter(Revision, "delta.safetensors", "baked", .75);
        var catalog = ComponentSelection.Apply(new(), null, choice);
        var pins = catalog.PinnedComponents;
        Assert.Throws<InvalidDataException>(() => ComponentSelection.Replay(catalog, null, null, null));
        Assert.Throws<InvalidDataException>(() =>
            ComponentSelection.Replay(catalog, pins, choice with { Scale = 1 }, null));
        var exact = ComponentSelection.Replay(catalog, pins, choice, null);
        Assert.Equal(choice, exact.Adapter);
        Assert.Equal(Revision, Assert.Single(exact.PinnedComponents!).Value);
    }
}
