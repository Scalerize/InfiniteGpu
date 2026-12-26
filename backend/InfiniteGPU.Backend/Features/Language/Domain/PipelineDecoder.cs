using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.Backend.Features.Language.Domain;

/// <summary>A validated pipeline can supply the pinned decoder directly. Keep its original
/// prompt allowance and price profile when selecting another execution strategy.</summary>
internal sealed record PipelineDecoder(HubRevision Model, int PromptLimit, DecoderPreference? Preference);

internal static class DecoderPricing
{
    internal static FrozenPrice Inference(this LanguagePlanDto plan, RateCard rates, int generated,
        PipelineDecoder? pipeline = null)
    {
        int count = plan.SequenceCount;
        int inputs = pipeline?.PromptLimit ?? checked(plan.ContextTokens * count);
        long memory = pipeline == null ? plan.Stages.Sum(s => s.PeakBytes) :
            checked(plan.Stages.Max(s => s.PeakBytes) * count);
        return rates.Tokens(inputs, checked(generated * count), memory, cpuOnly: pipeline != null);
    }
}
