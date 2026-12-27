using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    /// <summary>Use the same bounded state-dictionary and array readers on the client and the compiler.
    /// No framework deserializer, Python object, HDF5 plugin or file path is supplied by the model.</summary>
    private async Task<CaptureStorage> ReadCaptureStorageAsync(Uri address, PipelineFile file, string key,
        HubReadPolicy policy, long metadata, CancellationToken ct, Stream? local = null, GgufHeader? directory = null)
    {
        if (metadata < 0 || metadata >= policy.MaxMetadataBytes || file.Bytes <= 0 ||
            !CaptureWeight(file.Remote) || file.Remote.EndsWith(".safetensors", StringComparison.Ordinal) ||
            local != null && (!local.CanSeek || local.Length != file.Bytes || file.CheckpointHeader != null))
            throw new InvalidDataException("Invalid checkpoint source or metadata limit.");
        var reader = policy with { MaxMetadataBytes = policy.MaxMetadataBytes - (int)metadata, LegacyProbeBytes = 0 };
        WeightSlice[] weights;
        GraphStorage? storage = null;
        long cost;
        if (GgufWeight(file.Remote))
        {
            var header = directory ?? (local == null ? await GgufDirectoryAsync(address, file.Bytes, reader, false, ct)
                : await GgufHeader.ReadAsync(file.Bytes, Math.Min(reader.MaxHeaderBytes, reader.MaxMetadataBytes),
                    false, (offset, data, token) => ReadLocalAsync(local, offset, data, token).AsTask(), ct));
            var part = GgufVolumeName.Parse(Path.GetFileName(file.Remote));
            int count = header.Number("split.tensors.count", part.Count == 1 ? header.Tensors.Count : -1);
            if (header.Number("split.no", 0) != part.Part || header.Number("split.count", 1) != part.Count ||
                count < header.Tensors.Count || part.Count == 1 && count != header.Tensors.Count)
                throw GgufHeader.Invalid();
            cost = header.DataOffset;
            storage = GraphStorage.Gguf(header, key, out weights);
        }
        else if (IsConverted(file.Remote))
        {
            string canonical = file.Remote.EndsWith(Keras.Extension, StringComparison.Ordinal) ? Keras.File : Flax.File;
            (weights, cost) = await ReadConvertedAsync(address, file with { Name = canonical }, reader, ct, local: local);
        }
        else
        {
            const string name = "pytorch_model.bin";
            var archive = local == null
                ? (await TorchIndexAsync(address, file with { Name = name }, reader, 1, 0, ct)).Index
                : await TorchCheckpoint.DescribeAsync(name, file.Bytes, Math.Min(reader.MaxHeaderBytes, reader.MaxMetadataBytes),
                    (offset, data, token) => ReadLocalAsync(local, offset, data, token).AsTask(), ct, new(1, null, 0));
            weights = archive.Weights;
            cost = archive.MetadataBytes;
        }
        if (cost > reader.MaxMetadataBytes) throw TensorSource.Invalid();
        for (int i = 0; i < weights.Length; ++i)
            weights[i] = weights[i] with { File = key };
        return new CaptureStorage(weights, file.Bytes, cost, Math.Min(policy.MaxHeaderBytes, policy.MaxMetadataBytes), storage);
    }

    private static ValueTask ReadLocalAsync(Stream source, long offset, Memory<byte> data, CancellationToken ct)
    {
        if (offset < 0 || offset > source.Length - data.Length) throw TensorSource.Invalid();
        source.Position = offset;
        return source.ReadExactlyAsync(data, ct);
    }
}
