using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.TestHost;

public sealed partial class SignatureEvidence
{
    public void CompressedAllocation(LibrarySchema schema, TensorMetadata descriptor)
    {
        if (_ids.Count == 0) return;
        if (AtenOperations.PropertyKind(schema) != TensorProperty.CompressedAllocation ||
            descriptor.CompressedLayout is not { } storage) throw new InvalidDataException();
        Managed(schema, "ManagedProperty", nameof(TensorProperty.CompressedAllocation),
            "Int64 Int64 Int64[] Int64[] ScalarType Layout", storage + "Descriptor", writer =>
            {
                writer.Write((int)storage);
                writer.Write(descriptor.ReservedSparseBytes);
                writer.Write(descriptor.StoredEntries);
                foreach (long axis in descriptor.Specification.Dimensions) writer.Write(axis);
            });
    }
}

