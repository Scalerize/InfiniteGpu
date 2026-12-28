using System;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using InfiniteGPU.Desktop.Services.Inference;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Bind only the values supplied by the user. The reviewed port owns the shape and element type.</summary>
internal static class ModuleInputCodec
{
    private const int MaximumJsonBytes = 2 << 20;
    private const int MaximumRank = 16;
    private delegate T ReadValue<T>(ref Utf8JsonReader reader) where T : unmanaged;

    internal static byte[] EncodeJson(ReviewedModuleInput port, string payload, int maxBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(port);
        if (payload is not { Length: > 0 and <= MaximumJsonBytes } || !Ascii.IsValid(payload) ||
            port.Shape.IsDefault || port.Shape.Length > MaximumRank) throw Invalid();

        var shape = new int[port.Shape.Length];
        for (int i = 0; i < shape.Length; i++)
        {
            if (port.Shape[i] is < 0 or > int.MaxValue) throw Invalid();
            shape[i] = (int)port.Shape[i];
        }
        int count = TensorCodec.Count(shape);
        // Even a vector of single-digit numbers needs a comma between every pair.
        // Never allocate from a declared shape alone, even if maxBytes is very large.
        if (count > (payload.Length + 1) / 2) throw Invalid();

        try
        {
            return port.Dtype switch
            {
                "bool" => Encode<bool>(Boolean),
                "int8" => Encode<sbyte>(Integer<sbyte>),
                "uint8" => Encode<byte>(Integer<byte>),
                "int16" => Encode<short>(Integer<short>),
                "uint16" => Encode<ushort>(Integer<ushort>),
                "int32" => Encode<int>(Integer<int>),
                "uint32" => Encode<uint>(Integer<uint>),
                "int64" => Encode<long>(Integer<long>),
                "uint64" => Encode<ulong>(Integer<ulong>),
                "float16" => Encode<Float16>(static (ref Utf8JsonReader r) => (Float16)(float)Real<Half>(ref r)),
                "float32" => Encode<float>(Real<float>),
                "float64" => Encode<double>(Real<double>),
                _ => throw new InvalidDataException("This input requires an NPY file.")
            };
        }
        catch (JsonException) { throw Invalid(); }

        byte[] Encode<T>(ReadValue<T> read) where T : unmanaged
        {
            if (maxBytes <= 0 || count > maxBytes / Unsafe.SizeOf<T>()) throw TensorCodec.Oversize();
            ct.ThrowIfCancellationRequested();
            var reader = new Utf8JsonReader(Encoding.ASCII.GetBytes(payload), new JsonReaderOptions { MaxDepth = MaximumRank });
            var values = GC.AllocateUninitializedArray<T>(count);
            int next = 0;
            Visit(ref reader, shape, values, ref next, read, ct);
            if (next != count || reader.Read()) throw Invalid();
            ct.ThrowIfCancellationRequested();
            // The common encoder enforces the final budget including the aligned NPY header.
            return NumpyTensor.Encode(values, shape, maxBytes);
        }
    }

    private static void Visit<T>(ref Utf8JsonReader reader, ReadOnlySpan<int> shape, T[] values,
        ref int next, ReadValue<T> read, CancellationToken ct) where T : unmanaged
    {
        ct.ThrowIfCancellationRequested();
        if (!reader.Read()) throw Invalid();
        if (shape.IsEmpty)
        {
            values[next++] = read(ref reader);
            return;
        }
        if (reader.TokenType != JsonTokenType.StartArray) throw Invalid();
        for (int i = 0; i < shape[0]; i++)
            Visit(ref reader, shape[1..], values, ref next, read, ct);
        if (!reader.Read() || reader.TokenType != JsonTokenType.EndArray) throw Invalid();
    }

    private static bool Boolean(ref Utf8JsonReader reader) => reader.TokenType switch
    {
        JsonTokenType.True => true,
        JsonTokenType.False => false,
        _ => throw Invalid()
    };

    // Parse the original digits directly. A double intermediary loses valid 64-bit integers.
    private static T Integer<T>(ref Utf8JsonReader reader) where T : unmanaged, IBinaryInteger<T> =>
        reader.TokenType == JsonTokenType.Number &&
        T.TryParse(reader.ValueSpan, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            ? value : throw Invalid();

    private static T Real<T>(ref Utf8JsonReader reader) where T : unmanaged, IFloatingPointIeee754<T>
    {
        if (reader.TokenType != JsonTokenType.Number ||
            !T.TryParse(reader.ValueSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
            !T.IsFinite(value)) throw Invalid();
        // Preserve signed zero, but refuse to convert a nonzero coefficient to zero by underflow.
        if (T.IsZero(value))
        {
            var digits = reader.ValueSpan;
            int exponent = digits.IndexOfAny((byte)'e', (byte)'E');
            if (exponent >= 0) digits = digits[..exponent];
            if (digits.IndexOfAnyInRange((byte)'1', (byte)'9') >= 0) throw Invalid();
        }
        return value;
    }

    private static InvalidDataException Invalid() =>
        new("Provide a JSON value matching the reviewed input type and dimensions, or select an NPY file.");
}
