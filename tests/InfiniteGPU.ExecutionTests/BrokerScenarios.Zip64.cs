using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Compute.Cluster;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios
{
    private async Task ReaderReservationsAsync()
    {
        foreach (bool redeem in new[] { false, true })
        {
            var limits = Limits();
            var group = await SeedAsync(2, zip64: true);
            await using var app = await HostAsync(limits);
            var broker = app.Services.GetRequiredService<ExecutionBroker>();
            int index = redeem ? 0 : 1;
            var lease = group.Leases[index];
            var request = new LanguageTicketRequest(lease.SubtaskId, lease.LeaseId);
            await using var db = database.Open();
            var store = new LanguageStore(db, database.Clock);
            // Change only the protocol. Retain the same user, session, device and lease.
            async Task ProtocolAsync(int value)
            {
                int changed = await db.Devices
                    .Where(d => d.Id == lease.DeviceId && d.LastConnectionId == lease.ConnectionId)
                    .ExecuteUpdateAsync(b => b.SetProperty(d => d.ProtocolVersion, value), _ct);
                Require(changed == 1);
            }

            const int prior = DecoderPlacement.Zip64Protocol - 1;
            await ProtocolAsync(prior);
            await ThrowsAsync<UnauthorizedAccessException>(() => JoinAsync(broker, lease));
            var previous = await store.AuthorizeAsync(request, lease.ProviderId, _ct);
            await ProtocolAsync(DecoderPlacement.Zip64Protocol);
            await ThrowsAsync<UnauthorizedAccessException>(() => store.ActiveAsync(previous, limits, _ct));

            await using var session = await TicketsAsync(app, group);
            var issued = await JoinAsync(broker, lease);
            var access = await store.AuthorizeAsync(request, lease.ProviderId, _ct);
            var (members, expires) = await store.ActiveAsync(access, limits, _ct);
            Require(members.Length == 2 && members.All(m => m.Assignment.Job.Model.RequiresZip64Reader));

            await ProtocolAsync(prior);
            database.Sql.Reset();
            await ThrowsAsync<UnauthorizedAccessException>(() => store.ExpiryAsync(members, _ct));
            Require(await store.MissingMemberAsync(members, _ct) == index);
            Require(database.Sql.Statements.Length == 2 && database.Sql.Statements.All(sql =>
                !sql.Contains("[ExecutionSpecJson]") && !sql.Contains("[Params]")));

            await ProtocolAsync(DecoderPlacement.Zip64Protocol);
            Require(await store.ExpiryAsync(members, _ct) == expires && await store.MissingMemberAsync(members, _ct) == -1);
            Require((await JoinAsync(broker, lease)).Ticket == issued.Ticket);
            await ProtocolAsync(prior);
            if (redeem)
            {
                await using var rejected = await session.TryConnectAsync(index, null, _ct);
                Require(rejected == null);
            }
            else await ThrowsAsync<UnauthorizedAccessException>(() => JoinAsync(broker, lease));

            await broker.StopAsync(_ct).WaitAsync(TimeSpan.FromSeconds(10), _ct);
            Require(await StateAsync(group) is { Open: 0, Completed: 0, Earnings: 0, Charges: 0 });
        }
        Console.WriteLine("PASS ZIP64 reader, unchanged connection, stale opening, ticket, control socket, renewal and restoration.");
    }
}
