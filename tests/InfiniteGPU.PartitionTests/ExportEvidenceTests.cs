using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Operators;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class ExportEvidenceTests
{
    private static readonly byte[] Program = [7, 9];
    private static CaptureManifest Example()
    {
        var ranges = new Dictionary<string, DimensionRange>
        {
            ["batch"] = new(1, 4), ["steps"] = new(1, 8), ["extent"] = new(3, 17)
        };
        var relations = new Dictionary<string, DimensionRelation> { ["extent"] = new("steps", 2, 1) };
        var axes = new GuardedAxis[]
        {
            new("x", 0, "batch", 1, 4), new("x", 1, "steps", 1, 8),
            new("memory", 0, "batch", 1, 4), new("memory", 2, "extent", 3, 17)
        };
        var capture = new CaptureTrace("torch.export", [
            new("x", "placeholder", []), new("r", "aten.relu.default", ["x"]), new("return", "output", ["r"])])
        {
            Guards = new(1, axes, 1) { Relations = relations },
            Decomposition = new(1, "torch-export", 3, 4, ["aten.relu.default"])
        };
        return new(1, "onnx", "inference", new("transformers", new string('a', 64), null)
        {
            ClassName = "NovelModel", Resolution = new(1, "registry-weights", 16, 1)
        }, [
            new("x", "input", "float32", [new("batch"), new("steps")]),
            new("memory", "input", "float32", [new("batch"), new(2), new("extent")])
        ], [new("value", "output", "float32", [new("batch"), new("steps")])], ranges,
            new("model.onnx", Program.Length, Convert.ToHexStringLower(SHA256.HashData(Program)), 18, 10))
        {
            Capture = capture, Relations = relations, Versions = new() { ["torch"] = "2.10.0+cpu" }
        };
    }

    private static CaptureManifest Read(CaptureManifest proof) => CaptureManifest.Verify(
        JsonSerializer.SerializeToUtf8Bytes(proof, JsonSerializerOptions.Web), Program);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ForecastAxesBindHistoryOnlyOrIndependentBatches(bool sequence)
    {
        var proof = Example();
        var series = new TimeSeriesEvidence(1, sequence ? "sequence" : "tensor", 16, 4);
        var axis = sequence ? "steps" : "batch";
        int max = sequence ? 15 : 32;
        var trace = proof.Capture! with
        {
            TimeSeries = series, Decomposition = null,
            Guards = new(1, [new("past_values", 0, axis, 1, max)], 0)
        };
        var example = proof with
        {
            Capture = trace, Relations = null, Dimensions = new() { [axis] = new(1, max) },
            Inputs = [new("past_values", "input", "float32",
                sequence ? [new(axis)] : [new(axis), new(16), new(3)])],
            Outputs = sequence ? [
                new("mean_predictions", "output", "float32", [new(1), new(4)]),
                new("full_predictions", "output", "float32", [new(1), new(4), new(10)])]
                : [new("prediction_outputs", "output", "float32", [new(axis), new(4), new(3)])]
        };
        Read(example).RequireExportGuards();
        foreach (var invalid in new[]
        {
            series with { Version = 0 }, series with { Layout = "other" },
            series with { Horizon = 3 }, series with { Context = 15 }
        })
            Assert.Throws<InvalidDataException>(() => Read(example with { Capture = trace with { TimeSeries = invalid } }));
        Assert.Throws<InvalidDataException>(() => Read(example with
        {
            Outputs = [example.Outputs[0] with { Name = "unrelated" }, .. example.Outputs[1..]]
        }));
        Assert.Throws<InvalidDataException>(() => Read(example with
        {
            Source = proof.Source with { CheckpointConversion = new(1, "arbitrary", "remote", "x", "y", "untrusted", 0, 0) }
        }));
    }

    [Fact]
    public void RangesAreOrderedBoundToEachInputAndExactEvenWhenAnAxisIsRepeated()
    {
        var example = Example();
        Read(example).RequireExportGuards();
        var trace = example.Capture!;
        var guards = trace.Guards!;
        var axes = guards.Axes;
        foreach (var invalid in new[]
        {
            guards with { Version = 0 }, guards with { CheckedAssertions = -1 },
            guards with { Relations = null }, guards with { Axes = axes[..^1] },
            guards with { Axes = [.. axes, axes[0]] }, guards with { Axes = [.. axes.Reverse()] },
            guards with { Axes = [axes[0] with { Min = 2 }, .. axes[1..]] },
            guards with { Axes = [.. axes[..3], axes[3] with { Axis = 1 }] }
        })
            Assert.Throws<InvalidDataException>(() => Read(example with { Capture = trace with { Guards = invalid } }));
        var previous = Read(example with { Capture = trace with { Guards = null, Decomposition = null } });
        Assert.Throws<InvalidDataException>(previous.RequireExportGuards);
        Assert.Throws<InvalidDataException>(() => Read(example with { Capture = null }).RequireExportGuards());
        Assert.Throws<InvalidDataException>(() => Read(example with { Capture = trace with { Nodes = null } }));
    }

    [Fact]
    public void SingletonMustCoverAnActualPublicAxisWithTwoPossibleBranches()
    {
        var proof = Example();
        var trace = proof.Capture! with { Decomposition = null };
        var one = new SingletonBranch("memory", 0, "batch", 12000);
        CaptureManifest With(SingletonBranch branch) => proof with
        {
            Capture = trace with { Guards = trace.Guards! with { Singleton = branch } }
        };
        Read(With(one)).RequireExportGuards();
        Assert.Throws<InvalidDataException>(() => Read(With(one) with
        {
            Capture = With(one).Capture! with { Decomposition = proof.Capture!.Decomposition }
        }));
        foreach (var invalid in new[]
        {
            one with { Nodes = 0 }, one with { Nodes = 12001 },
            one with { Axis = 1 }, one with { Input = "return" },
            one with { Symbol = "steps" }, new("memory", 2, "extent", 9)
        }) Assert.Throws<InvalidDataException>(() => Read(With(invalid)));
    }

    [Fact]
    public void DecompositionIsBoundToOneVersionOfThePureSourceOperatorsAndBoundedInSize()
    {
        var proof = Example();
        var trace = proof.Capture!;
        var rule = trace.Decomposition!;
        foreach (var invalid in new[]
        {
            rule with { SourceNodes = 2 }, rule with { LoweredNodes = 0 }, rule with { LoweredNodes = 89 },
            rule with { Method = "third-party" }, rule with { Operators = ["aten.abs.default"] },
            rule with { Operators = ["aten.relu.default", "aten.relu.default"] }
        })
            Assert.Throws<InvalidDataException>(() => Read(proof with { Capture = trace with { Decomposition = invalid } }));
        Assert.Throws<InvalidDataException>(() => Read(proof with { Versions = new() { ["torch"] = "future" } }));
        foreach (string op in new[] { "aten.relu_.default", "custom.relu.default", "aten.relu.unknown" })
            Assert.Throws<InvalidDataException>(() => Read(proof with { Capture = trace with
            {
                Nodes = trace.Nodes!.Select(n => n.Id == "r" ? n with { Op = op } : n).ToArray(),
                Decomposition = rule with { Operators = [op] }
            } }));
    }

    [Fact]
    public void WeightBasedSelectionRequiresOneCompatibleClassInTheInstalledRegistry()
    {
        var proof = Example();
        var source = proof.Source;
        var match = source.Resolution!;
        foreach (var invalid in new[]
        {
            source with { Kind = "module" }, source with { ClassName = "pkg.forward" },
            source with { Resolution = match with { Tested = 0 } }, source with { Resolution = match with { Tested = 17 } },
            source with { Resolution = match with { Matched = 2 } }, source with { Resolution = match with { Method = "external" } }
        })
            Assert.Throws<InvalidDataException>(() => Read(proof with { Source = invalid }));
    }

    [Fact]
    public void AnUnboundParameterNeedsAnUnusedInputInTheTrustedSourceGraph()
    {
        var proof = Example();
        var trace = proof.Capture!;
        var record = new UnreadParameter("extra.weight", "p_extra");
        var detail = new UnreadState(1, "fx-liveness", [record]);
        var example = proof with
        {
            Source = proof.Source with { Resolution = null },
            Parameters = [new(record.Name, "float32", [new(4)], true, [])],
            ExternalWeights = [new("active.weight", "state.safetensors", 128, 16, "float32", [4])],
            Capture = trace with
            {
                Nodes = [new(record.Node, "placeholder", []), .. trace.Nodes!],
                OmittedState = detail, Decomposition = null
            }
        };
        Read(example);
        foreach (var invalid in new[]
        {
            detail with { Version = 2 }, detail with { Method = "trust" },
            detail with { Parameters = [] }, detail with { Parameters = [record, record] },
            detail with { Parameters = [record with { Name = "missing" }] },
            detail with { Parameters = [record with { Node = "x" }] },
            detail with { Parameters = [record with { Node = "return" }] }
        })
            Assert.Throws<InvalidDataException>(() => Read(example with { Capture = example.Capture with { OmittedState = invalid } }));
        Assert.Throws<InvalidDataException>(() => Read(example with { Source = example.Source with { Kind = "module" } }));
        Assert.Throws<InvalidDataException>(() => Read(example with { ExternalWeights = [] }));
        Assert.Throws<InvalidDataException>(() => Read(example with
        {
            ExternalWeights = [example.ExternalWeights[0] with { Name = record.Name }]
        }));
        Assert.Throws<InvalidDataException>(() => Read(example with
        {
            Capture = example.Capture with
            {
                WeightConversions = [new(["active.weight"], [record.Name], ["Transpose"])]
            }
        }));
        Assert.Throws<InvalidDataException>(() => Read(example with
        {
            Parameters = [example.Parameters[0] with { Aliases = ["other"] }]
        }));
    }
}
