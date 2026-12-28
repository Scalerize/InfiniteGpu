using Google.Protobuf;
using InfiniteGPU.Runtime;
using Onnx;
using Limits = InfiniteGPU.Contracts.Models.RegionProgramLimits;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    // One deterministic envelope for desktop and Android. The common operations survive
    // ONNX lowering even when one source operation expands into several native nodes.
    private const string ProgramDomain = "com.scalerize.infinitegpu.region";
    private const long ProgramVersion = 3;

    public static bool HasProgram(ModelProto model) =>
        model.OpsetImport is [{ Version: ProgramVersion, Domain: ProgramDomain }];

    public static byte[] CompileProgram(Region region, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ValidateProgram(region);
        return EncodeProgram(region, token);
    }

    private static byte[] EncodeProgram(Region region, CancellationToken token)
    {
        if (region.RequiresManaged)
        {
            byte[] managed = CompileCpu(region, token);
            return managed.Length <= Limits.GraphBytes ? managed : throw InvalidProgram();
        }
        // Send the typed operations once. In particular, do not send materialized index tables,
        // spatial filters or other constants that the receiving engine can construct locally.
        byte[] program = RegionEncoding.Encode(region, Limits.Steps, Limits.Ports, token);
        var graph = new GraphProto { Name = region.Phase.ToString() };
        var body = new NodeProto { Domain = ProgramDomain, OpType = "Region", Name = "program" };
        for (int i = 0; i < region.InputCount; i++)
        {
            graph.Input.Add(CpuPort(i, region.Values[i]));
            body.Input.Add(Name(i));
        }
        foreach (int i in region.Outputs)
        {
            graph.Output.Add(CpuPort(i, region.Values[i]));
            body.Output.Add(Name(i));
        }
        body.Attribute.Add(new AttributeProto
        {
            Name = "operations", Type = AttributeProto.Types.AttributeType.String,
            S = Google.Protobuf.UnsafeByteOperations.UnsafeWrap(program)
        });
        graph.Node.Add(body);
        var model = new ModelProto
        {
            IrVersion = 9, Graph = graph,
            OpsetImport = { new OperatorSetIdProto { Domain = ProgramDomain, Version = ProgramVersion } }
        };
        if (model.CalculateSize() > Limits.GraphBytes) throw InvalidProgram();
        return model.ToByteArray();
    }

    /// <summary>Reconstruct the original typed steps without trusting a node, slot or shape
    /// claimed by the transport. The native graph is always rebuilt from this program.</summary>
    public static Region ReadProgram(ModelProto model, ReadOnlySpan<byte> original, long memoryBytes,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (original.Length is < 1 or > Limits.GraphBytes || memoryBytes < 1) throw InvalidProgram();
        long budget = Math.Min(memoryBytes, Limits.TensorBytes);
        try
        {
            if (IsCpuProgram(model))
            {
                if (model.Graph == null || model.Graph.Node.Count > Limits.Steps) throw InvalidProgram();
                var managed = ReadCpu(model, original, budget, token);
                ValidateProgram(managed);
                return managed;
            }

            if (!HasProgram(model) || model.Graph?.Node is not
                [{ Domain: ProgramDomain, OpType: "Region", Attribute: [{ Name: "operations", S: var payload }] }] ||
                payload.Length is 0 or > RegionEncoding.MaximumBytes) throw InvalidProgram();
            var region = RegionEncoding.Decode(payload.ToByteArray(), Limits.Steps, Limits.Ports, budget, token);
            if (region.RequiresManaged) throw InvalidProgram();
            ValidateProgram(region);
            if (!original.SequenceEqual(EncodeProgram(region, token))) throw InvalidProgram();
            return region;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or FormatException or
            OverflowException or NotSupportedException or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("Malformed common region program.", ex);
        }
    }

    private static void ValidateProgram(Region region)
    {
        if (region.InputCount > Limits.Ports || region.Outputs.Length > Limits.Ports ||
            region.Values.Any(x => x.Dimensions.Length > Limits.Rank) ||
            !Limits.Fits(RegionWork.Estimate(region), region.TensorBytes, region.Steps.Length))
            throw InvalidProgram();
    }

    private static InvalidDataException InvalidProgram() => new("Unsupported common region program.");
}
