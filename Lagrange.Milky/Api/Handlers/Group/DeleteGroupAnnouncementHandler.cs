using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Lagrange.Core;
using Lagrange.Milky.Api.Attributes;

namespace Lagrange.Milky.Api.Handlers.Group;

[ApiHandler("delete_group_announcement")]
public sealed class DeleteGroupAnnouncementHandler : INoResultApiHandler<DeleteGroupAnnouncementHandler.Request>, IDisposable
{
    private readonly GroupAnnouncementService _service;
    public DeleteGroupAnnouncementHandler(BotContext context) => _service = new(context);
    internal DeleteGroupAnnouncementHandler(GroupAnnouncementService service) => _service = service;

    public async ValueTask<MilkyApiResponse> HandleAsync(Request request, CancellationToken ct)
    {
        try { await _service.DeleteAsync(request.GroupId, request.AnnouncementId, ct); return new(); }
        catch (AnnouncementException error) { return new(error.Retcode, error.Message); }
    }

    public void Dispose() => _service.Dispose();

    public sealed class Request
    {
        [JsonPropertyName("group_id")] public required long GroupId { get; init; }
        [JsonPropertyName("announcement_id")] public required string AnnouncementId { get; init; }
    }
}
