using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed record PreparedMedia(string ClassName, IReadOnlyDictionary<string, byte[]> Tensors,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TextLength = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TokenDecoder? Decoder = null);

/// <summary>Source bytes come exclusively from a user-selected WebView file.
/// Processor outputs are private NumPy inputs and never part of a remote model.</summary>
internal sealed class LibraryMedia
{
    internal const int MaxInput = 16 << 20;
    private const int MaxPrepared = 32 << 20;
    private readonly byte[] _input;
    private readonly string _name;
    private readonly string _kind;
    internal object Options => Describe(null);

    internal LibraryMedia(string kind, byte[] input)
    {
        if (input.Length is < 1 or > MaxInput) throw Invalid();
        _input = input;
        _name = kind switch { "image" => "image.bin", "audio" => "audio.wav", _ => throw Invalid() };
        _kind = kind;
    }

    internal object Describe(LibraryText? text, TextGeneration? generation = null)
    {
        var options = new Dictionary<string, object>(StringComparer.Ordinal) { [_kind] = _name };
        if (text != null)
        {
            text.Validate();
            if (text.Generation != null || text.TextPair != null) throw Invalid();
            options["text"] = text.Text;
            options["maxLength"] = text.MaxLength;
        }
        if (generation != null)
        {
            if (text != null || !generation.IsValid()) throw Invalid();
            options["generation"] = generation;
        }
        return options;
    }

    internal void VerifyEncoder(CaptureManifest manifest)
    {
        if (manifest.Capture?.Generation is { } settings &&
            (_kind == "image" ? settings.EncoderInput != "pixel_values" :
                settings.EncoderInput is not ("input_values" or "input_features")))
            throw Invalid();
    }

    internal ReadOnlySpan<byte> Source => _input;

    internal void Write(string folder, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var output = new FileStream(Path.Combine(folder, _name), FileMode.CreateNew, FileAccess.Write);
        output.Write(_input);
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Result(string ClassName, string Sha256, Dictionary<string, Descriptor> Tensors);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Descriptor(string File, int Bytes, string Dtype, int[] Shape, string Sha256);

    internal static PreparedMedia Inputs(CheckpointSnapshot snapshot, CaptureManifest manifest, JsonElement? output,
        byte[][]? buffers, CancellationToken ct, int? maxTokens = null, TextGeneration? generation = null)
    {
        var kind = maxTokens == null && generation == null ? InputProcessor.Media : InputProcessor.TextAndMedia;
        if (maxTokens is < 1 or > 4096 || generation != null && (!generation.IsValid() || maxTokens != null) ||
            manifest.Capture?.Generation?.MaxNewTokens != generation?.MaxNewTokens ||
            output?.Deserialize<Result>(JsonSerializerOptions.Web) is not { Tensors: { } tensors } result ||
            !ProcessorBinding.Matches(kind, snapshot, manifest, result.ClassName, result.Sha256) ||
            buffers is not { Length: >= 1 and <= 8 } || manifest.Inputs.Length != buffers.Length ||
            tensors.Count != buffers.Length) throw Invalid();
        var prepared = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        int remaining = MaxPrepared;
        int? textLength = null;
        bool hasMedia = false;
        for (int i = 0; i < buffers.Length; ++i)
        {
            ct.ThrowIfCancellationRequested();
            var port = manifest.Inputs[i];
            var bytes = buffers[i];
            if (port.Role != "input" || !tensors.TryGetValue(port.Name, out var item) ||
                item is not { Shape: [1, ..] } || item.Shape.Length > 6 || port.Shape.Length != item.Shape.Length ||
                port.Shape[0].Symbol != "batch" || item.Dtype != port.Dtype ||
                item.File != FormattableString.Invariant($"processor{i:000}.bin") ||
                bytes == null || bytes.Length <= 0 || bytes.Length > remaining || bytes.Length != item.Bytes ||
                item.Sha256 != Convert.ToHexStringLower(SHA256.HashData(bytes))) throw Invalid();
            remaining -= bytes.Length;
            if (maxTokens.HasValue && port.Name is "input_ids" or "token_type_ids" or "attention_mask" or "position_ids")
                textLength = CheckTokens(port, item, bytes, manifest, maxTokens.Value, textLength);
            else
            {
                hasMedia = true;
                for (int axis = 1; axis < port.Shape.Length; ++axis)
                    if (item.Shape[axis] < 1 || item.Shape[axis] != port.Shape[axis].Size) throw Invalid();
            }
            int type = item.Dtype switch { "float32" => 1, "int32" => 6, "int64" => 7, "bool" => 9, _ => throw Invalid() };
            if (type == 9 && bytes.AsSpan().ContainsAnyExcept((byte)0, (byte)1)) throw Invalid();
            if (type == 1)
                foreach (float sample in MemoryMarshal.Cast<byte, float>(bytes.AsSpan()))
                    if (!float.IsFinite(sample)) throw Invalid();
            prepared.Add(port.Name, NumpyTensor.EncodeRaw(bytes, type, item.Shape, MaxPrepared + 1024));
        }
        if (!hasMedia || maxTokens != null && (textLength == null || !prepared.ContainsKey("input_ids"))) throw Invalid();
        return new(result.ClassName, prepared, textLength, ProcessorBinding.Decoder(snapshot, manifest));
    }

    private static int CheckTokens(CapturePort port, Descriptor item, byte[] bytes, CaptureManifest manifest,
        int maxTokens, int? previous)
    {
        if (item.Shape is not [1, int count] || count <= 0 || count > maxTokens ||
            previous != null && previous != count ||
            item.Dtype is not ("int32" or "int64") && !(port.Name == "attention_mask" && item.Dtype == "bool"))
            throw Invalid();
        var axis = port.Shape[1];
        if (axis.Symbol == "sequence")
        {
            if (!manifest.Dimensions.TryGetValue("sequence", out var bound) || count < bound.Min || count > bound.Max)
                throw Invalid();
        }
        else if (axis.Size != count) throw Invalid();

        int ceiling = port.Name == "attention_mask" ? 1 : int.MaxValue;
        if (item.Dtype == "int64")
        {
            foreach (long value in MemoryMarshal.Cast<byte, long>(bytes.AsSpan()))
                if (value < 0 || value > ceiling) throw Invalid();
        }
        else if (item.Dtype == "int32")
            foreach (int value in MemoryMarshal.Cast<byte, int>(bytes.AsSpan()))
                if (value < 0 || value > ceiling) throw Invalid();
        return count;
    }

    private static InvalidDataException Invalid() =>
        new("The prepared media does not match the model signature.");
}
