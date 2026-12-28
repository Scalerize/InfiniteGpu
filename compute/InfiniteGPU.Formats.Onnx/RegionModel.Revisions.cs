using InfiniteGPU.Compute.Operators;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    // One import applies to the whole ONNX graph. Keep the revision floor
    // above 21 in one place for both model export and partition planning.
    private static int ModernOpset(PortableOperation operation) => operation switch
    {
        Normalization { Kind: OperationKind.RMSNormalization } => 23,
        Attention or ProjectedSelfAttention or TransformerEncoder or Swish => 24,
        TensorBitCast => 26,
        _ => 18
    };

    /// <summary>
    /// Compatibility group for a grant that must also run on the baseline CPU.
    /// Zero is neutral. ROI and sampling have no FP32 kernel at revision 22
    /// on that runtime. Other groups may always be compiled for their own target.
    /// </summary>
    public static int CpuImportGroup(PortableOperation operation) =>
        operation is RoiPooling or RandomSample ? 21 : ModernOpset(operation) > 21 ? 22 : 0;

    public static bool RequiresCpuSplit(Region region, CancellationToken ct)
    {
        int group = 0;
        foreach (var step in region.Steps)
        {
            ct.ThrowIfCancellationRequested();
            int next = CpuImportGroup(step.Operation);
            if (next == 0) continue;
            if (group != 0 && group != next) return true;
            group = next;
        }
        return false;
    }
}
