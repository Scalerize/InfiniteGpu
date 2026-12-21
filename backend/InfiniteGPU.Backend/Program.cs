using DotNetEnv;
using InfiniteGPU.Backend;
using InfiniteGPU.Backend.Data;
using Microsoft.EntityFrameworkCore;

// Environment variables provided by the host always take precedence. Never search ancestor directories.
if (Environment.GetEnvironmentVariable("INFINITEGPU_LOAD_LOCAL_ENV") == "1" &&
    Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") == "Development")
    Env.NoClobber().Load(Path.Combine(Directory.GetCurrentDirectory(), ".env"));

var builder = WebApplication.CreateBuilder(args);
InfiniteGpuHost.Register(builder);
var app = builder.Build();

// Production has no DDL permissions. Apply reviewed migration scripts with a separate deployment identity.
if (app.Environment.IsDevelopment() && app.Configuration.GetValue<bool>("Database:ApplyMigrationsOnStartup"))
{
    using var scope = app.Services.CreateScope();
    var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await dbContext.Database.MigrateAsync();
}

InfiniteGpuHost.Map(app);
app.Run();
