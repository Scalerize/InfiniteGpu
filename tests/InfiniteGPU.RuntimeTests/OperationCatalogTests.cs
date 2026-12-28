using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class OperationCatalogTests
{
    [Fact]
    public void EveryPinnedSignatureRoundTripsWithItsOverloadAttributesAndEffects()
    {
        var catalog = OperationCatalog.Standard;
        var seen = new HashSet<OperationSignature>();
        var updates = new List<string>();
        int aten = 0, onnx = 0;
        foreach (var contract in catalog.Enumerate())
        {
            Assert.True(seen.Add(contract.Id), contract.Id.ToString());
            if (contract.Schema is not { } schema) continue;
            if (schema.Domain == "aten")
            {
                aten++;
                string suffix = schema.Overload.Length == 0 ? "default" : schema.Overload;
                Assert.Same(contract, catalog.Aten(LibrarySchemas.Standard.TorchVersion, $"aten.{schema.Name}.{suffix}"));
                if (schema.WritesState)
                {
                    Assert.True(contract.Effects.HasFlag(OperatorEffects.State));
                    if (AtenOperations.Kind(schema) is { } mapped)
                    {
                        if (AtenOperations.PrivateUpdateKind(schema) is { } update)
                        {
                            Assert.Equal(mapped, update);
                            Assert.Null(AtenOperations.FunctionalEquivalent(schema));
                            CheckPrivateUpdate(schema, update);
                            updates.Add(schema.Name);
                        }
                        else
                        {
                            var functional = Assert.IsType<LibrarySchema>(AtenOperations.FunctionalEquivalent(schema));
                            Assert.False(functional.WritesState);
                            if (mapped == OperationKind.NumericMask)
                            {
                                // A floating destination stores 0/1 instead of the predicate's bool.
                                var predicate = Assert.IsType<OperationKind>(AtenOperations.Kind(functional));
                                Assert.Equal(OperationNames.Torch(functional.Name), predicate);
                                Assert.Equal(predicate, new NumericMask(predicate).Predicate);
                            }
                            else Assert.Equal(mapped, AtenOperations.Kind(functional));
                        }
                        Assert.True(contract.HasAliases);
                        Assert.Equal(PartitionRule.Whole, contract.Partition);
                    }
                }
            }
            else
            {
                onnx++;
                Assert.Same(contract, catalog.Onnx(new(contract.Id.Domain, schema.Name, schema.Since!.Value)));
                if (schema.Deprecated) Assert.Null(OnnxOperations.Kind(schema));
            }
        }
        Assert.Equal(3835, aten);
        Assert.Equal(635, onnx);
        Assert.Equal(new[]
        {
            "_fill_mem_eff_dropout_mask_", "_sobol_engine_ff_", "_sobol_engine_initialize_state_", "_sobol_engine_scramble_"
        }, updates.Order(StringComparer.Ordinal));
    }

    private static void CheckPrivateUpdate(LibrarySchema schema, OperationKind kind)
    {
        TensorSpec directions = new(ScalarType.Int64, [2, SobolSequence.Precision]);
        var dimension = new AtenInteger("dimension", 2);
        TensorSpec[] inputs;
        AtenArguments args;
        SobolStep? expected;
        switch (schema.Name)
        {
            case "_fill_mem_eff_dropout_mask_":
                inputs = [new(ScalarType.Float32, [1, 1, 1, 4])];
                args = new(new AtenNumber("dropout_p", .5), new AtenInteger("seed", 0), new AtenInteger("offset", 0));
                expected = null;
                break;
            case "_sobol_engine_initialize_state_":
                inputs = [directions];
                args = new(dimension);
                expected = SobolStep.Initialize;
                break;
            case "_sobol_engine_scramble_":
                inputs = [directions, new(ScalarType.Int64, [2, SobolSequence.Precision, SobolSequence.Precision])];
                args = new(dimension);
                expected = SobolStep.Scramble;
                break;
            case "_sobol_engine_ff_":
                inputs = [new(ScalarType.Int64, [2]), directions];
                args = new(dimension, new AtenInteger("n", 2), new AtenInteger("num_generated", 0));
                expected = SobolStep.Advance;
                break;
            default:
                throw new InvalidDataException(schema.Signature);
        }

        var bound = AtenOperations.BindPrivateUpdate(schema, inputs, args, 0);
        Assert.Equal(kind, bound.Operation.Kind);
        Assert.True(bound.Result.Matches(inputs[0]));
        Assert.Equal(Enumerable.Range(0, inputs.Length), bound.Operands);
        Assert.Empty(bound.Constants);
        if (expected is { } step) Assert.Equal(step, Assert.IsType<SobolSequence>(bound.Operation).Step);
        else Assert.IsType<CounterRandom>(bound.Operation);
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindPrivateUpdate(schema, inputs, args, 1));
        Assert.Null(AtenOperations.PrivateUpdateKind(schema with { }));
        Assert.Null(AtenOperations.PrivateUpdateKind(schema with { Inputs = [schema.Inputs[0] with { Alias = null }] }));

        var source = inputs.Select(x => new FxTensor(FxTensor.ResultType(x),
            x.Dimensions.Select(n => checked((int)n)).ToArray(), new byte[x.Bytes])).ToArray();
        int next = source.Length;
        FxStep Write(int slot) => new(FxOp.Aten, slot,
            Call: new(schema.Name, "", [slot, .. bound.Operands.Skip(1)], args));
        static FxStep Clone(int slot) => new(FxOp.Aten, slot, Call: new("clone", "", [slot], new()));
        void Reject(FxStep[] steps, int[] outputs)
        {
            var graph = new FxRegion(2, next, steps, outputs);
            var rejection = Record.Exception(() => FxBinding.ForExecution(graph, source, 1 << 20, false, default));
            Assert.True(rejection is InvalidDataException or NotSupportedException);
        }

        Reject([Write(0), Clone(next)], [next + 1]);                            // External write.
        Reject([Clone(0), Write(next)], [next + 1]);                            // State escapes.
        Reject([Clone(0), Write(next), Clone(next + 1)], [next, next + 2]);    // Observable alias.
    }

    [Fact]
    public void SourceRevisionAndOverloadRemainPartOfTheIdentity()
    {
        var catalog = OperationCatalog.Standard;
        var torch = LibrarySchemas.Standard.TorchVersion;
        var add = catalog.Aten(torch, "aten.add.Tensor")!;
        var output = catalog.Aten(torch, "aten.add.out")!;
        Assert.NotEqual(add.Id, output.Id);
        Assert.True(output.Effects.HasFlag(OperatorEffects.State));
        Assert.Null(catalog.Aten("0.0.0", "aten.add.Tensor"));
        Assert.Null(catalog.Aten(torch, "aten.add.nonexistent"));
        Assert.Same(catalog.Onnx(new("", "Add", 17)), catalog.Onnx(new("ai.onnx", "Add", 17)));
        Assert.NotEqual(catalog.Onnx(new("", "Add", 1))!.Id, catalog.Onnx(new("", "Add", 17))!.Id);
        Assert.Equal(add.Candidate, catalog.Onnx(new("", "Add", 17))!.Candidate);
        Assert.Equal(OperationKind.Add, add.Candidate);
    }

    [Fact]
    public void PlatformExtensionsAreIsolatedAndCannotReplaceStandardSemantics()
    {
        var local = new OperationCatalog([new(new("test.device", "Add", 3), PartitionRule.Whole)]);
        Assert.Null(local.Onnx(new("test.device", "Add", 2)));
        var extension = local.Onnx(new("test.device", "Add", 4))!;
        Assert.True(extension.IsExtension);
        Assert.Null(extension.Candidate);
        Assert.Null(OperationCatalog.Standard.Onnx(new("test.device", "Add", 4)));
        Assert.True(local.Onnx(new("com.microsoft", "MatMulNBits", 1))!.IsExtension);
        foreach (var domain in new[] { "", "ai.onnx", "ai.onnx.ml", "aten" })
            Assert.Throws<ArgumentException>(() => new OperationCatalog([new(new(domain, "Add", 1), PartitionRule.Whole)]));
    }
}
