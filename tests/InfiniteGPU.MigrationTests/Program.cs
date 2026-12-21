using InfiniteGPU.MigrationTests;
using static InfiniteGPU.MigrationTests.MigrationChain;

using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(6));
var ct = limit.Token;
var script = await ReviewedScriptAsync();
if (args is ["--script", var destination])
{
    await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    await using var writer = new StreamWriter(target, new System.Text.UTF8Encoding(false));
    await writer.WriteAsync(script.AsMemory(), ct);
    await writer.FlushAsync(ct);
    Console.WriteLine("SQL script generated offline. No database was opened.");
    return;
}
if (args.Length != 0) throw new ArgumentException("Expected no arguments or --script <new-file>.");
await PreserveAsync(false, ct);
await PreserveAsync(true, ct);
await ConflictScenarios.RunAsync(script, ct);
Console.WriteLine("All migration scenarios passed. Only disposable SQL Server LocalDB catalogues were used.");

async Task PreserveAsync(bool august, CancellationToken cancellation)
{
    var original = august ? August : Deployed;
    var count = august ? 12 : 9;
    await using var db = new LocalCatalog();
    await db.CreateAsync(cancellation);
    await MigrateAsync(db, original, cancellation);
    var seed = new Seed();
    await seed.LoadAsync(db, august, cancellation);
    await CheckHistoryAsync(db, count, count, cancellation);
    var before = await DataSnapshot.ReadAsync(db, cancellation);
    Require(before.Tables == (august ? 22 : 19) && before.AllPopulated);

    if (august) await MigrateAsync(db, Release, cancellation);
    else await ApplyScriptAsync(db, script, cancellation);
    var after = await DataSnapshot.ReadAsync(db, cancellation);
    before.Validate(after);
    await CheckHistoryAsync(db, count, 13, cancellation);
    await seed.CheckCredentialsAsync(db, cancellation);
    await Checks.ReleaseAsync(db, cancellation);
    await Checks.IndexEnforcementAsync(db, cancellation);

    await ApplyScriptAsync(db, script, cancellation);
    await MigrateAsync(db, Release, cancellation);
    after.Validate(await DataSnapshot.ReadAsync(db, cancellation), exact: true);
    await CheckHistoryAsync(db, count, 13, cancellation);
    Console.WriteLine($"OK {original}: {before.Tables} populated tables, {before.Rows} rows, {before.Cells} cells unchanged, " +
        "password verified, API key and balances preserved, indexes and repeat runs checked.");
}
