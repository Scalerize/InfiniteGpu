using InfiniteGPU.Backend.Features.Templates.Web;
using InfiniteGPU.Mcp;
using InfiniteGPU.Backend.Features.Newsletter.Web;
using InfiniteGPU.Backend.Features.Acquisition;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Features.Availability;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.Identity;
using Azure.Storage.Blobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;
using System.Text.Json.Serialization;
using FluentValidation;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Shared.Options;
using InfiniteGPU.Backend.Shared.Services;
using InfiniteGPU.Backend.Features.Auth.Endpoints;
using InfiniteGPU.Backend.Features.Tasks.Endpoints;
using InfiniteGPU.Backend.Features.Inference.Endpoints;
using InfiniteGPU.Backend.Features.Finance.Endpoints;
using InfiniteGPU.Backend.Features.Subtasks.Endpoints;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Backend.Features.Dispatch;
using InfiniteGPU.Backend.Features.Language.Web;
using InfiniteGPU.Backend.Features.OpenAI.Endpoints;
using InfiniteGPU.Backend.Features.Finance;

namespace InfiniteGPU.Backend;

/// <summary>Registers services and maps the HTTP pipeline independently of process startup.</summary>
public static class InfiniteGpuHost
{
    public static void Register(WebApplicationBuilder builder)
    {
        // Add services to the container.
        builder.Services.Configure<FrontendOptions>(builder.Configuration.GetSection("Frontend"));

        builder.Services.AddNetworkStatistics(builder.Configuration);
        builder.Services.AddNewsletter(builder.Configuration);
        builder.Services.AddAcquisition(builder.Configuration);
        builder.Services.AddAvailability();
        IncomingRequests.Register(builder.Services, builder.Configuration);

        builder.Services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(opt =>
        {
            opt.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });

        // Database
        builder.Services.AddDbContext<AppDbContext>(options =>
            options.UseSqlServer(
                builder.Configuration.GetConnectionString("DefaultConnection"),
                sqlServerOptions => sqlServerOptions.EnableRetryOnFailure(
                    maxRetryCount: 5,
                    maxRetryDelay: TimeSpan.FromSeconds(30),
                    errorNumbersToAdd: null)));

        // Identity
        builder.Services.AddIdentity<ApplicationUser, IdentityRole>(options =>
        {
            options.Password.RequireDigit = true;
            options.Password.RequiredLength = 8;
            options.Password.RequireNonAlphanumeric = true;
            options.Password.RequireUppercase = true;
            options.Password.RequireLowercase = true;
            options.User.RequireUniqueEmail = true;
        })
        .AddEntityFrameworkStores<AppDbContext>()
        .AddDefaultTokenProviders();

        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(options =>
        {
            options.SwaggerDoc("v1", new OpenApiInfo
            {
                Title = "InfiniteGPU API",
                Version = "v1",
                Description = "API surface for InfiniteGPU backend services."
            });

            options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
            {
                Name = "Authorization",
                Description = "JWT Authorization header using the Bearer scheme. Example: \"Authorization: Bearer {token}\"",
                In = ParameterLocation.Header,
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT"
            });

            options.AddSecurityRequirement(new OpenApiSecurityRequirement
            {
                {
                    new OpenApiSecurityScheme
                    {
                        Reference = new OpenApiReference
                        {
                            Type = ReferenceType.SecurityScheme,
                            Id = "Bearer"
                        }
                    },
                    Array.Empty<string>()
                }
            });
        });

        builder.Services.AddSessionAuthentication();
        builder.Services.AddAuthorization();

        builder.Services.AddScoped<RunContext>();
        builder.Services.AddOptions<RateCard>().BindConfiguration("Pricing")
            .Validate(card => card.Valid(), "Invalid pricing settings.").ValidateOnStart();
        builder.Services.AddAuthHandlers();
        builder.Services.AddSubtaskHandlers();
        builder.Services.AddTaskHandlers();

        // FluentValidation
        builder.Services.AddValidatorsFromAssemblyContaining<Program>();

        // SignalR
        builder.Services.AddSignalR(options => options.AddFilter<SessionAuthentication.SessionFilter>());

        builder.Services.AddOptions<AzureStorageOptions>()
            .Bind(builder.Configuration.GetSection("AzureStorage"))
            .ValidateDataAnnotations()
            .Validate(options => !string.IsNullOrWhiteSpace(options.ConnectionString), "Azure storage connection string must be provided.");

        builder.Services.Configure<ResendEmailOptions>(builder.Configuration.GetSection("Resend"));

        // Application services
        builder.Services.AddSingleton(sp =>
        {
            var storageOptions = sp.GetRequiredService<IOptions<AzureStorageOptions>>().Value;
            return new BlobServiceClient(storageOptions.ConnectionString);
        });

        builder.Services.AddScoped<ITaskUploadUrlService, TaskUploadUrlService>();
        builder.Services.AddScoped<IExecutionPlanService, ExecutionPlanService>();
        builder.Services.AddScoped<IDistributedTrainingService, DistributedTrainingService>();
        builder.Services.AddSingleton<InfiniteGPU.Backend.Features.Artifacts.Infrastructure.TaskArtifactStorage>();
        builder.Services.AddScoped<InfiniteGPU.Backend.Features.Artifacts.Infrastructure.RequesterCleanup>();
        builder.Services.AddHostedService<InfiniteGPU.Backend.Features.Artifacts.Infrastructure.RequesterCleanupWorker>();
        builder.Services.AddScoped<ITaskResourceEstimator, TaskResourceEstimator>();
        builder.Services.AddDispatch(builder.Configuration);
        builder.Services.AddFinance(builder.Configuration);
        builder.Services.AddLanguage(builder.Configuration);
        builder.Services.AddInference(builder.Configuration);
        builder.Services.AddProgrammaticAccess(builder.Configuration);
        builder.Services.AddOpenAiCompatibility(builder.Configuration);
        builder.Services.AddPublicMcp();
        builder.Services.AddHttpClient<IEmailSender, ResendEmailSender>()
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                MaxResponseDrainSize = 0,
                ActivityHeadersPropagator = null
            });
    }

    public static void Map(WebApplication app)
    {
        if (app.Environment.IsDevelopment())
        {
            app.UseSwagger();
            app.UseSwaggerUI(options =>
            {
                options.SwaggerEndpoint("/swagger/v1/swagger.json", "InfiniteGPU API v1");
                options.RoutePrefix = "swagger";
            });
        }

        IncomingRequests.Use(app);
        app.ProtectPublicMcp();
        app.UseRouting();
        app.UseCors();
        app.UseRateLimiter();
        app.UseWebSockets();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseStaticFiles();

        app.MapAuthEndpoints();
        app.MapTaskEndpoints();
        app.MapNetworkStatistics();
        app.MapNewsletter();
        app.MapAcquisition();
        app.MapAvailability();
        app.MapLanguageEndpoints();
        app.MapProviderSubtaskEndpoints();
        app.MapFinanceEndpoints();
        app.MapStripeWebhookEndpoints();
        app.MapOpenAiCompatibility();
        app.MapProgrammaticAccess();
        app.MapPublicMcp();

        app.MapHub<TaskHub>("/taskhub", options => options.CloseOnAuthenticationExpiration = true);
    }
}
