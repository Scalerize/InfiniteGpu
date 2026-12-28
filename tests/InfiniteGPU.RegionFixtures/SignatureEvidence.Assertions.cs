using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.TestHost;

public sealed partial class SignatureEvidence
{
    // Void guards have no result. The functional forms forward a validated
    // dependency tensor, never the guard message or the values being checked.
    public void Assertion(LibrarySchema schema, TensorMetadata[] inputs, ReadOnlyMemory<byte>[] data, byte[]? dependency = null)
    {
        if (_ids.Count == 0) return;
        if (AtenOperations.PropertyKind(schema) is not { } guard || !TensorAssertions.Handles(guard) ||
            TensorAssertions.ReturnsDependency(guard) != (dependency != null) ||
            dependency != null && inputs[^1].Specification.Bytes != dependency.Length)
            throw new InvalidDataException("A verified tensor validation signature is required.");
        string ports = string.Join(" ", inputs.Select(x => x.Specification.Type +
            "[" + string.Join(",", x.Specification.Dimensions) + "]"));
        string output = dependency == null ? "Void" : "Float32[" + string.Join(",", inputs[^1].Specification.Dimensions) + "]";
        Managed(schema, "ManagedProperty", guard.ToString(), ports, output, writer =>
        {
            writer.Write(schema.Name);
            writer.Write(ports);
            if (dependency != null) writer.Write(dependency);
            foreach (var bytes in data)
            {
                writer.Write(bytes.Length);
                writer.Write(bytes.Span);
            }
        });
    }
}
