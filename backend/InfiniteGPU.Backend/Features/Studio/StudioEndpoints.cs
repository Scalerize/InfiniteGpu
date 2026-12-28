using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Studio;
using InfiniteGPU.Backend.Features.Templates.Application;

namespace InfiniteGPU.Backend.Features.Templates.Web;

public static partial class ProgrammaticAccess
{
    private static void MapStudio(RouteGroupBuilder app)
    {
        app.MapPost("/account/deletion-requests", (HttpContext http, ReviewInbox inbox, CancellationToken ct) =>
            inbox.RequestDeletionAsync(Owner(http), ct)).WithMetadata(new Mutation("RequestDeletion"));
        var group = app.MapGroup("/studios");
        group.MapGet("", (HttpContext http, StudioService studio, CancellationToken ct) =>
            studio.ListAsync(Owner(http), ct));
        group.MapPost("", (HttpContext http, EditTemplate request, ManageTemplates editor, CancellationToken ct) =>
            editor.EditAsync(Owner(http), null, request with { Kind = TemplateKind.Studio }, ct))
            .WithMetadata(new Mutation("CreateStudio"));
        var item = group.MapGroup("/{id:guid}");
        item.MapGet("", (HttpContext http, Guid id, StudioService studio, CancellationToken ct) =>
            studio.GetAsync(Owner(http), id, ct));
        item.MapPatch("", (HttpContext http, Guid id, EditTemplate request, ManageTemplates editor, CancellationToken ct) =>
            editor.EditAsync(Owner(http), id, request with { Kind = TemplateKind.Studio }, ct))
            .WithMetadata(new Mutation("EditStudio"));
        item.MapPost("/state", (HttpContext http, Guid id, StudioChange change, StudioService studio, CancellationToken ct) =>
            studio.ChangeAsync(Owner(http), id, change, ct)).WithMetadata(new Mutation("ChangeStudio"));
        item.MapPost("/conversations", (HttpContext http, Guid id, ConversationChange request, StudioService studio, CancellationToken ct) =>
            studio.CreateAsync(Owner(http), id, request, ct)).WithMetadata(new Mutation("CreateConversation"));
        var thread = item.MapGroup("/conversations/{conversation:guid}");
        thread.MapPatch("", (HttpContext http, Guid id, Guid conversation, ConversationChange request, StudioService studio, CancellationToken ct) =>
            studio.UpdateAsync(Owner(http), id, conversation, request, ct)).WithMetadata(new Mutation("ChangeConversation"));
        thread.MapGet("", (HttpContext http, Guid id, Guid conversation, StudioService studio, CancellationToken ct) =>
            studio.HistoryAsync(Owner(http), id, conversation, ct));
        thread.MapPost("/quote", (HttpContext http, Guid id, Guid conversation, StudioRequest request, StudioService studio, CancellationToken ct) =>
            studio.SubmitAsync(Owner(http), id, conversation, request, true, ct));
        thread.MapPost("/turns", (HttpContext http, Guid id, Guid conversation, StudioRequest request, StudioService studio, CancellationToken ct) =>
            studio.SubmitAsync(Owner(http), id, conversation, request, false, ct)).WithMetadata(new Mutation("StudioRun"));
        thread.MapGet("/turns/{task:guid}", async (HttpContext http, Guid id, Guid conversation, Guid task,
            StudioService studio, RunResults results, CancellationToken ct) =>
        {
            await studio.CheckAsync(Owner(http), id, conversation, task, ct);
            return await results.ReadAsync(Owner(http), task, 0, ct);
        });
        thread.MapPost("/turns/{task:guid}/report", (HttpContext http, Guid id, Guid conversation, Guid task,
            ReviewInbox inbox, CancellationToken ct) =>
            inbox.ReportAsync(Owner(http), id, conversation, task, ct)).WithMetadata(new Mutation("ReportStudioContent"));
        thread.MapPost("/turns/{task:guid}/cancel", async (HttpContext http, Guid id, Guid conversation, Guid task,
            StudioService studio, RunResults results, CancellationToken ct) =>
        {
            await studio.CheckAsync(Owner(http), id, conversation, task, ct);
            return await results.CancelAsync(Owner(http), task, ct);
        }).WithMetadata(new Mutation("CancelStudioRun"));
    }
}
