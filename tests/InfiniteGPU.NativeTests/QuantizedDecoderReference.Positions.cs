using System.Text.Json;
using static TorchSharp.torch;

internal sealed partial class QuantizedDecoderReference
{
    // Use real weights with an intentionally short context boundary. A prefix longer than
    // the boundary and one that crosses it during generation exercise different paths.
    internal static async Task CheckScalingAsync(string directory)
    {
        set_num_threads(1);
        await DenseTests.WithModelAsync(directory, async (config, archive, _) =>
        {
            int head = config.Shape.HeadWidth;
            if (head < 4 || config.NumHiddenLayers < 2)
                throw new InvalidDataException("A multi-layer decoder with at least four channels per head is required.");
            int width = head - 2;
            var shortDivisors = Enumerable.Range(1, width / 2).Select(i => 1d + i * .013).ToArray();
            var longDivisors = Enumerable.Range(1, width / 2).Select(i => 2d + i * 1.37).ToArray();
            var setup = config with
            {
                MaxPositionEmbeddings = 48, OriginalMaxPositionEmbeddings = 6,
                PartialRotaryFactor = (double)width / head, RopeParameters = null,
                RopeScaling = JsonSerializer.SerializeToElement(new
                    { type = "longrope", short_factor = shortDivisors, long_factor = longDivisors })
            };
            setup.Validate();
            foreach (int length in new[] { 2, 4, 6, 7, 13 })
            {
                Console.WriteLine($"Testing prefix={length} cutoff=6, {width}/{head} rotary channels.");
                await VerifyAsync(setup, archive, Enumerable.Range(1, length).ToArray(), 4);
            }
        });
    }
}
