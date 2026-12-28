using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.MobileProvider;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Region = InfiniteGPU.Runtime.TensorRegion;

internal static class PortableRegionTests
{
    internal static void Run()
    {
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        float[] x = [1, 2, 3, 4], y = [2, 3, 4, 5];
        var spec = new TensorSpec(ScalarType.Float32, [2, 2]);
        var allowed = new HashSet<OperationKind>();
        Test(new TensorOperation(OperationKind.Identity), x);
        Test(new TensorOperation(OperationKind.Add), [3, 5, 7, 9], true);
        Test(new TensorOperation(OperationKind.Sub), [-1, -1, -1, -1], true);
        Test(new TensorOperation(OperationKind.Mul), [2, 6, 12, 20], true);
        Test(new TensorOperation(OperationKind.Div), [.5f, 2f/3, .75f, .8f], true);
        Test(new TensorOperation(OperationKind.Neg), [-1, -2, -3, -4]);
        Test(new TensorOperation(OperationKind.Abs), x);
        Test(new TensorOperation(OperationKind.Sin), Array.ConvertAll(x, MathF.Sin));
        Test(new TensorOperation(OperationKind.Exp), Array.ConvertAll(x, MathF.Exp));
        Test(new TensorOperation(OperationKind.Log), Array.ConvertAll(x, MathF.Log));
        Test(new TensorOperation(OperationKind.Sqrt), Array.ConvertAll(x, MathF.Sqrt));
        Test(new TensorOperation(OperationKind.Relu), x);
        Test(new TensorOperation(OperationKind.Sigmoid), Array.ConvertAll(x, v => 1 / (1 + MathF.Exp(-v))));
        Test(new TensorOperation(OperationKind.Tanh), Array.ConvertAll(x, MathF.Tanh));
        Test(new AxisOperation(OperationKind.Softmax, -1), [.26894143f, .7310586f, .26894143f, .7310586f]);
        Test(new Transpose([1, 0]), [1, 3, 2, 4]);
        Test(new TensorOperation(OperationKind.MatMul), [10, 13, 22, 29], true);
        Test(new Reduction(OperationKind.ReduceSum, [1], false), [3, 7]);
        Test(new Reduction(OperationKind.ReduceMean, [0], true), [2, 3]);
        Test(new Reduction(OperationKind.ReduceSum, [], false), [10]);

        var input = new Region([spec], [new(new TensorOperation(OperationKind.Relu), [0])], [1], 256);
        ExpectRefusal(RegionModel.Compile(input, default)); // Bare ONNX is not a portable program.
        var graph = Onnx.ModelProto.Parser.ParseFrom(PortableRegionGraph.Compile(input, default));
        string domain = graph.Graph.Node[0].Domain;
        graph.Graph.Node[0].Domain = "custom";
        ExpectRefusal(graph.ToByteArray());
        graph.Graph.Node[0].Domain = domain;
        graph.Graph.Output[0].Type.TensorType.Shape.Dim[0].DimValue++;
        ExpectRefusal(graph.ToByteArray());
        graph.Graph.Output[0].Type.TensorType.Shape.Dim[0].DimValue--;
        graph.Graph.Initializer.Add(new Onnx.TensorProto { Name = "external", DataLocation = Onnx.TensorProto.Types.DataLocation.External });
        ExpectRefusal(graph.ToByteArray());
        Test(new AxisOperation(OperationKind.LogSoftmax, -1), [-1.3132617f, -.3132617f, -1.3132617f, -.3132617f]);
        CheckPredicates(runtime, allowed);
        CheckMatrixLimits(runtime);
        Console.WriteLine($"PASS {allowed.Count} portable operations plus end-to-end convolution, canonical graph checks.");

        static byte[] Raw(float[] data) => MemoryMarshal.AsBytes(data.AsSpan()).ToArray();

        void Test(PortableOperation operation, float[] expected, bool binary = false)
        {
            var region = binary
                ? new Region([spec, spec], [new(operation, [0, 1])], [2], 256)
                : new Region([spec], [new(operation, [0])], [1], 256);
            var model = PortableRegionGraph.Compile(region, default);
            if (PortableRegionGraph.Describe(region, model, default).PortableProfile != WorkerEngineProfileDto.PortableRegionProfile)
                throw new Exception("Missing profile for " + operation.Kind);
            var verified = PortableRegionGraph.Read(model, default);
            var result = runtime.Execute(verified, binary ? [Raw(x), Raw(y)] : [Raw(x)], new(Processor.Cpu, false), default);
            var actual = MemoryMarshal.Cast<byte, float>(result.Tensors.Single().AsSpan());
            if (actual.Length != expected.Length) throw new Exception("Unexpected length for " + operation.Kind);
            for (int i = 0; i < expected.Length; i++)
                if (!float.IsFinite(actual[i]) || Math.Abs(actual[i] - expected[i]) > 1e-5f)
                    throw new Exception("Wrong result for " + operation.Kind);
            allowed.Add(operation.Kind);
        }
    }

