using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.LiteRTTests;

/// <summary>Independent readback with the official flatc and schema, supplied only for this check.</summary>
internal static partial class SchemaChecks
{
    internal static void Verify(string compiler, string schema, string output, Fixture fixture, byte[] model)
    {
        var directory = Directory.CreateDirectory(output).FullName;
        var binary = Path.Combine(directory, fixture.Name + ".tflite");
        var json = Path.ChangeExtension(binary, ".json");
        File.WriteAllBytes(binary, model);
        using var decoder = Process.Start(new ProcessStartInfo(Path.GetFullPath(compiler))
        {
            ArgumentList = { "--json", "--strict-json", "--defaults-json", "-o", directory,
                Path.GetFullPath(schema), "--", binary },
            UseShellExecute = false, CreateNoWindow = true
        }) ?? throw new InvalidOperationException("flatc is unavailable.");
        if (!decoder.WaitForExit(30000))
        {
            decoder.Kill();
            throw new TimeoutException("flatc exceeded its time budget.");
        }
        Check(decoder.ExitCode == 0);
        using var parsed = JsonDocument.Parse(File.ReadAllBytes(json));
        var root = parsed.RootElement;
        Check(root.GetProperty("version").GetInt32() == 3);
        Check(!root.GetProperty("buffers")[0].TryGetProperty("data", out _));
        CheckBufferAlignment(model, root.GetProperty("buffers").GetArrayLength());
        var signature = root.GetProperty("signature_defs").EnumerateArray().Single();
        Check(signature.GetProperty("signature_key").GetString() == "serving_default");
        var graph = root.GetProperty("subgraphs").EnumerateArray().Single();
        var region = fixture.Region;
        CheckPorts("input", [.. Enumerable.Range(0, region.InputCount)]);
        CheckPorts("output", region.Outputs.AsSpan());
        var tensors = graph.GetProperty("tensors");
        for (int i = 0; i < region.Values.Length; ++i)
        {
            var tensor = tensors[i];
            var spec = region.Values[i];
            Check(tensor.GetProperty("has_rank").GetBoolean() && tensor.GetProperty("buffer").GetInt32() == 0);
            Check(tensor.GetProperty("type").GetString() == (spec.Type == ScalarType.Float32 ? "FLOAT32" : "BOOL"));
            Check(tensor.GetProperty("shape").EnumerateArray().Select(d => d.GetInt64()).SequenceEqual(spec.Dimensions));
        }
        var operators = graph.GetProperty("operators");
        if (ExpectedKernels(fixture.Name) is { } sequence)
        {
            CheckComposition(root, graph, fixture, sequence);
            Console.WriteLine($"PASS flatc {fixture.Name}, {model.Length} bytes, {operators.GetArrayLength()} op(s).");
            return;
        }
        Check(operators.GetArrayLength() == region.Steps.Length + region.Steps.Count(s => s.Operation is NumericMask)
            + 3 * region.Steps.Count(s => s.Operation is Convolution));
        int next = 0;
        for (int j = 0; j < region.Steps.Length; j++)
        {
            var op = operators[next++];
            var step = region.Steps[j];
            int result = op.GetProperty("outputs").EnumerateArray().Single().GetInt32();
            if (step.Operation is Convolution conv)
            {
                var weight = operators[next++];
                var kernel = operators[next++];
                var restore = operators[next++];
                CheckTranspose(op, step.Inputs[0], [0, 2, 3, 1]);
                CheckTranspose(weight, step.Inputs[1], [0, 2, 3, 1]);
                CheckTranspose(restore, kernel.GetProperty("outputs")[0].GetInt32(), [0, 3, 1, 2]);
                Check(restore.GetProperty("outputs")[0].GetInt32() == region.InputCount + j);
                Check(kernel.GetProperty("builtin_options_type").GetString() == "Conv2DOptions");
                var attributes = kernel.GetProperty("builtin_options");
                Check(attributes.GetProperty("padding").GetString() == (fixture.Name.StartsWith("same-conv-",
                    StringComparison.Ordinal) ? "SAME" : "VALID"));
                Check(attributes.GetProperty("stride_h").GetInt32() == conv.Axes[0].Stride &&
                    attributes.GetProperty("stride_w").GetInt32() == conv.Axes[1].Stride &&
                    attributes.GetProperty("dilation_h_factor").GetInt32() == conv.Axes[0].Dilation &&
                    attributes.GetProperty("dilation_w_factor").GetInt32() == conv.Axes[1].Dilation);
                var arguments = kernel.GetProperty("inputs");
                Check(arguments[0].GetInt32() == result && arguments[1].GetInt32() == weight.GetProperty("outputs")[0].GetInt32());
                if (conv.HasBias) Check(arguments[2].GetInt32() == step.Inputs[2]);
                else
                {
                    var bias = tensors[arguments[2].GetInt32()];
                    Check(bias.GetProperty("type").GetString() == "FLOAT32");
                    var data = root.GetProperty("buffers")[bias.GetProperty("buffer").GetInt32()].GetProperty("data");
                    Check(data.GetArrayLength() == region.Values[step.Inputs[1]].Dimensions[0] * sizeof(float) &&
                        data.EnumerateArray().All(n => n.GetInt32() == 0));
                }
                continue;
            }
            if (step.Operation is NumericMask)
            {
                Check(result >= region.Values.Length);
                var scratch = tensors[result];
                Check(scratch.GetProperty("type").GetString() == "BOOL" && scratch.GetProperty("buffer").GetInt32() == 0);
                var cast = operators[next++];
                Check(cast.GetProperty("inputs").EnumerateArray().Single().GetInt32() == result);
                Check(cast.GetProperty("builtin_options_type").GetString() == "CastOptions");
                var options = cast.GetProperty("builtin_options");
                Check(options.GetProperty("in_data_type").GetString() == "BOOL");
                Check(options.GetProperty("out_data_type").GetString() == "FLOAT32");
                result = cast.GetProperty("outputs").EnumerateArray().Single().GetInt32();
            }
            Check(result == region.InputCount + j);
            var args = op.GetProperty("inputs");
            int offset = step.Operation.Kind == OperationKind.Reciprocal ? 1 : 0;
            for (int i = 0; i < step.Inputs.Length; ++i)
                Check(args[i + offset].GetInt32() == step.Inputs[i]);
            var code = root.GetProperty("operator_codes")[op.GetProperty("opcode_index").GetInt32()];
            if (fixture.Name == "matrix" || fixture.Name == "adjoint")
            {
                Check(code.GetProperty("builtin_code").GetString() == "BATCH_MATMUL");
                Check(code.GetProperty("version").GetInt32() == 1);
                Check(op.GetProperty("builtin_options_type").GetString() == "BatchMatMulOptions");
                var options = op.GetProperty("builtin_options");
                Check(!options.GetProperty("adj_x").GetBoolean());
                Check(options.GetProperty("adj_y").GetBoolean() == (fixture.Name == "adjoint"));
            }
            if (fixture.Name == "arithmetic" && j == 3)
            {
                Check(code.GetProperty("builtin_code").GetString() == "MEAN");
                Check(op.GetProperty("builtin_options").GetProperty("keep_dims").GetBoolean());
                int axis = tensors[args[1].GetInt32()].GetProperty("buffer").GetInt32();
                Check(root.GetProperty("buffers")[axis].GetProperty("data").EnumerateArray()
                    .Select(n => n.GetInt32()).SequenceEqual([1, 0, 0, 0]));
            }
            if (fixture.Name == "gelu")
            {
                Check(code.GetProperty("deprecated_builtin_code").GetInt32() == 127);
                Check(code.GetProperty("builtin_code").GetString() == "GELU");
                Check(op.GetProperty("builtin_options").GetProperty("approximate").GetBoolean());
            }
        }
        Console.WriteLine($"PASS flatc {fixture.Name}, {model.Length} bytes, {operators.GetArrayLength()} op(s).");

        void CheckTranspose(JsonElement operation, int input, int[] axes)
        {
            Check(operation.GetProperty("builtin_options_type").GetString() == "TransposeOptions");
            var args = operation.GetProperty("inputs");
            Check(args[0].GetInt32() == input);
            int buffer = tensors[args[1].GetInt32()].GetProperty("buffer").GetInt32();
            var data = root.GetProperty("buffers")[buffer].GetProperty("data");
            Check(data.EnumerateArray().Select(n => n.GetByte()).SequenceEqual(axes.SelectMany(BitConverter.GetBytes)));
        }

        void CheckPorts(string prefix, ReadOnlySpan<int> ports)
        {
            var native = graph.GetProperty(prefix + "s");
            var named = signature.GetProperty(prefix + "s");
            Check(native.GetArrayLength() == ports.Length && named.GetArrayLength() == ports.Length);
            for (int i = 0; i < ports.Length; ++i)
                Check(native[i].GetInt32() == ports[i] && named[i].GetProperty("tensor_index").GetInt32() == ports[i] &&
                    named[i].GetProperty("name").GetString() == FormattableString.Invariant($"{prefix}{i:D4}"));
        }

        void Check(bool success, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(success))] string? expression = null)
        {
            if (!success) throw new InvalidDataException($"Invalid {fixture.Name} FlatBuffer. {expression}");
        }
    }

    private static void CheckBufferAlignment(byte[] model, int count)
    {
        // JSON cannot preserve the force_align:16 requirement of Buffer.data. Verify it directly
        // in the binary using fixed-size offsets, independent of the test host pointer size.
        int Int32(int offset) => BinaryPrimitives.ReadInt32LittleEndian(model.AsSpan(offset));
        int Target(int offset) => checked(offset + Int32(offset));
        int Field(int table, int slot)
        {
            int vtable = checked(table - Int32(table));
            int offset = BinaryPrimitives.ReadUInt16LittleEndian(model.AsSpan(vtable + 4 + slot * 2));
            if (offset == 0) throw new InvalidDataException("Required FlatBuffer field missing.");
            return Target(table + offset);
        }
        int buffers = Field(Int32(0), 4);
        for (int i = 1; i < count; ++i)
        {
            int table = Target(buffers + 4 + i * 4);
            int data = Field(table, 0);
            if ((data + 4) % 16 != 0 || Int32(data) % sizeof(int) != 0)
                throw new InvalidDataException("Unaligned LiteRT parameter.");
        }
    }
}
