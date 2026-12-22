using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace InfiniteGPU.Backend.Features.Inference.Endpoints;

public static class InferenceExtensions
{
    public static IServiceCollection AddInference(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetRequiredSection("Inference");
        services.AddOptions<InferenceOptions>().Bind(section)
            .Bind(configuration.GetSection("TaskLimits:Inference"))
            .Bind(configuration.GetSection("TaskLimits:Onnx"))
            .ValidateDataAnnotations().ValidateOnStart();
        services.TryAddScoped<RunContext>();
        services.TryAddScoped<OnnxRuns>();
        services.TryAddScoped<TemplateStore>();
        services.TryAddScoped<IModelUploads, ModelUploadStore>();
        services.TryAddScoped<ApiKeyAuthenticationService>();
        return services;
    }
}
