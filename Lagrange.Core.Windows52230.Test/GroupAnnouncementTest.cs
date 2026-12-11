using System.Net;
using System.Text;
using System.Text.Json;
using Lagrange.Milky.Api;
using Lagrange.Milky.Api.Extensions;
using Lagrange.Milky.Api.Handlers.Group;
using Lagrange.Milky.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Lagrange.Core.Test.Milky;

public class GroupAnnouncementTest
{
    private const string Secret = "synthetic-secret-never-return";

    private sealed class FakeHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return respond(request, ct);
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static GroupAnnouncementService Service(FakeHttp http) => new(new HttpClient(http), _ =>
        Task.FromResult(new GroupAnnouncementService.WebCredentials(3932244601, Secret, Secret)));

    private static FakeHttp Respond(string body) => new((_, _) => Task.FromResult(Json(body)));

    [Test]
    public async Task SendReturnsExactIdAndEncodesContentForRequestedGroup()
    {
        const string id = "000000123456789012345678901234567890";
        var transport = new FakeHttp(async (request, ct) =>
        {
            Assert.That(request.RequestUri!.Scheme, Is.EqualTo("https"));
            Assert.That(request.RequestUri.Host, Is.EqualTo("web.qun.qq.com"));
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Post));
            var body = await request.Content!.ReadAsStringAsync(ct);
            Assert.That(body, Does.Contain("qid=10001"));
            Assert.That(body, Does.Contain("text=A%26B%3D%2B"));
            Assert.That(request.Content.Headers.ContentType!.MediaType, Is.EqualTo("application/x-www-form-urlencoded"));
            return Json("{\"ec\":0,\"new_fid\":\"" + id + "\"}");
        });
        using var handler = new SendGroupAnnouncementHandler(Service(transport));
        var response = await handler.HandleAsync(new() { GroupId = 10001, Content = "A&B=+", ImageUrl = "" }, default);
        using var json = JsonDocument.Parse(Serializer.JsonSerialize<MilkyApiResponse>(response));
        Assert.That(json.RootElement.GetProperty("status").GetString(), Is.EqualTo("ok"));
        Assert.That(json.RootElement.GetProperty("data").GetProperty("announcement_id").GetString(), Is.EqualTo(id));
        Assert.That(transport.Calls, Is.EqualTo(1));
    }

    [TestCase("{\"ec\":0,\"new_fid\":\"\"}")]
    [TestCase("{\"ec\":0}")]
    [TestCase("{\"ec\":5,\"new_fid\":\"looks-successful\",\"em\":\"synthetic-secret-never-return\"}")]
    [TestCase("{\"ec\":0,\"retcode\":9,\"new_fid\":\"looks-successful\"}")]
    [TestCase("{\"new_fid\":\"no-business-status\"}")]
    public async Task SendRequiresBusinessSuccessAndNonemptyId(string body)
    {
        using var handler = new SendGroupAnnouncementHandler(Service(Respond(body)));
        var result = await handler.HandleAsync(new() { GroupId = 10001, Content = "test" }, default);
        Assert.That(result.Status, Is.EqualTo("failed"));
        Assert.That(result.Retcode, Is.Not.Zero);
        Assert.That(result.Data, Is.Null);
        Assert.That(result.Message, Does.Not.Contain(Secret));
    }

    [TestCase(0, "text", null)]
    [TestCase(10001, " ", null)]
    [TestCase(10001, "text", "https://example.invalid/image")]
    public async Task InvalidSendDoesNotFetchCredentialsOrMakeRequests(long group, string text, string? image)
    {
        var transport = Respond("{}");
        using var handler = new SendGroupAnnouncementHandler(new GroupAnnouncementService(new HttpClient(transport), _ =>
            throw new AssertionException("Credentials must not be requested")));
        var result = await handler.HandleAsync(new() { GroupId = group, Content = text, ImageUrl = image }, default);
        Assert.That(result.Retcode, Is.EqualTo(-400));
        Assert.That(transport.Calls, Is.Zero);
    }

    [Test]
    public async Task GetMergesPinnedDeduplicatesAndKeepsIdsInsideRequestedGroup()
    {
        const string body = """
            {"ec":0,"feeds":[
              {"fid":"same","u":12,"pubt":100,"msg":{"text":"normal"}},
              {"fid":"another-group","qid":99999,"u":13,"pubt":101,"msg":{"text":"foreign"}},
              {"fid":"foreign-alias","group_id":99999,"u":14,"pubt":102,"msg":{"text":"foreign"}}],
             "inst":[{"fid":"same","u":12,"pubt":100,"msg":{"text":"normal"}},
              {"fid":"pinned","qid":"10001","u":"12","pubt":"103","msg":{"text":"pinned"}}]}
            """;
        var transport = new FakeHttp((request, _) =>
        {
            Assert.That(request.RequestUri!.Query, Does.Contain("qid=10001"));
            Assert.That(request.RequestUri.AbsolutePath, Does.EndWith("/get_t_list"));
            return Task.FromResult(Json(body));
        });
        using var handler = new GetGroupAnnouncementListHandler(Service(transport));
        var response = await handler.HandleAsync(new() { GroupId = 10001 }, default);
        using var json = JsonDocument.Parse(Serializer.JsonSerialize<MilkyApiResponse>(response));
        var notices = json.RootElement.GetProperty("data").GetProperty("announcements").EnumerateArray().ToArray();
        Assert.That(notices.Select(n => n.GetProperty("announcement_id").GetString()), Is.EqualTo(new[] { "same", "pinned" }));
        Assert.That(notices.All(n => n.GetProperty("group_id").GetInt64() == 10001), Is.True);
        Assert.That(notices[1].GetProperty("content").GetString(), Is.EqualTo("pinned"));
        Assert.That(json.RootElement.GetProperty("data").GetProperty("is_complete").GetBoolean(), Is.True);
    }

    [Test]
    public async Task EmptyListIsSuccessful()
    {
        using var handler = new GetGroupAnnouncementListHandler(Service(Respond("{\"ec\":0,\"feeds\":null,\"inst\":[]}")));
        var response = await handler.HandleAsync(new() { GroupId = 10001 }, default);
        Assert.That(response.Status, Is.EqualTo("ok"));
        Assert.That(((GetGroupAnnouncementListHandler.Result)response.Data!).Announcements, Is.Empty);
        Assert.That(((GetGroupAnnouncementListHandler.Result)response.Data!).IsComplete, Is.True);
    }

    [Test]
    public async Task FullFirstPagePreservesNoticesAndReportsIncomplete()
    {
        var first = Enumerable.Range(1, 20).Select(i => new
        {
            fid = "id-" + i, u = 12, pubt = i, msg = new { text = "notice" },
        });
        var pages = new Queue<string>(new[]
        {
            JsonSerializer.Serialize(new { ec = 0, feeds = first }),
            "{\"ec\":0,\"feeds\":[{\"fid\":\"saved-target-on-next-page\",\"u\":12,\"pubt\":0,\"msg\":{\"text\":\"old\"}}]}",
        });
        var transport = new FakeHttp((_, _) => Task.FromResult(Json(pages.Dequeue())));
        using var handler = new GetGroupAnnouncementListHandler(Service(transport));
        var result = await handler.HandleAsync(new() { GroupId = 10001 }, default);
        Assert.That(result.Status, Is.EqualTo("ok"));
        var data = (GetGroupAnnouncementListHandler.Result)result.Data!;
        Assert.That(data.Announcements, Has.Count.EqualTo(20));
        Assert.That(data.Announcements[0].AnnouncementId, Is.EqualTo("id-1"));
        Assert.That(data.IsComplete, Is.False);
        using var json = JsonDocument.Parse(Serializer.JsonSerialize<MilkyApiResponse>(result));
        Assert.That(json.RootElement.GetProperty("data").GetProperty("is_complete").GetBoolean(), Is.False);
        Assert.That(transport.Calls, Is.EqualTo(1));
    }

    [Test]
    public async Task AResponseFromAnotherGroupCannotBeRelabelledAsTheRequestedGroup()
    {
        using var handler = new GetGroupAnnouncementListHandler(Service(Respond("{\"ec\":0,\"group\":{\"group_id\":99999},\"feeds\":[]}")));
        var response = await handler.HandleAsync(new() { GroupId = 10001 }, default);
        Assert.That(response.Status, Is.EqualTo("failed"));
        Assert.That(response.Data, Is.Null);
    }

    [TestCase(11021L, 11021L)]
    [TestCase(-10003L, -10003L)]
    [TestCase(2147483648L, -502L)]
    public async Task RejectedBusinessCodeIsPreservedWithinIntRange(long code, long expected)
    {
        using var handler = new DeleteGroupAnnouncementHandler(Service(Respond("{\"ec\":" + code + ",\"em\":\"" + Secret + "\"}")));
        var result = await handler.HandleAsync(new() { GroupId = 10001, AnnouncementId = "id" }, default);
        Assert.That(result.Retcode, Is.EqualTo(expected));
        Assert.That(result.Message, Does.Not.Contain(Secret));
    }

    [TestCase("{\"ec\":7,\"em\":\"synthetic-secret-never-return\"}")]
    [TestCase("{\"ec\":0,\"feeds\":\"not-an-array\"}")]
    [TestCase("{\"ec\":0}")]
    public async Task InvalidListsReturnSafeMilkyErrors(string body)
    {
        using var handler = new GetGroupAnnouncementListHandler(Service(Respond(body)));
        var result = await handler.HandleAsync(new() { GroupId = 10001 }, default);
        Assert.That(result.Status, Is.EqualTo("failed"));
        Assert.That(result.Message, Does.Not.Contain(Secret));
    }

    [TestCase("{\"feeds\":[]}", true)]
    [TestCase("{\"inst\":[]}", true)]
    [TestCase("{\"feeds\":null}", false)]
    [TestCase("{}", false)]
    [TestCase("{\"ec\":11021,\"feeds\":[]}", false)]
    public async Task AListWithoutBusinessCodeRequiresAnExplicitValidArray(string body, bool success)
    {
        using var handler = new GetGroupAnnouncementListHandler(Service(Respond(body)));
        var result = await handler.HandleAsync(new() { GroupId = 10001 }, default);
        Assert.That(result.Status, Is.EqualTo(success ? "ok" : "failed"));
        if (success)
        {
            var data = (GetGroupAnnouncementListHandler.Result)result.Data!;
            Assert.That(data.Announcements, Is.Empty);
            Assert.That(data.IsComplete, Is.True);
        }
    }

    [TestCase("{\"ec\":0}", "stage=list-structure; field=feeds/inst; kind=Missing")]
    [TestCase("{\"ec\":0,\"feeds\":{\"secret\":\"synthetic-secret-never-return\"}}", "stage=list-array; field=feeds; kind=Object")]
    [TestCase("{\"ec\":0,\"feeds\":[{\"msg\":null}]}", "stage=list-message; field=msg; kind=Null")]
    [TestCase("{\"ec\":0,\"feeds\":[{\"fid\":\"id\",\"u\":12,\"pubt\":1,\"msg\":{}}]}", "stage=string; field=text; kind=Missing")]
    public async Task InvalidListDiagnosticsContainStaticFieldAndKindOnly(string body, string diagnostic)
    {
        using var handler = new GetGroupAnnouncementListHandler(Service(Respond(body)));
        var result = await handler.HandleAsync(new() { GroupId = 10001 }, default);
        Assert.That(result.Status, Is.EqualTo("failed"));
        Assert.That(result.Message, Does.Contain(diagnostic));
        Assert.That(result.Message, Does.Not.Contain(Secret));
        Assert.That(result.Data, Is.Null);
    }

    [Test]
    public async Task DeleteSendsBothGroupAndExactEscapedId()
    {
        var transport = new FakeHttp((request, _) =>
        {
            Assert.That(request.RequestUri!.AbsolutePath, Does.EndWith("/del_feed"));
            Assert.That(request.RequestUri.Query, Does.Contain("fid=000id%26qid%3D99999"));
            Assert.That(request.RequestUri.Query, Does.Contain("&qid=10001&"));
            return Task.FromResult(Json("{\"ec\":0}"));
        });
        using var handler = new DeleteGroupAnnouncementHandler(Service(transport));
        var response = await handler.HandleAsync(new() { GroupId = 10001, AnnouncementId = "000id&qid=99999" }, default);
        Assert.That(response.Status, Is.EqualTo("ok"));
        Assert.That(transport.Calls, Is.EqualTo(1));
    }

    [TestCase("{\"ec\":1,\"em\":\"synthetic-secret-never-return\"}")]
    [TestCase("{}")]
    [TestCase("<html>synthetic-secret-never-return</html>")]
    public async Task DeleteDoesNotTreatHttp200AsBusinessSuccess(string body)
    {
        using var handler = new DeleteGroupAnnouncementHandler(Service(Respond(body)));
        var result = await handler.HandleAsync(new() { GroupId = 10001, AnnouncementId = "saved-id" }, default);
        Assert.That(result.Status, Is.EqualTo("failed"));
        Assert.That(result.Message, Does.Not.Contain(Secret));
        Assert.That(result.Message, Does.Not.Contain("http"));
    }

    [Test]
    public async Task HttpRedirectFailsWithoutUsingResponseBodyOrLocation()
    {
        var transport = new FakeHttp((_, _) =>
        {
            var response = Json(Secret, HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://example.invalid/?clientkey=" + Secret);
            return Task.FromResult(response);
        });
        using var handler = new DeleteGroupAnnouncementHandler(Service(transport));
        var result = await handler.HandleAsync(new() { GroupId = 10001, AnnouncementId = "id" }, default);
        Assert.That(result.Status, Is.EqualTo("failed"));
        Assert.That(result.Message, Does.Not.Contain(Secret));
        Assert.That(transport.Calls, Is.EqualTo(1));
    }

    [Test]
    public async Task TransportExceptionsAreSanitized()
    {
        var transport = new FakeHttp((_, _) => throw new HttpRequestException("https://example.invalid/?clientkey=" + Secret));
        using var handler = new SendGroupAnnouncementHandler(Service(transport));
        var result = await handler.HandleAsync(new() { GroupId = 10001, Content = "test" }, default);
        Assert.That(result.Status, Is.EqualTo("failed"));
        Assert.That(result.Message, Is.EqualTo("QQ announcement request failed"));
    }

    [Test]
    public async Task TimeoutIsSafeAndCallerCancellationPropagates()
    {
        var timeout = new FakeHttp((_, _) => throw new TaskCanceledException(Secret));
        using var handler = new DeleteGroupAnnouncementHandler(Service(timeout));
        var response = await handler.HandleAsync(new() { GroupId = 10001, AnnouncementId = "id" }, default);
        Assert.That(response.Retcode, Is.EqualTo(-408));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await handler.HandleAsync(new() { GroupId = 10001, AnnouncementId = "id" }, cancel.Token));
    }

    [Test]
    public void GeneratedRegistrationAndSerializationIncludeAllThreeEndpoints()
    {
        var services = new ServiceCollection();
        services.AddApiHandlers();
        foreach (string name in new[] { "send_group_announcement", "get_group_announcement_list", "delete_group_announcement" })
            Assert.That(services.Any(d => Equals(d.ServiceKey, name)), Is.True, name);
        Assert.That(Serializer.JsonDeserialize<SendGroupAnnouncementHandler.Request>("{\"group_id\":10001,\"content\":\"text\",\"image_url\":\"\"}")!.GroupId, Is.EqualTo(10001));
        Assert.That(Serializer.JsonDeserialize<GetGroupAnnouncementListHandler.Request>("{\"group_id\":10001}")!.GroupId, Is.EqualTo(10001));
        Assert.That(Serializer.JsonDeserialize<DeleteGroupAnnouncementHandler.Request>("{\"group_id\":10001,\"announcement_id\":\"000id\"}")!.AnnouncementId, Is.EqualTo("000id"));
    }
}
