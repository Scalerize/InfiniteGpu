using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Models;

internal sealed partial class RepositoryFixture
{
    // Independent scalar oracle for transposed torch.save views. Hash the logical output
    // in native order without allocating another copy of a potentially large kernel.
    internal static byte[] KernelDigest(string path, WeightSlice tensor)
    {
        if (tensor.SourceLayout is not { Kernel: true, Parts: null }) throw new InvalidDataException();
        using var source = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        using var view = source.CreateViewAccessor(tensor.Offset, tensor.Length, MemoryMappedFileAccess.Read);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int size = checked((int)TensorSource.ByteLength(tensor.DType, []));
        long outputs = tensor.Dimensions[0], inputs = tensor.Dimensions[1];
        long area = tensor.Length / size / outputs / inputs;
        var buffer = new byte[128 * 1024];
        int cursor = 0;
        for (long channel = 0; channel < outputs; ++channel)
        for (long input = 0; input < inputs; ++input)
        for (long spatial = 0; spatial < area; ++spatial)
        {
            long start = ((spatial * inputs + input) * outputs + channel) * size;
            for (int j = 0; j < size; ++j) buffer[cursor++] = view.ReadByte(start + j);
            if (cursor != buffer.Length) continue;
            hash.AppendData(buffer);
            cursor = 0;
        }
        hash.AppendData(buffer, 0, cursor);
        return hash.GetHashAndReset();
    }
}
