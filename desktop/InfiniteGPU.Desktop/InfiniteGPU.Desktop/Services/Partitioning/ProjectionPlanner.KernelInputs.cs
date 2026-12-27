using System;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class ProjectionPlanner
{
    private string[]? KernelInputs(HeadFragments writer, NodeProto source, NodeProto local, HeadColumns?[] projections,
        HeadKernel kernel, KernelBand band, string domain)
    {
        bool Has(int i) => i < source.Input.Count && source.Input[i].Length != 0;
        int keyHeads = kernel.RepeatKeys ? band.Query.Count : band.Key.Count;
        var shape = kernel.Layout;
        var initial = kernel.InitialCache ? new string[2] : null;
        int keyWidth = (int)shape.KeyWidth, valueWidth = (int)shape.ValueWidth;
        for (int i = 0; i < 3; ++i)
        {
            if (!Has(i)) continue;
            string name = source.Input[i];
            int rank = graph[name].Layout.Dimensions.Length;
            var heads = i == 0 ? band.Query : band.Key;
            int width = i == 2 ? valueWidth : keyWidth;
            if (rank == 5)
            {
                string packed = writer.Select(name, 2, heads.First, heads.Count);
                while (local.Input.Count < 3) local.Input.Add("");
                for (int slot = i; slot < 3; slot++)
                {
                    local.Input[slot] = Unpack(writer, packed, slot - i, domain);
                    writer.DescribeOperand(name, local.Input[slot], 3, heads.Count, width);
                }
                break;
            }
            int unit = rank == 3 ? width : 1;
            var input = projections[i] is { } projection
                ? writer.Project(projection, heads.First, heads.Count)
                : writer.Select(name, rank == 3 ? 2 : 1, checked(heads.First * unit), checked(heads.Count * unit));
            if (i > 0 && initial != null)
            {
                string? previous = Has(kernel.Past + i - 1)
                    ? writer.Select(source.Input[kernel.Past + i - 1], 1, heads.First, heads.Count) : null;
                initial[i - 1] = BeginCache(writer, domain, previous, input, rank, heads.Count, width);
            }
            local.Input[i] = i == 0 ? input : Repeat(input, rank, width);
            writer.DescribeOperand(name, local.Input[i], rank, i == 0 ? heads.Count : keyHeads, width);
        }

        if (kernel.Microsoft && Has(3) && band.Query.Count != shape.Heads)
        {
            // The input bias is [all Q, all K, all V], not an interleaved per-head array.
            string name = source.Input[3];
            int block = checked((int)shape.Heads * keyWidth);
            int offset = band.Query.First * keyWidth, length = band.Query.Count * keyWidth;
            string q = writer.Select(name, 0, offset, length);
            string k = writer.Select(name, 0, block + offset, length);
            string v = writer.Select(name, 0, block * 2 + band.Query.First * valueWidth, band.Query.Count * valueWidth);
            local.Input[3] = Next();
            Assemble(writer.Branches, [q, k, v], local.Input[3], domain, 0);
        }
        if (Has(kernel.Mask))
            local.Input[kernel.Mask] = writer.Head(source.Input[kernel.Mask], band.Query.First, band.Query.Count);
        for (int i = kernel.Past; i < kernel.Past + 2; ++i)
        {
            if (!Has(i)) continue;
            if (initial != null)
            {
                local.Input[i] = "";
                continue;
            }
            string cache = writer.Select(source.Input[i], 1, band.Key.First, band.Key.Count);
            int width = i == kernel.Past ? keyWidth : valueWidth;
            local.Input[i] = Repeat(cache, 4, width);
            writer.DescribeOperand(source.Input[i], local.Input[i], 4, keyHeads, width);
        }
        return initial;

        string Repeat(string input, int rank, int width)
        {
            if (!kernel.RepeatKeys || band.Query.Count == band.Key.Count) return input;
            // Expand [key, 1] to [key, queries-per-key]. Keep all repeated
            // values within the rank and release them before returning the cache.
            var grouped = rank == 3 ? writer.Reshape(input, 0, 0, band.Key.Count, 1, width) :
                writer.Shape("Unsqueeze", input, 2);
            int copies = band.Query.Count / band.Key.Count;
            var expanded = rank == 3 ? writer.Shape("Expand", grouped, 1, 1, 1, copies, 1) :
                writer.Shape("Expand", grouped, 1, 1, copies, 1, 1);
            return rank == 3 ? writer.Reshape(expanded, 0, 0, -1) :
                writer.Reshape(expanded, 0, band.Query.Count, -1, width);
        }
    }

    // ORT treats a zero-byte tensor produced by a node as an absent past pointer.
    // With no history, the current keys and values already are the complete cache.
    private string BeginCache(HeadFragments writer, string domain, string? empty, string current,
        int rank, int heads, int width)
    {
        if (rank == 3)
        {
            string grouped = writer.Reshape(current, 0, 0, heads, width);
            current = Next();
            writer.Branches.Node.Add(new NodeProto { OpType = "Transpose", Domain = domain,
                Input = { grouped }, Output = { current },
                Attribute = { new AttributeProto { Type = AttributeProto.Types.AttributeType.Ints,
                    Name = "perm", Ints = { 0, 2, 1, 3 } } } });
        }
        string cache = Next();
        Assemble(writer.Branches, empty == null ? [current] : [empty, current], cache, domain, 2);
        return cache;
    }

    // Packed QKV and KV have no CPU kernel in ORT 1.23. Unpack only this
    // worker's [B,T,H,3|2,D] fragment, then use the ordinary fused kernel.
    private string Unpack(HeadFragments writer, string packed, int index, string domain)
    {
        var selector = new TensorProto { Name = Next(), DataType = 7, Int64Data = { index } };
        writer.Branches.Initializer.Add(selector);
        var gather = new NodeProto { OpType = "Gather", Domain = domain,
            Input = { packed, selector.Name }, Output = { Next() },
            Attribute = { new AttributeProto { Type = AttributeProto.Types.AttributeType.Int, Name = "axis", I = 3 } } };
        writer.Branches.Node.Add(gather);
        return writer.Reshape(gather.Output[0], 0, 0, -1);
    }
}
