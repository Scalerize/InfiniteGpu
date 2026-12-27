using Onnx;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

internal sealed partial record ArchitectureFixture
{
    // A small volumetric block with per-sample conditioning and a spatiotemporal mask shared
    // across the batch. Preserve both the entire activation volume and per-frame descriptors.
    private static ArchitectureFixture Volume()
    {
        const int channels = 2, filters = 5, kernel = 3, frames = 5, height = 7, width = 8;
        const int time = frames - kernel + 1, h = height - kernel + 1, w = width - kernel + 1;
        var program = Model("volume");
        var graph = program.Graph;
        graph.Input.Add(Tensor("video", 1, "batch", channels, frames, height, width));
        graph.Input.Add(Tensor("condition", 1, "batch", filters));
        graph.Input.Add(Tensor("mask", 1, 1, 1, time, h, w));
        graph.Output.Add(Tensor("latents", 1, "batch", filters, time, h, w));
        graph.Output.Add(Tensor("descriptors", 1, "batch", filters, time));
        var video = Values(Rows * channels * frames * height * width, 7);
        var condition = Values(Rows * filters, 29);
        var mask = Enumerable.Range(0, time * h * w).Select(i => (i % 9) / 8f).ToArray();
        var weights = Values(filters * channels * kernel * kernel * kernel, 13);
        graph.Initializer.Add(new TensorProto { Name = "filters", DataType = 1,
            Dims = { filters, channels, kernel, kernel, kernel }, FloatData = { weights } });
        graph.Initializer.Add(new TensorProto { Name = "axes", DataType = 7, Dims = { 3 }, Int64Data = { 2, 3, 4 } });
        graph.Node.Add(Op("Conv", ["video", "filters"], "filtered"));
        graph.Node.Add(Op("Unsqueeze", ["condition", "axes"], "offset"));
        graph.Node.Add(Op("Add", ["filtered", "offset"], "conditioned"));
        graph.Node.Add(Op("Relu", ["conditioned"], "response"));
        graph.Node.Add(Op("Mul", ["response", "mask"], "latents"));
        graph.Node.Add(Reduce("ReduceMean", "latents", "descriptors", 3, false, 4));

        var descriptors = new float[Rows * filters * time];
        var latents = new float[descriptors.Length * h * w];
        for (int row = 0; row < Rows; row++)
        for (int filter = 0; filter < filters; filter++)
        for (int frame = 0; frame < time; frame++)
        {
            int sample = row * filters + filter;
            int destination = sample * time + frame;
            double sum = 0;
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                double activation = condition[sample];
                int tap = filter * channels * kernel * kernel * kernel;
                for (int channel = 0; channel < channels; channel++)
                for (int dt = 0; dt < kernel; dt++)
                for (int dy = 0; dy < kernel; dy++)
                for (int dx = 0; dx < kernel; dx++)
                {
                    int source = (row * channels + channel) * frames + frame + dt;
                    activation += video[(source * height + y + dy) * width + x + dx] * weights[tap++];
                }
                float value = (float)Math.Max(0, activation) * mask[(frame * h + y) * w + x];
                latents[(destination * h + y) * w + x] = value;
                sum += value;
            }
            descriptors[destination] = (float)(sum / (h * w));
        }
        return new(program, [Input("video", video, Rows, channels, frames, height, width),
            Input("condition", condition, Rows, filters), Input("mask", mask, 1, 1, time, h, w)],
            [Input("latents", latents, Rows, filters, time, h, w), Input("descriptors", descriptors, Rows, filters, time)]);
    }
}
