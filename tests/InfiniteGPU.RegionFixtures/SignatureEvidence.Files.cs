using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;

namespace InfiniteGPU.TestHost;

public sealed partial class SignatureEvidence
{
    // Only the synthetic payload is included in the hash. Filenames never enter the evidence.
    public void TensorFile(LibrarySchema schema, byte[] result)
    {
        if (_ids.Count == 0) return;
        var command = AtenOperations.FileCommand(schema) ?? throw new InvalidDataException();
        bool saving = command == TensorFileCommand.SaveTensor;
        Managed(schema, "ManagedControl", command.ToString(), saving ? "Float32[2x3]" : "UInt8[24]",
            saving ? "Archive" : "Float32[6]", writer =>
            {
                writer.Write((int)command);
                writer.Write(result);
            });
    }
}
