using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Lagrange.Core;
using Lagrange.Milky.Api.Attributes;

namespace Lagrange.Milky.Api.Handlers.Group;

[ApiHandler("send_group_announcement")]
public sealed class SendGroupAnnouncementHandler : IApiHandler<SendGroupAnnouncementHandler.Request, SendGroupAnnouncementHandler.Result>, IDisposable
{
    private readonly GroupAnnouncementService _service;
    public SendGroupAnnouncementHandler(BotContext context) => _service = new(context);
    internal SendGroupAnnouncementHandler(GroupAnnouncementService service) => _service = service;

    public async ValueTask<MilkyApiResponse<Result>> HandleAsync(Request request, CancellationToken ct)
    {
        try { return new(new Result { AnnouncementId = await _service.SendAsync(request.GroupId, request.Content, request.ImageUrl, ct) }); }
        catch (AnnouncementException error) { return new(error.Retcode, error.Message); }
    }

    public void Dispose() => _service.Dispose();

    public sealed class Request
    {
        [JsonPropertyName("group_id")] public required long GroupId { get; init; }
        [JsonPropertyName("content")] public required string Content { get; init; }
        [JsonPropertyName("image_url")] public string? ImageUrl { get; init; }
    }

    public sealed class Result
    {
        [JsonPropertyName("announcement_id")] public required string AnnouncementId { get; init; }
    }
}
