using System.Text.Json;

namespace InfiniteGPU.LiteRTTests;

internal static partial class SchemaChecks
{
    // Only layout operators are omitted here. The native run checks each value in its public order.
    private static string? ExpectedKernels(string name) => name switch
    {
        "temporal" => "CONV_2D AVERAGE_POOL_2D",
        "grouped" => "CONV_2D",
        "depthwise" or "depthwise-dilated" => "DEPTHWISE_CONV_2D",
        "window" => "AVERAGE_POOL_2D MAX_POOL_2D",
        "resize" => "RESIZE_NEAREST_NEIGHBOR RESIZE_BILINEAR RESIZE_BILINEAR",
        "resize-temporal" => "RESIZE_BILINEAR",
        "blocks-Crd" or "blocks-Dcr" => "DEPTH_TO_SPACE SPACE_TO_DEPTH",
        "borders" => "PAD PADV2 MIRROR_PAD",
        "vector-matrix" => "BATCH_MATMUL BATCH_MATMUL BATCH_MATMUL BATCH_MATMUL",
        "scaled-gemm" => "BATCH_MATMUL MUL BATCH_MATMUL MUL MUL ADD",
        "replicate" => "TILE TILE TILE BROADCAST_TO",
        "axis" => "SOFTMAX LOG_SOFTMAX CUMSUM CUMSUM",
        "norms" => "ABS SUM SQUARE SUM SQRT SQUARE SUM SUM LOG REDUCE_MAX ABS LESS SELECT_V2 SUB EXP SUM LOG ADD",
        "stable-logsumexp" => "REDUCE_MAX ABS LESS SELECT_V2 SUB EXP SUM LOG ADD",
        "aggregate" => "ADD ADD ADD ADD DIV MAXIMUM MAXIMUM MINIMUM MINIMUM",
        "angles" => "RSQRT LOG DIV LOG DIV MUL MUL",
        "truncate" => "GREATER FLOOR CEIL SELECT_V2 GREATER FLOOR CEIL SELECT_V2 SUB DIV GREATER FLOOR CEIL SELECT_V2",
        "weighted" => "MUL MUL ADD MUL DIV ADD SUB ABS LESS MUL ADD SUB MUL SUB SELECT_V2 ADD RELU",
        "gates" => "ABS ADD DIV MUL ADD RELU MINIMUM GREATER SELECT_V2 MUL LOGISTIC MUL",
        "bounds" => "RELU6 RELU_N1_TO_1 MAXIMUM MINIMUM MAXIMUM MINIMUM",
        "special-values" => "ABS LESS ABS EQUAL EQUAL EQUAL SELECT_V2 SELECT_V2 SELECT_V2 SELECT_V2",
        _ => null
    };

    private static void CheckComposition(JsonElement root, JsonElement graph, Fixture fixture, string expected)
    {
        var tensors = graph.GetProperty("tensors");
        var defined = new HashSet<int>(Enumerable.Range(0, fixture.Region.InputCount));
        var codes = root.GetProperty("operator_codes");
        var buffers = root.GetProperty("buffers");
        var kernels = new List<string>();
        int nextResult = fixture.Region.InputCount;
        int transpose = 0;
        foreach (var op in graph.GetProperty("operators").EnumerateArray())
        {
            var code = codes[op.GetProperty("opcode_index").GetInt32()];
            string kernel = code.GetProperty("builtin_code").GetString()!;
            foreach (var id in op.GetProperty("inputs").EnumerateArray().Select(i => i.GetInt32()))
            {
                var value = tensors[id];
                int buffer = value.GetProperty("buffer").GetInt32();
                if (buffer == 0) Require(defined.Contains(id));
                else
                {
                    int elements = value.GetProperty("shape").EnumerateArray().Aggregate(1, (n, d) => checked(n * d.GetInt32()));
                    Require(value.GetProperty("type").GetString() is "FLOAT32" or "INT32");
                    Require(buffers[buffer].GetProperty("data").GetArrayLength() == sizeof(int) * elements);
                }
            }
            int output = op.GetProperty("outputs").EnumerateArray().Single().GetInt32();
            Require(tensors[output].GetProperty("buffer").GetInt32() == 0 && defined.Add(output));
            if (output < fixture.Region.Values.Length) Require(output == nextResult++);
            if (kernel == "TRANSPOSE") ++transpose;
            else if (kernel != "RESHAPE") kernels.Add(kernel);
            switch (kernel)
            {
                case "DEPTHWISE_CONV_2D":
                    var depth = op.GetProperty("builtin_options");
                    bool dilated = fixture.Name == "depthwise-dilated";
                    Require(depth.GetProperty("depth_multiplier").GetInt32() == (dilated ? 1 : 2));
                    Require(depth.GetProperty("dilation_w_factor").GetInt32() == (dilated ? 2 : 1));
                    Require(code.GetProperty("version").GetInt32() == (dilated ? 2 : 1));
                    Require(tensors[op.GetProperty("inputs")[1].GetInt32()].GetProperty("shape")[0].GetInt32() == 1);
                    break;
                case "RESIZE_BILINEAR":
                    var resize = op.GetProperty("builtin_options");
                    bool aligned = resize.GetProperty("align_corners").GetBoolean();
                    Require(resize.GetProperty("half_pixel_centers").GetBoolean() != aligned);
                    Require(code.GetProperty("version").GetInt32() == (aligned ? 1 : 3));
                    break;
                case "AVERAGE_POOL_2D":
                    var pool = op.GetProperty("builtin_options");
                    Require(pool.GetProperty("padding").GetString() == (fixture.Name == "window" ? "SAME" : "VALID"));
                    Require(pool.GetProperty("stride_w").GetInt32() == 2 && pool.GetProperty("filter_width").GetInt32() == 2);
                    break;
                case "PAD" or "PADV2" or "MIRROR_PAD":
                    var pairs = tensors[op.GetProperty("inputs")[1].GetInt32()];
                    Require(pairs.GetProperty("shape").EnumerateArray().Select(i => i.GetInt32()).SequenceEqual([2, 2]));
                    break;
            }
        }
        Require(nextResult == fixture.Region.Values.Length);
        if (fixture.Name == "blocks-Crd") Require(transpose == 7);
        if (fixture.Name == "blocks-Dcr") Require(transpose == 5);
        if (string.Join(' ', kernels) != expected)
            throw new InvalidDataException($"Unexpected kernels for {fixture.Name}: {string.Join(' ', kernels)}.");

        void Require(bool valid, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(valid))] string? test = null)
        {
            if (!valid) throw new InvalidDataException($"Invalid {fixture.Name} composition. {test}");
        }
    }
}
