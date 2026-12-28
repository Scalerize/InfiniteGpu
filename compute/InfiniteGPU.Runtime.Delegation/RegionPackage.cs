using System.Collections.Immutable;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Formats.Onnx;

namespace InfiniteGPU.Runtime.Delegation;

internal sealed record RegionPackage(byte[] Graph, byte[][] Headers, long UploadBytes, long DownloadBytes,
    RegionWorkload Workload)
{
    internal sealed record ResultFile(string Name, string Format, string? FileUrl, string? Sha256, long? Bytes);

    internal static byte[] Header(TensorSpec logical)
    {
        var physical = logical.PhysicalPort();
        if (physical.Dimensions.Length > 16 || physical.Bytes != logical.Bytes)
            throw new InvalidDataException("Invalid physical tensor port.");
        return PhysicalHeader(physical);
    }

    internal static byte[] Header(TensorSpec spec, ReadOnlySpan<long> dimensions)
    {
        spec.CheckedBytes(spec.Type, dimensions);
        if (!spec.VariableAxis.HasValue) return Header(spec);
        var sizes = new int[dimensions.Length];
        for (int i = 0; i < sizes.Length; i++) sizes[i] = checked((int)dimensions[i]);
        return NumpyHeader.Create(Descriptor(spec.Type), sizes);
    }

    private static byte[] PhysicalHeader(TensorSpec spec) => NumpyHeader.Create(Descriptor(spec.Type),
        spec.Dimensions.Select(n => checked((int)n)).ToArray());

    private static string Descriptor(ScalarType type) => type switch
    {
        ScalarType.Float32 => "<f4",
        ScalarType.Int32 => "<i4",
        ScalarType.Int64 => "<i8",
        ScalarType.UInt64 => "<u8",
        ScalarType.Bool => "|b1",
        ScalarType.Int8 => "|i1",
        ScalarType.UInt8 => "|u1",
        _ => throw new NotSupportedException()
    };

    // The full canonical NPY header fits in the first direct block. Never infer
    // a selection's extent from the peer's packet count or allocation request.
    internal static int OutputLength(TensorSpec spec, ReadOnlySpan<byte> prefix)
    {
        if (!spec.VariableAxis.HasValue) return checked(Header(spec).Length + spec.Bytes);
        return ReadVariableHeader(spec, prefix).Length;
    }

    private static (ImmutableArray<long> Shape, int Offset, int Length) ReadVariableHeader(
        TensorSpec spec, ReadOnlySpan<byte> content)
    {
        int offset = NumpyHeader.PayloadOffset(content);
        if (spec.VariableAxis == null || offset > content.Length || offset > Header(spec).Length)
            throw new InvalidDataException("Invalid bounded output header length.");
        var (type, shape) = NumpyHeader.ReadHeader(content[..offset], 16);
        ImmutableArray<long> actual = [.. shape.Select(i => (long)i)];
        int bytes = spec.CheckedBytes((ScalarType)type, actual.AsSpan());
        if (!content[..offset].SequenceEqual(NumpyHeader.Create(Descriptor(spec.Type), shape)))
            throw new InvalidDataException("Unexpected bounded region result.");
        return (actual, offset, checked(offset + bytes));
    }

    internal static (ImmutableArray<long> Shape, int Offset) ResolveVariable(TensorSpec spec, ReadOnlySpan<byte> content)
    {
        var (actual, offset, length) = ReadVariableHeader(spec, content);
        if (content.Length != length) throw new InvalidDataException("Unexpected bounded result size.");
        if (spec.Type == ScalarType.Bool && content[offset..].ContainsAnyExcept((byte)0, (byte)1))
            throw new InvalidDataException("Invalid region boolean.");
        return (actual, offset);
    }

    internal string Fingerprint(Guid invocation, IReadOnlyList<byte[]> inputs, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Bind the receipt to this invocation without advertising a stable model fingerprint.
        hash.AppendData(invocation.ToByteArray());
        Append(Graph);
        for (int i = 0; i < inputs.Count; ++i)
        {
            ct.ThrowIfCancellationRequested();
            Append(Headers[i]);
            Append(inputs[i]);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());

        void Append(byte[] bytes)
        {
            Span<byte> size = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
            hash.AppendData(size);
            hash.AppendData(bytes);
        }
    }

    internal static void Validate(TensorRegion region, IReadOnlyList<byte[]> inputs, CancellationToken ct)
    {
        if (region.InputCount != inputs.Count || region.Values.Any(v => v.Dimensions.Length > 16) ||
            region.Values.Take(region.InputCount).Any(v => v.PhysicalPort().Dimensions.Length > 16) ||
            region.Outputs.Any(i => region.Values[i].PhysicalPort().Dimensions.Length > 16))
            throw new InvalidDataException("Invalid remote region ports.");
        region.ValidateReachability();
        for (int i = 0; i < inputs.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var spec = region.Values[i];
            if (inputs[i] == null || inputs[i].Length != spec.Bytes ||
                spec.Type == ScalarType.Bool && inputs[i].AsSpan().ContainsAnyExcept((byte)0, (byte)1))
                throw new InvalidDataException("Invalid remote region input.");
            if (spec.IsAffineQuantized)
                AffineParameters.Validate(inputs[i], spec.ParameterCount, spec.Type == ScalarType.Int8, ct);
        }
        region.ValidateIndexedInputs(inputs, ct);
    }

    // The full transfer envelope can be computed without materializing any intermediate values.
    internal static RegionPackage Describe(TensorRegion region, RegionGraphCache graphs, CancellationToken ct)
    {
        if (region.InputCount > RegionSourceDigests.MaximumPorts || region.Outputs.Length > RegionSourceDigests.MaximumPorts)
            throw new InvalidDataException("Invalid physical region ports.");
        var (graph, workload) = graphs.GetOrCompile(region, ct);
        long incoming = graph.Length;
        var headers = new byte[region.InputCount][];
        for (int i = 0; i < region.InputCount; i++)
        {
            var spec = region.Values[i];
            headers[i] = Header(spec);
            incoming = checked(incoming + spec.Bytes + headers[i].Length);
        }
        long outgoing = region.Outputs.Sum(i => (long)region.Values[i].Bytes + Header(region.Values[i]).Length);
        return new(graph, headers, incoming, outgoing, workload);
    }

    internal sealed record Received(ImmutableArray<byte[]> Tensors, ImmutableArray<ImmutableArray<long>> Dimensions,
        long Downloaded, long DirectBytes, Dictionary<string, string> Outputs);

    internal static async Task<Received> ReadAsync(
        RegionApi api, Guid id, Guid subtask, Guid scope, TensorRegion region, IReadOnlyList<byte[]> inputs,
        CancellationToken ct, IRegionDelivery? delivery = null)
    {
        var files = await api.RecoverAsync<ResultFile[]>($"/api/tasks/{id:D}/results", null, ct).ConfigureAwait(false);
        if (files.Length != region.Outputs.Length) throw new InvalidDataException("Missing region results.");
        var outputs = new Dictionary<string, ResultFile>(files.Length, StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (file is not { Format: "npy", Sha256.Length: 64 } || !file.Sha256.All(char.IsAsciiHexDigit) ||
                !ArtifactReference.ValidName(file.Name) || !outputs.TryAdd(file.Name, file) ||
                !ArtifactReference.IsFor(file.FileUrl, id, subtask, TaskUploadFileType.Output, file.Name, "npy"))
                throw new InvalidDataException("Unexpected region result reference.");
        }
        var result = ImmutableArray.CreateBuilder<byte[]>(files.Length);
        var shapes = region.HasVariableOutputs
            ? ImmutableArray.CreateBuilder<ImmutableArray<long>>(files.Length) : null;
        var verified = new Dictionary<string, string>(files.Length, StringComparer.Ordinal);
        long directBytes = 0, downloaded = 0;
        foreach (int slot in region.Outputs)
        {
            ct.ThrowIfCancellationRequested();
            var spec = region.Values[slot];
            // The grant is for a logical value, including any complex element type.
            // Authenticate both the complete canonical physical NPY header and its exact byte length.
            var header = Header(spec);
            int length = checked(header.Length + spec.Bytes);
            bool variable = spec.VariableAxis.HasValue;
            if (!outputs.Remove(RegionModel.Name(slot), out var file) || file.FileUrl == null ||
                file.Bytes is long size && (variable ? size is < 64 || size > length : size != length))
                throw new InvalidDataException("Unexpected region result tensor.");
            // A direct copy is only a cache hit after the ordinary authorization, receipt and digest checks.
            var content = delivery?.Take(result.Count);
            if (content == null || !Matches(content))
            {
                content = await api.DownloadResultAsync(file.FileUrl, length, ct).ConfigureAwait(false);
                if (!Matches(content)) throw new InvalidDataException("Invalid region result.");
            }
            else
                directBytes += content.Length;
            downloaded = checked(downloaded + content.Length);
            var (shape, offset) = variable ? ResolveVariable(spec, content) : (spec.Dimensions, header.Length);
            shapes?.Add(shape);
            if (spec.IsAffineQuantized)
                AffineParameters.Validate(content.AsSpan(header.Length), spec.ParameterCount, spec.Type == ScalarType.Int8, ct);
            verified.TryAdd(RegionSourceDigests.FromSha256(scope, Convert.FromHexString(file.Sha256!)), file.Name);
            result.Add(content[offset..]);

            bool Matches(byte[] bytes) => (variable ? bytes.Length <= length &&
                    (file.Bytes == null || bytes.Length == file.Bytes) :
                    bytes.Length == length && bytes.AsSpan().StartsWith(header)) &&
                Convert.ToHexString(SHA256.HashData(bytes)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase) &&
                (variable || spec.Type != ScalarType.Bool || !bytes.AsSpan(header.Length).ContainsAnyExcept((byte)0, (byte)1));
        }
        var tensors = result.MoveToImmutable();
        var dimensions = shapes?.MoveToImmutable() ?? [];
        region.ValidateOutputs(inputs, tensors, dimensions);
        return new(tensors, dimensions, downloaded, directBytes, verified);
    }
}
