using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Lagrange.Core;
using Lagrange.Core.Common.Interface;

namespace Lagrange.Milky.Api.Handlers.Group;

// QQ web credentials live only in this service. Never include an HTTP exception,
// request URI, response body or QQ error text in an outward-facing exception.
internal sealed class GroupAnnouncementService : IDisposable
{
    private const string Domain = "qun.qq.com";
    private const string WebRoot = "https://web.qun.qq.com/cgi-bin/announce/";
    private readonly HttpClient _http;
    private readonly Func<CancellationToken, Task<WebCredentials>> _getCredentials;
    private readonly SemaphoreSlim _credentialLock = new(1, 1);
    private WebCredentials? _credentials;
    private DateTimeOffset _credentialsExpire;

    internal GroupAnnouncementService(BotContext context)
    {
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        _getCredentials = ct => FetchCredentialsAsync(context, ct);
    }

    internal GroupAnnouncementService(HttpClient http, Func<CancellationToken, Task<WebCredentials>> credentials)
    {
        _http = http;
        _getCredentials = credentials;
    }

    internal Task<string> SendAsync(long groupId, string content, string? imageUrl, CancellationToken ct) => RunAsync(async token =>
    {
        ValidateGroup(groupId);
        if (string.IsNullOrWhiteSpace(content)) throw new AnnouncementException(-400, "Announcement content is required");
        if (!string.IsNullOrEmpty(imageUrl)) throw new AnnouncementException(-400, "Announcement images are not supported");
        var credentials = await CredentialsAsync(token);
        string bkn = Csrf(credentials.Skey);
        using var request = new HttpRequestMessage(HttpMethod.Post, WebRoot + "add_qun_notice?bkn=" + bkn);
        request.Headers.UserAgent.ParseAdd("Dalvik/2.1.0 (Linux; U; Android 7.1.2; PCRT00 Build/N2G48H)");
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["qid"] = Number(groupId), ["bkn"] = bkn, ["text"] = content,
            ["pinned"] = "0", ["type"] = "1",
            ["settings"] = "{\"is_show_edit_card\":0,\"tip_window_type\":1,\"confirm_required\":1}",
        });
        using var response = await SendQQAsync(request, credentials, token);
        using var document = await ReadResponseAsync(response, token);
        CheckBusinessResult(document.RootElement);
        return RequiredString(document.RootElement, "new_fid");
    }, ct);

    internal Task<(IReadOnlyList<GroupAnnouncement> Announcements, bool IsComplete)> GetAsync(long groupId, CancellationToken ct) => RunAsync<(IReadOnlyList<GroupAnnouncement>, bool)>(async token =>
    {
        ValidateGroup(groupId);
        var credentials = await CredentialsAsync(token);
        using var request = new HttpRequestMessage(HttpMethod.Get, WebRoot + "get_t_list?bkn=" + Csrf(credentials.Skey)
            + "&qid=" + Number(groupId) + "&ft=23&ni=1&i=1&log_read=1&platform=1&s=-1&n=20");
        using var response = await SendQQAsync(request, credentials, token);
        using var document = await ReadResponseAsync(response, token);
        var root = document.RootElement;
        bool hasBusinessCode = CheckBusinessResult(root, requireCode: false);
        if (root.TryGetProperty("group", out var group))
        {
            if (group.ValueKind != JsonValueKind.Object) throw InvalidResponse("list-group", "group", group.ValueKind);
            if (RequiredInteger(group, "group_id") != groupId)
                throw new AnnouncementException(-502, "QQ announcement response group differs");
        }
        var announcements = new List<GroupAnnouncement>();
        bool hasList = false;
        bool hasArray = false;
        bool isComplete = true;
        foreach (string key in new[] { "feeds", "inst" })
        {
            if (!root.TryGetProperty(key, out var feeds)) continue;
            hasList = true;
            if (feeds.ValueKind == JsonValueKind.Null) continue;
            if (feeds.ValueKind != JsonValueKind.Array) throw InvalidResponse("list-array", key, feeds.ValueKind);
            hasArray = true;
            // A full first page cannot establish absence of an ID. Return its
            // positive matches while telling callers completeness is unknown.
            if (key == "feeds" && feeds.GetArrayLength() >= 20)
                isComplete = false;
            foreach (var feed in feeds.EnumerateArray())
            {
                // IDs are scoped by the requested group, never looked up globally.
                if (feed.ValueKind != JsonValueKind.Object) throw InvalidResponse("list-item", key, feed.ValueKind);
                if (feed.TryGetProperty("qid", out var qid) && ReadInteger(qid, "qid") != groupId) continue;
                if (feed.TryGetProperty("group_id", out var gid) && ReadInteger(gid, "group_id") != groupId) continue;
                if (!feed.TryGetProperty("msg", out var message)) throw InvalidResponse("list-message", "msg");
                if (message.ValueKind != JsonValueKind.Object) throw InvalidResponse("list-message", "msg", message.ValueKind);
                announcements.Add(new GroupAnnouncement
                {
                    AnnouncementId = RequiredString(feed, "fid"), GroupId = groupId,
                    UserId = RequiredInteger(feed, "u"), Time = RequiredInteger(feed, "pubt"),
                    Content = RequiredString(message, "text", allowEmpty: true),
                });
            }
        }
        if (!hasList) throw InvalidResponse("list-structure", "feeds/inst");
        // Only this read-only endpoint permits an omitted business status, and
        // only with an explicit valid array. Empty/unrecognised objects fail.
        if (!hasBusinessCode && !hasArray) throw InvalidResponse("list-structure", "feeds/inst", JsonValueKind.Null);
        return (announcements.DistinctBy(x => x.AnnouncementId, StringComparer.Ordinal).ToArray(), isComplete);
    }, ct);

    internal async Task DeleteAsync(long groupId, string announcementId, CancellationToken ct)
    {
        await RunAsync(async token =>
        {
            ValidateGroup(groupId);
            if (string.IsNullOrWhiteSpace(announcementId)) throw new AnnouncementException(-400, "Announcement ID is required");
            var credentials = await CredentialsAsync(token);
            using var request = new HttpRequestMessage(HttpMethod.Get, WebRoot + "del_feed?fid="
                + Uri.EscapeDataString(announcementId) + "&qid=" + Number(groupId)
                + "&bkn=" + Csrf(credentials.Skey) + "&ft=23&op=1");
            using var response = await SendQQAsync(request, credentials, token);
            using var document = await ReadResponseAsync(response, token);
            CheckBusinessResult(document.RootElement);
            return true;
        }, ct);
    }

    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        try { return await operation(deadline.Token); }
        catch (AnnouncementException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (OperationCanceledException) { throw new AnnouncementException(-408, "QQ announcement request timed out"); }
        catch (Exception) { throw new AnnouncementException(-502, "QQ announcement request failed"); }
    }

    private async Task<WebCredentials> CredentialsAsync(CancellationToken ct)
    {
        await _credentialLock.WaitAsync(ct);
        try
        {
            if (_credentials != null && DateTimeOffset.UtcNow < _credentialsExpire) return _credentials;
            var credentials = await _getCredentials(ct);
            if (credentials.Uin <= 0 || string.IsNullOrEmpty(credentials.Skey) || string.IsNullOrEmpty(credentials.Pskey))
                throw new AnnouncementException(-401, "QQ web authentication unavailable");
            _credentials = credentials;
            _credentialsExpire = DateTimeOffset.UtcNow.AddMinutes(10);
            return credentials;
        }
        finally { _credentialLock.Release(); }
    }

    private async Task<WebCredentials> FetchCredentialsAsync(BotContext context, CancellationToken ct)
    {
        var (key, _) = await context.FetchClientKey().WaitAsync(ct);
        if (string.IsNullOrEmpty(key)) throw new AnnouncementException(-401, "QQ web authentication unavailable");
        const string jump = "https%3A%2F%2Fh5.qzone.qq.com%2Fqqnt%2Fqzoneinpcqq%2Ffriend%3Frefresh%3D0%26clientuin%3D0%26darkMode%3D0&keyindex=19&random=2599";
        var uri = new Uri("https://ssl.ptlogin2.qq.com/jump?ptlang=1033&clientuin=" + Number(context.BotUin)
            + "&clientkey=" + Uri.EscapeDataString(key) + "&u1=" + jump);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        // The jump response sets the QQ cookies. Do not follow its Location or
        // forward any credentials to another origin, including an HTTP downgrade.
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        int status = (int)response.StatusCode;
        if (!(response.IsSuccessStatusCode || status is 301 or 302 or 303 or 307 or 308))
            throw new AnnouncementException(-401, "QQ web authentication unavailable");
        var cookies = new CookieContainer();
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (string value in values) cookies.SetCookies(uri, value);
        string? skey = cookies.GetCookies(new Uri("https://web.qun.qq.com/"))["skey"]?.Value;
        if (string.IsNullOrEmpty(skey)) throw new AnnouncementException(-401, "QQ web authentication unavailable");
        var pskeys = await context.FetchCookies(Domain).WaitAsync(ct);
        if (!pskeys.TryGetValue(Domain, out string? pskey) || string.IsNullOrEmpty(pskey))
            throw new AnnouncementException(-401, "QQ web authentication unavailable");
        return new WebCredentials(context.BotUin, skey, pskey);
    }

    private async Task<HttpResponseMessage> SendQQAsync(HttpRequestMessage request, WebCredentials credentials, CancellationToken ct)
    {
        request.Headers.Add("Cookie", "p_uin=o" + Number(credentials.Uin) + "; p_skey=" + credentials.Pskey
            + "; skey=" + credentials.Skey + "; uin=o" + Number(credentials.Uin));
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode) return response;
        int status = (int)response.StatusCode;
        response.Dispose();
        throw new AnnouncementException(-502, "QQ announcement HTTP failure (status " + status + ")");
    }

    private static async Task<JsonDocument> ReadResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private static bool CheckBusinessResult(JsonElement root, bool requireCode = true)
    {
        if (root.ValueKind != JsonValueKind.Object) throw InvalidResponse("business-root", "root", root.ValueKind);
        bool hasCode = false;
        foreach (string key in new[] { "ec", "retcode", "ret", "code" })
        {
            if (!root.TryGetProperty(key, out var value)) continue;
            hasCode = true;
            long code = ReadInteger(value, key);
            if (code != 0) throw new AnnouncementException(code is >= int.MinValue and <= int.MaxValue ? code : -502,
                "QQ announcement rejected (code " + Number(code) + ")");
        }
        if (!hasCode && requireCode) throw InvalidResponse("business-code", "ec/retcode/ret/code");
        return hasCode;
    }

    private static string RequiredString(JsonElement parent, string key, bool allowEmpty = false)
    {
        if (!parent.TryGetProperty(key, out var value)) throw InvalidResponse("string", key);
        if (value.ValueKind != JsonValueKind.String) throw InvalidResponse("string", key, value.ValueKind);
        string text = value.GetString()!;
        if (!allowEmpty && string.IsNullOrWhiteSpace(text)) throw InvalidResponse("nonempty-string", key, value.ValueKind);
        return text;
    }

    private static long RequiredInteger(JsonElement parent, string key) =>
        parent.TryGetProperty(key, out var value) ? ReadInteger(value, key) : throw InvalidResponse("integer", key);

    private static long ReadInteger(JsonElement value, string field)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number)) return number;
        if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number)) return number;
        throw InvalidResponse("integer", field, value.ValueKind);
    }

    private static void ValidateGroup(long groupId)
    {
        if (groupId <= 0) throw new AnnouncementException(-400, "Valid group ID is required");
    }

    private static string Csrf(string skey)
    {
        int hash = 5381;
        foreach (char c in skey) hash = unchecked(hash + (hash << 5) + c);
        return Number(hash & int.MaxValue);
    }

    private static string Number(long number) => number.ToString(CultureInfo.InvariantCulture);
    private static AnnouncementException InvalidResponse(string stage, string field, JsonValueKind? kind = null) =>
        new(-502, "Invalid QQ announcement response (stage=" + stage + "; field=" + field
            + "; kind=" + (kind?.ToString() ?? "Missing") + ")");
    public void Dispose() { _http.Dispose(); _credentialLock.Dispose(); }

    internal sealed class WebCredentials(long uin, string skey, string pskey)
    {
        internal long Uin { get; } = uin;
        internal string Skey { get; } = skey;
        internal string Pskey { get; } = pskey;
    }
}

internal sealed class AnnouncementException(long retcode, string message) : Exception(message)
{
    internal long Retcode { get; } = retcode;
}

public sealed class GroupAnnouncement
{
    [JsonPropertyName("announcement_id")] public required string AnnouncementId { get; init; }
    [JsonPropertyName("group_id")] public required long GroupId { get; init; }
    [JsonPropertyName("user_id")] public required long UserId { get; init; }
    [JsonPropertyName("time")] public required long Time { get; init; }
    [JsonPropertyName("content")] public required string Content { get; init; }
}
