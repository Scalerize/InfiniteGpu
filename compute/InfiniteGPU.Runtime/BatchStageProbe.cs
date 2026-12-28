using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class BatchStageProbe
{
    internal static IEnumerable<ProbeKind> Cases(OperationKind kind)
    {
        foreach (var action in Enum.GetValues<BatchFunction>())
        {
            var op = Create(action, 0);
            if (op.Kind != kind) continue;
            for (int port = 0; port < op.Ports; ++port)
                yield return new(kind, ScalarType.Float32) { BatchPhase = action, NormalizationPort = port };
        }
    }

    private static BatchStage Create(BatchFunction f, int port) => new(f, port,
        f is BatchFunction.Statistics or BatchFunction.Gather or BatchFunction.GatherWeighted ? 3f : 0f,
        f == BatchFunction.Gather ? 2 : 0);

    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        var op = Create(kind.BatchPhase!.Value, kind.NormalizationPort);
        TensorSpec x = new(ScalarType.Float32, [2,side,2]);
        TensorSpec vector = new(ScalarType.Float32, [side]);
        TensorSpec matrix = new(ScalarType.Float32, [2,side]);
        TensorSpec[] inputs = op.Function switch
        {
            BatchFunction.Apply => [x,vector,vector,vector,vector],
            BatchFunction.Gather => [x,matrix,matrix],
            BatchFunction.GatherWeighted => [x,matrix,matrix,new(ScalarType.Float32,[2])],
            BatchFunction.ReduceGradient => [x,x,vector,vector,vector],
            BatchFunction.ApplyGradient => [x,x,vector,vector,vector,vector,vector,new(ScalarType.Int32,[2])],
            _ => [x]
        };
        return new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Length)])], [inputs.Length], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(ProbeKind kind, int side, int seed)
    {
        static byte[] Raw(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        byte[] Vector(float value) => Raw([.. Enumerable.Repeat(value, side)]);
        float[] center = [.. Enumerable.Range(0, side).Select(i => (float)((i + seed % 7) % 9 - 4))];
        int Sign(int i) => (i & 1) == 0 ? -1 : 1;
        byte[] Rows(Func<int,float> f) => Raw([.. Enumerable.Range(0, 4 * side).Select(f)]);
        var input = Rows(i => center[i / 2 % side] + Sign(i));
        var dy = Rows(i => 2 + Sign(i));
        var mean = Raw(center);
        var inv = Vector(.5f);
        int p = kind.NormalizationPort;
        switch (kind.BatchPhase)
        {
            case BatchFunction.Statistics: return ([input], p == 0 ? mean : inv);
            case BatchFunction.Variance: return ([input], p == 0 ? mean : Vector(1));
            case BatchFunction.Apply: return ([input,Vector(2),Vector(-1),mean,inv], Rows(i => Sign(i) - 1));
            case BatchFunction.ReduceGradient: return ([dy,input,mean,inv,Vector(2)], Vector(p switch
                { 1 => 4, 2 => 2, _ => 8 }));
            case BatchFunction.ApplyGradient:
                var counts = MemoryMarshal.AsBytes(new int[] { 1,3 }.AsSpan()).ToArray();
                return ([dy,input,mean,inv,Vector(2),Vector(8),Vector(4),counts], Rows(i => Sign(i) * .75f));
            default:
                var means = Raw([.. center.Select(v => v - 1), .. center.Select(v => v + 1)]);
                var inverse = Raw([.. Enumerable.Repeat(.5f, 2 * side)]);
                if (kind.BatchPhase == BatchFunction.Gather)
                    return ([input,means,inverse], p == 0 ? mean : Vector(1 / MathF.Sqrt(5)));
                return ([input,means,inverse,Raw([1,3])],
                    p == 0 ? Raw([.. center.Select(v => v + .5f)]) : Vector(1 / MathF.Sqrt(4.75f)));
        }
    }
}
