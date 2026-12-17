using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VPet.Plugin.VPetLink;

internal static class OpenCodeWork
{
    private static readonly HttpClientHandler Handler = new()
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false
    };

    internal static async Task<HttpClient> ConnectAsync(string address, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OpenCodeObserver.ValidAddress(address)) throw new IOException(Loc.Text("请使用 OpenCode 的本机回环地址。"));
        var client = new HttpClient(Handler, disposeHandler: false)
        {
            MaxResponseContentBufferSize = 1024 * 1024, Timeout = TimeSpan.FromSeconds(90)
        };
        try
        {
            if (address == "") await OpenCodeObserver.DiscoverAsync(client, token);
            else client.BaseAddress = new Uri(address);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal static bool ValidSessionId(string? id) => id is { Length: > 4 and <= 256 }
        && id.StartsWith("ses_", StringComparison.Ordinal) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal static Task<string> SearchAsync(string address, string query, CancellationToken token)
    {
        if (!ValidText(query, 512)) throw new IOException(Loc.Text("请使用 1 至 512 个字符的搜索词。"));
        return PostAsync(address, "/api/websearch", new { query }, SearchResults, token);
    }

    private static bool ValidText(string text, int max) => !string.IsNullOrWhiteSpace(text) && text.Length <= max
        && !text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n'));

    private static string? Field(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var field)
        && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static string SearchResults(JsonElement data)
    {
        if (!data.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            throw new IOException(Loc.Text("OpenCode 搜索结果格式不兼容。"));
        var output = new StringBuilder();
        int count = 0;
        foreach (var result in results.EnumerateArray())
        {
            if (Field(result, "url") is not { Length: <= 1024 } url
                || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
                || uri.UserInfo.Length != 0 || uri.IsLoopback) continue;
            var title = Summary(Field(result, "title") ?? uri.Host, 120);
            var content = Summary(Field(result, "content") ?? "", 500);
            var row = $"{title}\n{uri.AbsoluteUri}\n{content}\n\n";
            if (output.Length + row.Length > 4000) continue;
            output.Append(row);
            if (++count == 5) break;
        }
        return count == 0 ? Loc.Text("没有找到可用的搜索结果。") : output.ToString().TrimEnd();
    }

    private static string Summary(string value, int limit)
    {
        if (value.Length > limit) value = value[..(char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit)];
        return value.ReplaceLineEndings(" ").Trim();
    }

    private static async Task<T> PostAsync<T>(string address, string path, object input,
        Func<JsonElement, T> read, CancellationToken token)
    {
        try
        {
            using var client = await ConnectAsync(address, token);
            using var body = new StringContent(JsonSerializer.Serialize(input), Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(path, body, token);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new IOException(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => Loc.Text("OpenCode 未授权，请使用共享服务自动连接。"),
                    HttpStatusCode.NotFound => Loc.Text("未找到 OpenCode 接口或目标，请检查服务版本、模型和会话。"),
                    HttpStatusCode.Conflict => Loc.Text("目标会话此时无法接收消息。"),
                    _ when path == "/api/websearch" => Loc.Text("搜索失败，请检查 OpenCode 的联网搜索服务设置。"),
                    _ => Loc.Text("OpenCode 无法处理请求，请检查默认模型和服务设置。")
                });
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                throw new IOException(Loc.Text("OpenCode 响应格式不兼容，请确认服务版本。"));
            return read(data);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException(Loc.Text("OpenCode 请求超时，请检查服务状态。"));
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or FormatException)
        {
            throw new IOException(Loc.Text("无法读取 OpenCode 响应，请确认本机服务正在运行。"));
        }
    }
}
