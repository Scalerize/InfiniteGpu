using System.Globalization;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;
using Region = InfiniteGPU.Runtime.TensorRegion;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx;

/// <summary>Wire format for a contiguous group of built-in CPU kernels. This domain is never
/// passed to an ONNX provider or resolved as a shared library. Both ends reconstruct the same
/// typed operations. All inputs are external ports and every result has a statically checked size.</summary>
public static partial class RegionModel
{
    private const string CpuDomain = "com.scalerize.infinitegpu.cpu";
    private const string ComplexPort = "COMPLEX64_INTERLEAVED";
    private const int MaxCpuGraphBytes = 8 << 20;
    private const int MaxCpuPorts = 128;

    public static bool IsCpuProgram(ModelProto model) =>
        model.OpsetImport is [{ Version: 1, Domain: CpuDomain }];

    public static byte[] CompileCpu(Region region, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!region.RequiresManaged || region.InputCount > MaxCpuPorts || region.Outputs.Length > MaxCpuPorts)
            throw InvalidCpuProgram();
        region.ValidateReachability();
        var graph = new GraphProto { Name = region.Phase.ToString() };
        for (int i = 0; i < region.InputCount; ++i) graph.Input.Add(CpuPort(i, region.Values[i]));
        foreach (int id in region.Outputs) graph.Output.Add(CpuPort(id, region.Values[id]));
        for (int i = 0; i < region.Steps.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            var step = region.Steps[i];
            var (opcode, fields) = EncodeCpu(step.Operation);
            var node = new NodeProto { Domain = CpuDomain, OpType = opcode, Name = $"step_{i}" };
            foreach (int input in step.Inputs) node.Input.Add(Name(input));
            node.Output.Add(Name(region.InputCount + i));
            if (fields.Length != 0) node.Attribute.Add(Vector("parameters", fields));
            graph.Node.Add(node);
        }
        var model = new ModelProto
        {
            IrVersion = 9, OpsetImport = { new OperatorSetIdProto { Domain = CpuDomain, Version = 1 } }, Graph = graph
        };
        if (model.CalculateSize() > MaxCpuGraphBytes) throw InvalidCpuProgram();
        return model.ToByteArray();
    }

    /// <summary>Call after the normal ONNX envelope checks, inside the inference worker.
    /// No opaque object deserialization or caller-defined types are used.</summary>
    public static Region ReadCpu(ModelProto model, ReadOnlySpan<byte> original, long memoryBytes,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (original.Length is < 1 or > MaxCpuGraphBytes || memoryBytes <= 0 ||
            !IsCpuProgram(model) || model.IrVersion != 9 || model.Graph is not { } graph ||
            !Region.ValidSize(graph.Input.Count, graph.Node.Count, graph.Output.Count) ||
            graph.Input.Count > MaxCpuPorts || graph.Output.Count > MaxCpuPorts ||
            graph.Initializer.Count != 0 || graph.SparseInitializer.Count != 0 ||
            !Enum.TryParse<RegionPhase>(graph.Name, out var phase) || !Enum.IsDefined(phase))
            throw InvalidCpuProgram();
        var inputs = new TensorSpec[graph.Input.Count];
        for (int i = 0; i < inputs.Length; ++i)
        {
            var port = graph.Input[i];
            if (port.Name != Name(i) || port.Type?.TensorType is not { Shape: { } shape } tensor ||
                shape.Dim.Count > 16 || shape.Dim.Any(d => d.DimValue <= 0)) throw InvalidCpuProgram();
            long[] dims = shape.Dim.Select(d => d.DimValue).ToArray();
            inputs[i] = port.Type.Denotation switch
            {
                ComplexPort when tensor.ElemType == (int)ScalarType.Float32 && dims is [.., 2] =>
                    new TensorSpec(ScalarType.Complex64, dims.AsSpan(0, dims.Length - 1)),
                "FLOAT64_LE" when tensor.ElemType == (int)ScalarType.UInt8 && dims is [.., 8] && dims.Length <= 9 =>
                    new TensorSpec(ScalarType.Float64, dims.AsSpan(0, dims.Length - 1)),
                "E4M3FN" when tensor.ElemType == (int)ScalarType.UInt8 && dims.Length <= 8 =>
                    new TensorSpec(ScalarType.Float8E4M3FN, dims),
                "FP16_LE" or "BF16_LE" when tensor.ElemType == (int)ScalarType.UInt8 && dims is [.., 2] && dims.Length <= 9 =>
                    new TensorSpec(port.Type.Denotation == "FP16_LE" ? ScalarType.Float16 : ScalarType.BFloat16,
                        dims.AsSpan(0, dims.Length - 1)),
                "" when (ScalarType)tensor.ElemType is not (ScalarType.Complex64 or ScalarType.Float64 or
                    ScalarType.Float16 or ScalarType.BFloat16 or ScalarType.Float8E4M3FN or ScalarType.Int16) =>
                    new TensorSpec((ScalarType)tensor.ElemType, dims),
                var label when tensor.ElemType == (int)ScalarType.UInt8 && dims is [var length] =>
                    ReadAffinePort(label, length),
                _ => throw InvalidCpuProgram()
            };
        }
        var steps = new RegionStep[graph.Node.Count];
        int connections = 0;
        for (int i = 0; i < steps.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            var node = graph.Node[i];
            int slot = inputs.Length + i;
            if (node.Domain != CpuDomain || node.OpType.Length is < 1 or > 96 ||
                node.Output.Count != 1 || node.Output[0] != Name(slot) || node.Input.Count < 1 ||
                node.Input.Count > Region.MaximumInputs || (connections += node.Input.Count) > 65536)
                throw InvalidCpuProgram();
            long[] fields = node.Attribute switch
            {
                [] => [],
                [{ Name: "parameters", Type: AttributeKind.Ints, Ints.Count: > 0 and <= 128 } attr] => [.. attr.Ints],
                _ => throw InvalidCpuProgram()
            };
            var operation = DecodeCpu(node.OpType, fields);
            if (!operation.Accepts(node.Input.Count)) throw InvalidCpuProgram();
            steps[i] = new(operation, [.. node.Input.Select(name => Slot(name, slot))]);
        }
        var outputs = graph.Output.Select(port => Slot(port.Name, inputs.Length + steps.Length)).ToArray();
        if (outputs.Any(i => i < inputs.Length)) throw InvalidCpuProgram();
        var region = new Region(inputs, steps, outputs, memoryBytes, token) { Phase = phase };
        // Require byte-for-byte canonical encoding, including every port, dimension and attribute.
        if (!original.SequenceEqual(CompileCpu(region, token))) throw InvalidCpuProgram();
        return region;

        static int Slot(string name, int maximum)
        {
            if (name.Length is < 2 or > 8 || name[0] != 't' ||
                !int.TryParse(name.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int id) ||
                (uint)id >= (uint)maximum) throw InvalidCpuProgram();
            return id;
        }
    }

    private static ValueInfoProto CpuPort(int id, TensorSpec value)
    {
        var physical = value.PhysicalPort();
        if (physical.Dimensions.Length > 16) throw InvalidCpuProgram();
        var port = Port(id, physical);
        if (value.Type == ScalarType.Complex64) port.Type.Denotation = ComplexPort;
        if (value.Type == ScalarType.Float64) port.Type.Denotation = "FLOAT64_LE";
        if (value.Type == ScalarType.Float16) port.Type.Denotation = "FP16_LE";
        if (value.Type == ScalarType.BFloat16) port.Type.Denotation = "BF16_LE";
        if (value.Type == ScalarType.Float8E4M3FN) port.Type.Denotation = "E4M3FN";
        if (value.Type == ScalarType.Int16) port.Type.Denotation = "CUTLASS_I16_LE";
        if (value.IsAffineQuantized) port.Type.Denotation = AffinePort(value);
        return port;
    }

    private static InvalidDataException InvalidCpuProgram() => new("Invalid built-in CPU region.");
}
