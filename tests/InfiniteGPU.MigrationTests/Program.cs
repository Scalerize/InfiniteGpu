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
await PreserveTemplatesAsync(ct);
await PreservePersonalAsync(false, ct);
await PreservePersonalAsync(true, ct);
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
    await CheckHistoryAsync(db, count, ReleaseCount, cancellation);
    await seed.CheckCredentialsAsync(db, cancellation);
    await Checks.ReleaseAsync(db, cancellation);
    await Checks.IndexEnforcementAsync(db, cancellation);

    await ApplyScriptAsync(db, script, cancellation);
    await MigrateAsync(db, Release, cancellation);
    after.Validate(await DataSnapshot.ReadAsync(db, cancellation), exact: true);
    await CheckHistoryAsync(db, count, ReleaseCount, cancellation);
    Console.WriteLine($"OK {original}: {before.Tables} populated tables, {before.Rows} rows, {before.Cells} cells unchanged, " +
        "password verified, API key and balances preserved, indexes and repeat runs checked.");
}

async Task PreservePersonalAsync(bool decoder, CancellationToken cancellation)
{
    await using var db = new LocalCatalog();
    await db.CreateAsync(cancellation);
    await MigrateAsync(db, August, cancellation);
    var seed = new Seed();
    await seed.LoadAsync(db, true, cancellation);
    var from = decoder ? Decoder : Personal;
    await MigrateAsync(db, from, cancellation);
    await CheckHistoryAsync(db, 12, decoder ? 18 : 17, cancellation);
    var before = await DataSnapshot.ReadAsync(db, cancellation);
    await ApplyScriptAsync(db, script, cancellation);
    var after = await DataSnapshot.ReadAsync(db, cancellation);
    before.Validate(after);
    Require(after.Tables == before.Tables + 5 && after.Rows == before.Rows &&
        after.Cells == before.Cells + 7 * before.RowCount("Tasks") + before.RowCount("RequestTemplates") +
            3 * before.RowCount("Subtasks") + (decoder ? 0 : before.RowCount("ExecutionPlans")));
    await Checks.ReleaseAsync(db, cancellation);
    await using var connection = await db.ConnectAsync(cancellation);
    await using var command = connection.CreateCommand();
    command.CommandText = """
        UPDATE TOP (1) dbo.ExecutionPlans
        SET MediaDecoderJson = N'{"data":"' + REPLICATE(CAST(N'λ' AS nvarchar(max)), 5000) + N'"}';
        UPDATE TOP (1) dbo.Subtasks
        SET ActivationOfferJson = N'{"active":true}', PendingActivationId = NEWID(), DirectActivationId = NEWID();
        """;
    Require(await command.ExecuteNonQueryAsync(cancellation) == 2);
    var active = await DataSnapshot.ReadAsync(db, cancellation);
    await ApplyScriptAsync(db, script, cancellation);
    await MigrateAsync(db, Release, cancellation);
    active.Validate(await DataSnapshot.ReadAsync(db, cancellation), exact: true);
    await CheckHistoryAsync(db, 12, ReleaseCount, cancellation);
    Console.WriteLine($"OK {from} -> {Release}. Existing plans, active decoder and pending transfers preserved on replay.");
}

async Task PreserveTemplatesAsync(CancellationToken cancellation)
{
    await using var db = new LocalCatalog();
    await db.CreateAsync(cancellation);
    await MigrateAsync(db, August, cancellation);
    var seed = new Seed();
    await seed.LoadAsync(db, true, cancellation);
    await MigrateAsync(db, Templates, cancellation);
    await CheckHistoryAsync(db, 12, 14, cancellation);
    var before = await DataSnapshot.ReadAsync(db, cancellation);

    await ApplyScriptAsync(db, script, cancellation);
    var after = await DataSnapshot.ReadAsync(db, cancellation);
    before.Validate(after);
    var addedCells = before.RowCount("RequestTemplates") + 8 * before.RowCount("Tasks") + before.RowCount("Devices") + before.RowCount("ExecutionPlans") +
        3 * before.RowCount("Subtasks");
    Require(after.Tables == before.Tables + 9 && after.Cells == before.Cells + addedCells && after.Rows == before.Rows);
    await CheckHistoryAsync(db, 12, ReleaseCount, cancellation);
    await seed.CheckCredentialsAsync(db, cancellation);
    await Checks.ReleaseAsync(db, cancellation);
    await Checks.NewsletterAsync(db, cancellation);

    var pending = await DataSnapshot.ReadAsync(db, cancellation);
    await ApplyScriptAsync(db, script, cancellation);
    await MigrateAsync(db, Release, cancellation);
    pending.Validate(await DataSnapshot.ReadAsync(db, cancellation), exact: true);
    await CheckHistoryAsync(db, 12, ReleaseCount, cancellation);
    Console.WriteLine($"OK {Templates} -> {Release}. No enrollment of existing accounts. " +
        "Pending registrations, suppressed contacts and consent preserved on replay.");
}
