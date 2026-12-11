using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Lagrange.Core;
using Lagrange.Milky.Api.Attributes;

namespace Lagrange.Milky.Api.Handlers.Group;

[ApiHandler("get_group_announcement_list")]
public sealed class GetGroupAnnouncementListHandler : IApiHandler<GetGroupAnnouncementListHandler.Request, GetGroupAnnouncementListHandler.Result>, IDisposable
{
    private readonly GroupAnnouncementService _service;
    public GetGroupAnnouncementListHandler(BotContext context) => _service = new(context);
    internal GetGroupAnnouncementListHandler(GroupAnnouncementService service) => _service = service;

    public async ValueTask<MilkyApiResponse<Result>> HandleAsync(Request request, CancellationToken ct)
    {
        try
        {
            var (announcements, isComplete) = await _service.GetAsync(request.GroupId, ct);
            return new(new Result { Announcements = announcements, IsComplete = isComplete });
        }
        catch (AnnouncementException error) { return new(error.Retcode, error.Message); }
    }

    public void Dispose() => _service.Dispose();

    public sealed class Request
    {
        [JsonPropertyName("group_id")] public required long GroupId { get; init; }
    }

    public sealed class Result
    {
        [JsonPropertyName("announcements")] public required IReadOnlyList<GroupAnnouncement> Announcements { get; init; }
        [JsonPropertyName("is_complete")] public required bool IsComplete { get; init; }
    }
}
