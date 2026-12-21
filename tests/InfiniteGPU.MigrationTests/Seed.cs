using InfiniteGPU.Backend.Data.Entities;
using Microsoft.AspNetCore.Identity;
using Task = System.Threading.Tasks.Task;

namespace InfiniteGPU.MigrationTests;

internal sealed class Seed
{
    private sealed record Credentials(string UserId, string? Password, decimal Balance, bool HasActiveKey);

    private static readonly Func<AppDbContext, string, string, CancellationToken, Task<Credentials?>> LegacyOwner =
        EF.CompileAsyncQuery((AppDbContext db, string id, string activeKey, CancellationToken ct) =>
            db.Users.AsNoTracking().Where(u => u.Id == id && u.IsActive)
                .Select(u => new Credentials(u.Id, u.PasswordHash, u.Balance,
                    u.ApiKeys.Any(k => k.IsActive && k.Key == activeKey)))
                .SingleOrDefault());

    private readonly PasswordHasher<ApplicationUser> _hasher = new();
    private readonly ApplicationUser _user = new() { Id = "legacy-requester" };
    private readonly string _password = Guid.NewGuid().ToString("N");
    private readonly string _key = $"synthetic-{Guid.NewGuid():N}";

    internal async Task LoadAsync(LocalCatalog db, bool august, CancellationToken ct)
    {
        await using var connection = await db.ConnectAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = await FixtureAsync("Legacy", ct);
        command.Parameters.Add("@passwordHash", SqlDbType.NVarChar, 512).Value = _hasher.HashPassword(_user, _password);
        command.Parameters.Add("@activeKey", SqlDbType.NVarChar, 128).Value = _key;
        await command.ExecuteNonQueryAsync(ct);
        command.Parameters.Clear();
        if (august)
        {
            command.CommandText = await FixtureAsync("August", ct);
            await command.ExecuteNonQueryAsync(ct);
        }

        // Recreate a mixed EF 8/9 deployment history in this empty, synthetic catalogue.
        command.CommandText = """
            SET NOCOUNT OFF;
            UPDATE [dbo].[__EFMigrationsHistory] SET [ProductVersion] =
                CASE WHEN [MigrationId] = N'20250930191005_Initial' THEN N'8.0.10' ELSE N'9.0.9' END;
            """;
        Require(await command.ExecuteNonQueryAsync(ct) == (august ? 12 : 9));
    }

    private static async Task<string> FixtureAsync(string file, CancellationToken ct)
    {
        var path = $"InfiniteGPU.MigrationTests.Fixtures.{file}.sql";
        await using var stream = typeof(Seed).Assembly.GetManifestResourceStream(path)
            ?? throw new FileNotFoundException(path);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(ct);
    }

    internal async Task CheckCredentialsAsync(LocalCatalog catalog, CancellationToken ct)
    {
        await using var db = catalog.Open();
        var user = await LegacyOwner(db, _user.Id, _key, ct) ?? throw new InvalidDataException("Missing requester.");
        Require(user.UserId == _user.Id && user.Balance == 124.876543m && user.HasActiveKey);
        Require(_hasher.VerifyHashedPassword(_user, user.Password!, _password) == PasswordVerificationResult.Success);
    }
}
