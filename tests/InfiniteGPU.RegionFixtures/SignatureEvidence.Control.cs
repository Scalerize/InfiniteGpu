using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;

namespace InfiniteGPU.TestHost;

public sealed partial class SignatureEvidence
{
    public void Control(LibrarySchema schema, ControlCall request, ControlState result)
    {
        if (_ids.Count == 0) return;
        if (AtenOperations.ControlKind(schema) != request.Operation)
            throw new InvalidDataException("A control result belongs to a different operation.");
        string input = request.Enabled.HasValue ? "Bool" : request.Seed.HasValue ? "Int64" : "Generator";
        Managed(schema, "ManagedControl", request.Operation.ToString(), input, "State", writer =>
        {
            writer.Write(result.Seed);
            writer.Write(result.Position);
            writer.Write(result.Gradients);
        });
    }
}
