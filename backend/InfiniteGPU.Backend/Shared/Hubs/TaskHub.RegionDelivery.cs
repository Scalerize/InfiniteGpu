using InfiniteGPU.Compute.Transport;
using Microsoft.AspNetCore.SignalR;

namespace InfiniteGPU.Backend.Shared.Hubs;

public sealed partial class TaskHub
{
    [HubMethodName(DirectPacket.Open)]
    public Task<bool> OpenRegionOutput(Guid quote, Guid task, string offer) =>
        outputTransfers.OpenAsync(db, UserId, Context.ConnectionId, quote, task, offer, Context.ConnectionAborted);

    [HubMethodName(DirectPacket.Wait)]
    public Task<string?> WaitRegionOutput(Guid task) =>
        outputTransfers.WaitAsync(db, UserId, Context.ConnectionId, task, Context.ConnectionAborted);

    [HubMethodName(DirectPacket.Claim)]
    public Task<string?> ClaimRegionOutput(Guid task, Guid lease) =>
        outputTransfers.ClaimAsync(db, Worker, task, lease, Context.ConnectionAborted);

    [HubMethodName(DirectPacket.Answer)]
    public Task<bool> AnswerRegionOutput(Guid task, Guid lease, string answer) =>
        outputTransfers.AnswerAsync(db, Worker, task, lease, answer, Context.ConnectionAborted);
}