    private static void CheckPredicates(RegionRuntime runtime, HashSet<OperationKind> allowed)
    {
        var input = new TensorSpec(ScalarType.Float32, [3]);
        var scalar = new TensorSpec(ScalarType.Float32, []);
        byte[] left = MemoryMarshal.AsBytes(new float[] { 0, 1, 2 }.AsSpan()).ToArray();
        byte[] right = BitConverter.GetBytes(1f);
        foreach (var (kind, expected) in new (OperationKind Kind, byte[] Expected)[]
        {
            (OperationKind.Equal, [0, 1, 0]), (OperationKind.Greater, [0, 0, 1]),
            (OperationKind.GreaterOrEqual, [0, 1, 1]), (OperationKind.Less, [1, 0, 0]),
            (OperationKind.LessOrEqual, [1, 1, 0])
        })
        {
            var graph = new Region([input, scalar], [new(new TensorOperation(kind), [0, 1])], [2], 64);
            byte[] model = PortableRegionGraph.Compile(graph, default);
            if (PortableRegionGraph.Describe(graph, model, default) is not
                { Float32Only: false, PortableProfile: WorkerEngineProfileDto.PortableRegionProfile })
                throw new Exception("Invalid predicate advertisement.");
            var parsed = PortableRegionGraph.Read(model, default);
            var result = runtime.Execute(parsed, [left, right], new(Processor.Cpu, false), default);
            if (!result.Tensors.Single().AsSpan().SequenceEqual(expected))
                throw new Exception("Unexpected predicate result for " + kind);
            var output = parsed.Values[2];
            PhoneKernel.Validate(expected, output, default);
            Reject([0, 1, 2]);
            Reject([0, 1, 255]);
            Reject([1]);
            var invalid = Onnx.ModelProto.Parser.ParseFrom(model);
            invalid.Graph.Output[0].Type.TensorType.ElemType = (int)ScalarType.Float32;
            ExpectRefusal(invalid.ToByteArray());
            invalid = Onnx.ModelProto.Parser.ParseFrom(model);
            invalid.Graph.Input[0].Type.TensorType.ElemType = (int)ScalarType.Bool;
            ExpectRefusal(invalid.ToByteArray());
            allowed.Add(kind);

            void Reject(byte[] invalidResult)
            {
                try { PhoneKernel.Validate(invalidResult, output, default); }
                catch (InvalidDataException) { return; }
                throw new Exception("Invalid Boolean result accepted.");
            }
        }
        var internalDecision = new Region([input, scalar],
        [
            new(new TensorOperation(OperationKind.Greater), [0, 1]),
            new(new TensorOperation(OperationKind.Where), [2, 0, 1])
        ], [2, 3], 64);
        var bytes = PortableRegionGraph.Compile(internalDecision, default);
        var decision = PortableRegionGraph.Read(bytes, default);
        var selected = runtime.Execute(decision, [left, right], new(Processor.Cpu, false), default);
        if (selected.Tensors is not [[0, 0, 1], { Length: 12 }] ||
            !MemoryMarshal.Cast<byte, float>(selected.Tensors[1]).SequenceEqual([1f, 1f, 2f]))
            throw new Exception("Wrong typed predicate or selected values.");
        allowed.Add(OperationKind.Where);
    }

    private static void CheckMatrixLimits(RegionRuntime runtime)
    {
        int calibration = MatrixCalibration.Dimension;
        int tile = 0;
        while (2L * (tile + 8) * (tile + 8) * (tile + 8) <= WorkerEngineProfileDto.PortableOperations) tile += 8;
        bool eligible = false;
        foreach (int n in new[] { tile, tile + 8, calibration }.Distinct())
        foreach (bool repeated in new[] { true, false })
        {
            var value = new TensorSpec(ScalarType.Float32, [n, n]);
            int count = repeated ? 1 : 2;
            var region = new Region(repeated ? [value] : [value, value],
                [new(new TensorOperation(OperationKind.MatMul), [0, count - 1])], [count], 4 << 20);
            if (2L * n * n * n > WorkerEngineProfileDto.PortableOperations)
            {
                try { PortableRegionGraph.Compile(region, default); }
                catch (InvalidDataException) { continue; }
                throw new Exception("Oversized mobile matrix compiled.");
            }
            var bytes = PortableRegionGraph.Compile(region, default);
            var workload = PortableRegionGraph.Describe(region, bytes, default);
            if (workload.Operations != 2L * n * n * n || workload.TensorBytes != (count + 1L) * n * n * sizeof(float))
                throw new Exception("Invalid mobile matrix workload.");
            if (workload.PortableProfile != WorkerEngineProfileDto.PortableRegionProfile)
                throw new Exception("Valid mobile matrix was not offered.");
            var parsed = PortableRegionGraph.Read(bytes, default);
            PhoneKernel.RequireBudget(parsed, 512L << 20, 256L << 20, workload.TensorBytes, bytes.Length);
            if (n != calibration) continue;
            byte[] data = new byte[n * n * sizeof(float)];
            MemoryMarshal.Cast<byte, float>(data).Fill(0.125f);
            var result = runtime.Execute(parsed, repeated ? [data] : [data, data], new(Processor.Cpu, false), default);
            if (MemoryMarshal.Cast<byte, float>(result.Tensors.Single()).ContainsAnyExcept(n / 64f))
                throw new Exception("Mobile calibration matrix result mismatch.");
            eligible = true;
        }
        if (!eligible || tile != 400) throw new Exception("Unexpected portable matrix work limit.");
        Console.WriteLine($"PASS mobile MatMul {calibration}³ repeated and independent inputs, {tile}³ fits, {tile + 8}³ refused.");
    }

    private static void ExpectRefusal(byte[] bytes)
    {
        try { PortableRegionGraph.Read(bytes, default); }
        catch (InvalidDataException) { return; }
        throw new Exception("Unexpected model accepted.");
    }
}
