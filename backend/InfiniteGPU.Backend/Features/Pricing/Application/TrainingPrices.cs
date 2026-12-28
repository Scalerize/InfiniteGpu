using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Pricing.Application;

internal sealed record TrainingQuoteRequest(Guid TaskId, string Source, int MaxTrainingSteps);

public interface ITrainingPrices
{
    FrozenPrice Accept(string owner, Guid taskId, string source, int steps, long memory,
        string? quoteId, decimal? maximumUsd);
}

internal sealed class TrainingPrices(Quotes quotes, IOptions<RateCard> rates, IOptions<LanguageOptions> language,
    IOptions<Inference.Application.InferenceOptions> inference, RunContext scope) : ITrainingPrices
{
    private static string Binding(string owner, Guid taskId, string source, int steps) =>
        $"training:{taskId:N}:{source}:{steps}:{owner}";

    internal QuoteDto Issue(string owner, TrainingQuoteRequest request)
    {
        Validate(request.TaskId, request.Source, request.MaxTrainingSteps);
        // File contents and the model's memory profile are only known after the user accepts.
        // Cover either CPU profile even when the operator changes the relative memory price.
        var normal = rates.Value.Compute(request.MaxTrainingSteps, 1, 0, false, false, true, request.Source);
        var large = rates.Value.Compute(request.MaxTrainingSteps, RateCard.StandardMemoryPerItem + 1,
            0, false, false, true, request.Source);
        return quotes.Issue(large.Maximum > normal.Maximum ? large : normal,
            Binding(owner, request.TaskId, request.Source, request.MaxTrainingSteps));
    }

    public FrozenPrice Accept(string owner, Guid taskId, string source, int steps, long memory,
        string? quoteId, decimal? maximumUsd)
    {
        Validate(taskId, source, steps);
        if (string.IsNullOrEmpty(quoteId) || (scope.Personal ? maximumUsd != 0 : maximumUsd is not > 0))
            throw new ArgumentException("Review the training price and set a maximum cost before starting.");
        quotes.Apply(quoteId, Binding(owner, taskId, source, steps));
        var ceiling = scope.Quote ?? throw new AdmissionException(409, "Refresh the training quote.");
        if (ceiling.Unit != "step" || ceiling.TrainingSource != source ||
            !TrainingBilling.AllowsStep(TrainingBilling.PricedDevice(ceiling), source))
            throw new AdmissionException(409, "Refresh the training quote.");
        var price = scope.PriceForTarget(ceiling.Rates.Compute(steps, memory, 0, false, false, true, source));
        scope.Ceiling = Math.Min(ceiling.Maximum, maximumUsd.Value);
        if (price.Maximum > scope.Ceiling) throw new AdmissionException(402, "The training quote exceeds your maximum cost.");
        scope.Quote = price;
        return price;
    }

    private void Validate(Guid id, string source, int steps)
    {
        if (id == Guid.Empty || source is not ("onnx" or "language") || steps < 1 ||
            steps > (source == "language" ? language.Value.MaxTrainingSteps : inference.Value.MaxTrainingSteps))
            throw new ArgumentException("Choose a valid model source, task ID and training step limit.");
    }
}
