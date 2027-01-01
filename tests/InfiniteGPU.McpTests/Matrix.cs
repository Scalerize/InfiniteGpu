using System.Security.Cryptography;
using InfiniteGPU.Backend;
using InfiniteGPU.Mcp;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace InfiniteGPU.McpTests;

internal static class Matrix
{
    internal static void Require(bool expected, string assertion)
    {
        if (!expected) throw new InvalidOperationException(assertion);
    }

    internal static WebApplicationBuilder FullApi(string connection)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing", ContentRootPath = AppContext.BaseDirectory, Args = [],
            ApplicationName = typeof(InfiniteGpuHost).Assembly.FullName
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddJsonFile("TestHost/appsettings.json").AddJsonFile("TestHost/host.json")
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = connection,
                ["Jwt:Key"] = RandomNumberGenerator.GetHexString(64), ["AzureStorage:ConnectionString"] = "UseDevelopmentStorage=true",
                ["Stripe:SecretKey"] = "mock", ["Stripe:WebhookSecret"] = "mock-platform",
                ["Stripe:ConnectWebhookSecret"] = "mock-connect"
            });
        builder.Logging.ClearProviders();
        InfiniteGpuHost.Register(builder);
        return builder;
    }

    internal static async Task CheckAsync()
    {
        var builder = FullApi("Server=(localdb)\\MSSQLLocalDB;Database=InfiniteGPU.McpTests;Integrated Security=true");
        await using var app = builder.Build();
        InfiniteGpuHost.Map(app);
        // Inspect the complete application's sources without starting hosted jobs or connecting to a database.
        var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().ToArray();
        var publicRoutes = new HashSet<string>();
        var mcp = new HashSet<string>();
        foreach (var endpoint in routes)
        {
            string path = endpoint.RoutePattern.RawText!.TrimEnd('/');
            bool v1 = path.StartsWith("/v1/", StringComparison.Ordinal);
            var metadata = endpoint.Metadata;
            bool apiKey = metadata.GetOrderedMetadata<IAuthorizeData>()
                .Any(m => m.AuthenticationSchemes?.Split(',').Any(s => s.Trim() == "CompletionApiKey") == true);
            bool anonymous = metadata.GetMetadata<IAllowAnonymous>() != null;
            if (path is "/mcp" or "/mcp/transfers/{id}")
            {
                Require(apiKey && !anonymous, "Missing MCP API key policy on " + path);
                foreach (var method in metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods)
                    Require(mcp.Add(method + " " + path), "Duplicate MCP transport " + path);
                continue;
            }
            if (!v1 && path is not ("/api/pricing" or "/api/tasks/network-stats"))
            {
                Require(!apiKey, "Review newly exposed API-key route " + path);
                if (anonymous)
                    Require(path is "" or "/health/live" or "/health/ready" or "/api/webhooks/stripe" ||
                        path.StartsWith("/api/auth/", StringComparison.Ordinal) ||
                        path.StartsWith("/api/acquisition/", StringComparison.Ordinal) ||
                        path.StartsWith("/api/newsletter/", StringComparison.Ordinal),
                        "Unclassified anonymous operation " + path);
                continue;
            }
            if (v1)
            {
                Require(apiKey && !anonymous, "Missing API key policy on " + path);
            }
            else Require(anonymous && !apiKey, "Unexpected public policy");
            foreach (var method in metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods)
                Require(publicRoutes.Add(method + " " + path), "Duplicate " + path);
        }
        var registry = Catalog.All.Select(op => op.Method + " " + op.Route).ToArray();
        Require(mcp.IsSupersetOf(["POST /mcp", "GET /mcp/transfers/{id}", "PUT /mcp/transfers/{id}"]),
            "Incomplete MCP transport");
        Require(publicRoutes.SetEquals(registry), "Missing or unexpected public routes. " +
            string.Join(", ", publicRoutes.Except(registry).Concat(registry.Except(publicRoutes))));
        Require(registry.Length == 28 && publicRoutes.Count == 28 && Catalog.ByName.Count == 28, "Expected 25 + 3 public operations");
        Require(Catalog.All.Count(op => op.Permission == Permission.Assigned) == 9, "Template-only key count");
        Require(routes.Any(e => e.RoutePattern.RawText == "/taskhub") &&
            routes.Any(e => e.RoutePattern.RawText?.TrimEnd('/') == "/api/studios"),
            "Missing private controls");
        Console.WriteLine($"PASS T1.5 full host, {routes.Length} route endpoints inspected, 25 key routes incl. 9 assigned + 3 public.");
    }
}
