using System.Buffers.Binary;
using InfiniteGPU.Compute.Models;

internal static partial class ConvertedCheckpointChecks
{
    private static async Task Hdf5Async()
    {
        byte[] valid = Hdf5Fixture();
        var index = new HashSet<string>(StringComparer.Ordinal) { "model/kernel:0", "bias:0" };
        var tensors = await Inspect(valid, 4096, index);
        Require(tensors is [{ Name: "weight", Dimensions: [3, 2], SourceLayout.Kernel: true },
            { Name: "bias", Dimensions: [3], SourceLayout.Kernel: false }], "Incorrect named Keras weights.");
        var sparse = new byte[valid.Length + 2 * CheckpointRanges.WindowBytes];
        valid.CopyTo(sparse, 0);
        Set(sparse, 40, sparse.Length);
        Set(sparse, 554, sparse.Length - 12);
        var moved = (await Inspect(sparse, 4096, index))[1];
        Require(moved.PreviousPayloadEnd == -1 && moved.SourceLayout?.PreviousEnd == -1,
            "The downloader would read a large hole between datasets.");
        var depthwise = KerasWeights.Bind(
            [new("layer/depthwise_kernel:0", "test.h5", 32, 3 * 5 * 7 * 2 * 4, "F32", [3, 5, 7, 2])], 1024, null);
        Require(depthwise is [{ Name: "layer.depthwise.weight", Dimensions: [14, 1, 3, 5], SourceLayout.Kernel: true }],
            "Keras depth multiplier did not reach the output channel axis.");
        await Reject(_ => { }, 515);
        await Reject(_ => { }, expected: new HashSet<string>(StringComparer.Ordinal) { "bias:0" });
        await Reject(b => b[0] = 0);
        await Reject(b => b[13] = 16);
        await Reject(b => b[96] = 2);
        await Reject(b => b[114] = 15); // Unaligned object message
        await Reject(b => b[116] = 2); // Shared message
        await Reject(b => b[112] = 6); // Link message
        await Reject(b => b[112] = 7); // External files
        await Reject(b => b[112] = 11); // Filters
        await Reject(b => b[136] = 0);
        await Reject(b => b[142] = 3); // More children than the B-tree permits
        await Reject(b => Set(b, 168, 136)); // Repeated node
        await Reject(b => Set(b, 280, 96)); // Ancestor cycle
        await Reject(b => b[288] = 2); // Symbolic link
        await Reject(b => Set(b, 320, 352)); // Repeated object
        await Reject(b => Set(b, 312, 8)); // Duplicate variable name
        await Reject(b => Set(b, 272, long.MaxValue)); // Heap escape
        await Reject(b => b[377] = 17); // Excess rank
        await Reject(b => Set(b, 384, long.MaxValue)); // Overflowing shape
        await Reject(b => b[409] |= 1); // Big-endian
        await Reject(b => b[441] = 2); // Chunked storage
        await Reject(b => Set(b, 442, 352)); // Data into metadata
        await Reject(b => Set(b, 442, 595)); // Outside file
        await Reject(b => Set(b, 554, 580)); // Overlapping tensors
        await Reject(b => Set(b, 450, 28)); // Bad storage size
        await Reject(b => { b[112] = 16; Set(b, 120, 112); Set(b, 128, 24); });
        Console.WriteLine("PASS HDF5 named weights, exact metadata ranges, shape/size bounds, links, filters, " +
            "alignment, overlaps, aliases, cycles and sharded ownership");

        async Task Reject(Action<byte[]> mutate, int limit = 4096, ISet<string>? expected = null)
        {
            var bytes = (byte[])valid.Clone();
            mutate(bytes);
            try
            {
                await Inspect(bytes, limit, expected);
                throw new InvalidOperationException("Accepted a malformed HDF5 checkpoint.");
            }
            catch (InvalidDataException) { }
        }

        static async Task<WeightSlice[]> Inspect(byte[] data, int limit, ISet<string>? expected)
        {
            var ranges = new CheckpointRanges(data.Length, limit, (offset, buffer, _) =>
            {
                if (offset > 576 - buffer.Length) throw new InvalidOperationException("Read payload as metadata.");
                data.AsMemory((int)offset, buffer.Length).CopyTo(buffer);
                return ValueTask.CompletedTask;
            }, 0, null, default);
            return await new Hdf5Directory("tf_model.h5", data.Length, limit, ranges).ReadAsync(expected);
        }
    }

    private static void Set(byte[] bytes, int offset, long value) =>
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(offset), value);

    // Independent minimal HDF5 v0, one group with a single symbolic table leaf and two F32 datasets.
    private static byte[] Hdf5Fixture()
    {
        byte[] bytes = new byte[612];
        bytes[0] = 0x89;
        "HDF\r\n\u001a\n"u8.CopyTo(bytes.AsSpan(1));
        bytes[13] = bytes[14] = 8;
        bytes[16] = bytes[18] = 1;
        Set(bytes, 32, -1);
        Set(bytes, 40, bytes.Length);
        Set(bytes, 48, -1);
        Set(bytes, 64, 96);
        Prefix(96, 1, 24);
        bytes[112] = 17;
        bytes[114] = 16;
        Set(bytes, 120, 136);
        Set(bytes, 128, 200);
        "TREE"u8.CopyTo(bytes.AsSpan(136));
        bytes[142] = 1;
        Set(bytes, 144, -1);
        Set(bytes, 152, -1);
        Set(bytes, 168, 264);
        Set(bytes, 176, 24);
        "HEAP"u8.CopyTo(bytes.AsSpan(200));
        Set(bytes, 208, 32);
        Set(bytes, 216, 1);
        Set(bytes, 224, 232);
        "kernel:0"u8.CopyTo(bytes.AsSpan(240));
        "bias:0"u8.CopyTo(bytes.AsSpan(256));
        "SNOD"u8.CopyTo(bytes.AsSpan(264));
        bytes[268] = 1;
        bytes[270] = 2;
        Set(bytes, 272, 8);
        Set(bytes, 280, 352);
        Set(bytes, 312, 24);
        Set(bytes, 320, 464);
        Dataset(352, 576, 2);
        Dataset(464, 600, 1);
        return bytes;

        void Prefix(int start, byte count, byte length)
        {
            bytes[start] = bytes[start + 4] = 1;
            bytes[start + 2] = count;
            bytes[start + 8] = length;
        }

        void Dataset(int start, int address, byte rank)
        {
            Prefix(start, 3, 96);
            bytes[start + 16] = 1;
            bytes[start + 18] = 24;
            bytes[start + 24] = 1;
            bytes[start + 25] = rank;
            Set(bytes, start + 32, rank == 1 ? 3 : 2);
            if (rank == 2) Set(bytes, start + 40, 3);
            bytes[start + 48] = 3;
            bytes[start + 50] = 24;
            Convert.FromHexString("11201F000400000000002000170800177F000000").CopyTo(bytes, start + 56);
            bytes[start + 80] = 8;
            bytes[start + 82] = 24;
            bytes[start + 88] = 3;
            bytes[start + 89] = 1;
            Set(bytes, start + 90, address);
            Set(bytes, start + 98, rank == 1 ? 12 : 24);
        }
    }
}
