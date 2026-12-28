using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;

namespace InfiniteGPU.TestHost;

public sealed partial class SignatureEvidence
{
    // Do not write diagnostic payloads to the evidence file or the digest.
    public void SenderOutput(LibrarySchema schema, int writes)
    {
        if (_ids.Count == 0) return;
        var kind = AtenOperations.DiagnosticKind(schema) ?? throw new InvalidDataException();
        Managed(schema, "ManagedControl", kind, "String", "None", writer =>
        {
            writer.Write(kind);
            writer.Write(writes);
        });
    }
}
