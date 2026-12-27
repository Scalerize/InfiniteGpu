using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

internal sealed partial class AdapterSet
{
    // Only gradient buffers for the current update cross this boundary. The mapping is derived
    // locally from the pinned layer and tile number. No parameter name or offset is supplied by a peer.
    internal float[] ExchangeGradient(TransformerShape local, TensorTraining.Tile tile, float[]? incoming)
    {
        if (incoming != null && (incoming.Length != tile.Elements || incoming.Any(v => !float.IsFinite(v))))
            throw new InvalidDataException("Invalid reduced adapter gradient.");
        var payload = incoming ?? GC.AllocateUninitializedArray<float>(tile.Elements);
        int offset = 0;
        var (q, v) = AdapterLayout.Layer(_canonical ?? local, tile.Layer);
        using var disabled = no_grad();
        Transfer(q, false, tile.Layout.FirstA.Width);
        Transfer(v, false, tile.Layout.SecondA.Width);
        Transfer(q, true, tile.Layout.FirstB.Width);
        Transfer(v, true, tile.Layout.SecondB.Width);
        if (offset != payload.Length) throw new InvalidDataException("Incomplete adapter gradient.");
        return payload;

        void Transfer(AdapterTarget target, bool output, int width)
        {
            using var scope = NewDisposeScope();
            var parameter = _parameters[target.CheckpointPrefix + (output ? "lora_B.weight" : "lora_A.weight")];
            var gradient = parameter.grad ?? throw new InvalidOperationException("Missing adapter gradient.");
            var rows = output ? gradient.transpose(0, 1) : gradient;
            if (rows.size(0) != rank || rows.size(1) != width || rows.dtype != ScalarType.Float32)
                throw new InvalidDataException("Unexpected adapter gradient shape.");
            var section = rows.narrow(0, tile.Start, tile.Rows);
            var buffer = payload.AsSpan(offset, checked(width * tile.Rows));
            if (incoming == null)
            {
                var cpu = section.is_cpu() ? section.contiguous() : section.cpu().contiguous();
                MemoryMarshal.Cast<byte, float>(cpu.bytes).CopyTo(buffer);
            }
            else
            {
                var cpu = section.is_cpu() && section.is_contiguous()
                    ? section : empty(tile.Rows, width, ScalarType.Float32, CPU);
                buffer.CopyTo(MemoryMarshal.Cast<byte, float>(cpu.bytes));
                if (!ReferenceEquals(section, cpu)) section.copy_(cpu);
            }
            offset += buffer.Length;
        }
    }
}
