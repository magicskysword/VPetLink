using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VPet.Plugin.VPetLink;

internal sealed class ClaudeChat(bool useApi, bool hourCache, ChatProxy proxy, string? model = null, string? effort = null) : ChatProcess
{
    private static readonly ConcurrentDictionary<string, byte> Active = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _id = Guid.NewGuid().ToString("D");
    private string[] _tools = [];
    private string? _plan;
    private bool _summarySupported;
    private Task<JsonElement>? _pending;

    internal static bool Owns(string id) => Active.ContainsKey(id);
    protected override void Cleanup() => Active.TryRemove(_id, out _);
    protected override string Failure => useApi
        ? Loc.Text("Claude 未完成回复，请检查 Anthropic API 密钥、额度和 claude.exe 版本（2.1.259+）。")
        : Loc.Text("Claude 未完成回复，请检查本机 Claude Code 登录、订阅额度和版本（2.1.259+）。");

    private static ProcessStartInfo CreateStart(string directory, bool api, ChatProxy routing)
    {
        var exe = ClaudeObserver.FindCli();
        if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException(Loc.Text("桌宠对话需要 PATH 中的 claude.exe 2.1.259 或更新版本。"));

        var start = StartInfo(exe, directory);
        routing.Apply(start, AgentKind.ClaudeCode);
        var env = start.Environment;
        bool Has(string name) => env.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value);
        bool Enabled(string name) => env.TryGetValue(name, out var value) &&
            value?.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";

        // 自定义网关的密钥可能只属于该网关，不能把它改送到其他地址。
        bool customUrl = Has("ANTHROPIC_BASE_URL") &&
            !env["ANTHROPIC_BASE_URL"]!.Trim().TrimEnd('/').Equals("https://api.anthropic.com", StringComparison.OrdinalIgnoreCase);
        string[] providers = ["ANTHROPIC_AWS", "ANTHROPIC_GOOGLE_CLOUD", "BEDROCK", "FOUNDRY", "MANTLE", "VERTEX"];
        if (customUrl || Has("ANTHROPIC_AUTH_TOKEN") || Has("ANTHROPIC_CUSTOM_HEADERS") ||
            Has("CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR") || Has("CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR") ||
            providers.Any(name => Enabled("CLAUDE_CODE_USE_" + name)))
            throw new IOException(Loc.Text("当前环境配置了其他 Claude 服务或认证方式，请检查 VPet 的启动环境。"));

        if (api)
        {
            if (!Has("ANTHROPIC_API_KEY"))
                throw new IOException(Loc.Text("请先为 VPet 配置 Anthropic Console 的 ANTHROPIC_API_KEY 并重启游戏。对话由 Anthropic API 计费。"));
            env["CLAUDE_CODE_PROVIDER_MANAGED_BY_HOST"] = "1";
            env.Remove("CLAUDE_CODE_OAUTH_TOKEN");
        }
        else
        {
            if (Has("ANTHROPIC_API_KEY"))
                throw new IOException(Loc.Text("VPet 检测到 ANTHROPIC_API_KEY。请从未配置该密钥的环境启动游戏，再使用本机订阅。"));
            if (Has("CLAUDE_CODE_OAUTH_TOKEN") || Enabled("CLAUDE_CODE_SIMPLE") || Enabled("CLAUDE_CODE_PROVIDER_MANAGED_BY_HOST"))
                throw new IOException(Loc.Text("当前环境覆盖了 Claude Code 本机登录，请检查 VPet 的启动环境。"));
        }
        env["ENABLE_CLAUDEAI_MCP_SERVERS"] = "false";
        env["CLAUDE_CODE_DISABLE_CLAUDE_MDS"] = "1";
        env["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1";
        env["ENABLE_TOOL_SEARCH"] = "false";
        env["MCP_CONNECTION_NONBLOCKING"] = "0";
        return start;
    }

    protected override ProcessStartInfo Configure(string directory, string system, PetMcp mcp)
    {
        var start = CreateStart(directory, useApi, proxy);
        AddModel(start, model);
        if (!string.IsNullOrEmpty(effort))
        {
            if (!IsEffort(effort)) throw new IOException(Loc.Text("请选择有效的 Claude 推理强度。"));
            start.ArgumentList.Add("--effort");
            start.ArgumentList.Add(effort);
        }
        start.ArgumentList.Add("-p");
        if (useApi)
        {
            start.ArgumentList.Add("--bare");
            start.Environment["CLAUDE_CODE_PROMPT_CACHE_TTL"] = hourCache ? "1h" : "5m";
        }

        // --tools 限定内建工具，--strict-mcp-config 将 MCP 来源限定为本次桌宠会话。
        _tools = mcp.ToolNames.Select(name => "mcp__vpet__" + name).Prepend("WebSearch").ToArray();
        string[] options =
        [
            "--restricted", "--strict-mcp-config", "--mcp-config", mcp.ConfigJson,
            "--tools", "WebSearch", "--allowedTools", string.Join(",", _tools),
            "--permission-mode", "dontAsk", "--permission-prompts", "none", "--disable-slash-commands",
            "--no-session-persistence", "--max-turns", "6", "--session-id", _id, "--input-format", "stream-json",
            "--output-format", "stream-json", "--verbose", "--system-prompt", system
        ];
        foreach (var option in options) start.ArgumentList.Add(option);

        Active.TryAdd(_id, 0);
        return start;
    }

    internal static Task CheckLoginAsync(string directory, ChatProxy proxy, CancellationToken token) =>
        ReadLoginAsync(CreateStart(directory, false, proxy), token);

    protected override async Task ValidateStartAsync(ProcessStartInfo start, CancellationToken token)
    {
        if (useApi) return;
        // 登录检查和实际会话共用同一个程序路径、目录和环境快照。
        var probe = StartInfo(start.FileName, start.WorkingDirectory);
        probe.Environment.Clear();
        foreach (var entry in start.Environment) probe.Environment[entry.Key] = entry.Value;
        _plan = await ReadLoginAsync(probe, token).ConfigureAwait(false);
    }

    private static string? Plan(JsonElement account)
    {
        if (account.ValueKind != JsonValueKind.Object) return null;
        var plan = Text(account, "subscriptionType")?.Trim().ToLowerInvariant();
        if (plan?.StartsWith("claude ", StringComparison.Ordinal) == true) plan = plan[7..];
        return plan is "pro" or "max" or "team" or "enterprise" or "ultra" ? plan : null;
    }

    private static bool CompatibleSource(JsonElement account)
    {
        // SDK 的账号字段是可选的，实际返回的来源必须与订阅登录相符。
        bool Matches(string key, string expected) => !account.TryGetProperty(key, out var value) ||
            value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.String && value.ValueEquals(expected);
        return Matches("apiKeySource", "none") && Matches("tokenSource", "claude.ai") &&
            Matches("apiProvider", "firstParty") && Matches("authMethod", "claude.ai");
    }

    private static async Task<string> ReadLoginAsync(ProcessStartInfo probe, CancellationToken token)
    {
        string login = Loc.Text("未确认本机 Claude 订阅，请在原版 Claude Code 中用 /login 登录订阅账号，再检查登录。");
        probe.Environment["CLAUDE_CODE_RESTRICTED"] = "1";
        probe.ArgumentList.Add("auth");
        probe.ArgumentList.Add("status");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var cli = Process.Start(probe) ?? throw new IOException(login);
        using var stop = timeout.Token.Register(() => StopProbe(cli));
        try
        {
            cli.StandardInput.Close();
            var output = cli.StandardOutput.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(output, cli.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token),
                cli.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            if (cli.ExitCode != 0) throw new IOException(login);
            using var json = JsonDocument.Parse(await output.ConfigureAwait(false));
            var status = json.RootElement;
            if (Plan(status) is not { } plan || !status.TryGetProperty("loggedIn", out var ok) ||
                ok.ValueKind != JsonValueKind.True || Text(status, "authMethod") != "claude.ai" ||
                Text(status, "apiProvider") != "firstParty" || !CompatibleSource(status))
                throw new IOException(login);
            return plan;
        }
        catch (JsonException) { throw new IOException(login); }
        catch (Exception) when (timeout.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            throw new IOException(Loc.Text("检查 Claude Code 登录超时，请稍后再试。"));
        }
    }

    private static bool IsEffort(string? value) => value is "low" or "medium" or "high" or "xhigh" or "max";

    internal static async Task<ChatModel[]> ListModelsAsync(string directory, bool useApi, ChatProxy proxy, CancellationToken token)
    {
        // 仅发送 SDK 初始化请求。查询模型不需要用户消息、工具或已有会话。
        using var query = new ClaudeChat(useApi, false, proxy);
        var start = CreateStart(directory, useApi, proxy);
        if (useApi) start.ArgumentList.Add("--bare");
        foreach (var arg in new[] { "-p", "--restricted", "--strict-mcp-config", "--tools", "",
                     "--disable-slash-commands", "--no-session-persistence", "--input-format", "stream-json",
                     "--output-format", "stream-json", "--verbose" })
            start.ArgumentList.Add(arg);
        await query.ValidateStartAsync(start, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using var cli = Process.Start(start) ?? throw new IOException(query.Failure);
        cli.StandardInput.NewLine = "\n";
        _ = DrainErrorsAsync(cli.StandardError.BaseStream);
        try
        {
            var info = await query.InitializeAsync(cli, token).ConfigureAwait(false);
            if (!info.TryGetProperty("models", out var list) || list.ValueKind != JsonValueKind.Array) return [];
            var rows = new List<ChatModel>();
            foreach (var entry in list.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object || Text(entry, "value") is not { Length: > 0 } value ||
                    value == "default") continue;
                string[] efforts = entry.TryGetProperty("supportedEffortLevels", out var levels) &&
                    levels.ValueKind == JsonValueKind.Array
                    ? levels.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String && IsEffort(x.GetString()))
                        .Select(x => x.GetString()!).Distinct().ToArray() : [];
                rows.Add(new(value, Text(entry, "displayName") ?? value, efforts, null));
            }
            return rows.DistinctBy(row => row.Id).ToArray();
        }
        finally
        {
            try { cli.StandardInput.Close(); }
            catch (IOException) { }
            if (!cli.WaitForExit(500)) StopProbe(cli);
        }
    }

    private static void StopProbe(Process cli)
    {
        try { if (!cli.HasExited) cli.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or AggregateException) { }
    }

    private async Task<JsonElement> InitializeAsync(Process cli, CancellationToken token)
    {
        // 先通过双向流的 initialize 核对当前进程，再交给 CLI 第一条用户消息。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var stop = timeout.Token.Register(() => StopProbe(cli));
        var id = Guid.NewGuid().ToString("N");
        await SendAsync(cli, new { type = "control_request", request_id = id,
            request = new { subtype = "initialize" } }, timeout.Token).ConfigureAwait(false);
        while (true)
        {
            var item = await ReceiveAsync(cli, timeout.Token).ConfigureAwait(false);
            if (Text(item, "type") == "system" && Text(item, "subtype") == "status") continue;
            if (Text(item, "type") != "control_response" || !item.TryGetProperty("response", out var result) ||
                Text(result, "request_id") != id || Text(result, "subtype") != "success" ||
                !result.TryGetProperty("response", out var info) || info.ValueKind != JsonValueKind.Object)
                throw new IOException(Loc.Text("Claude Code 初始化失败，请检查 CLI 版本。"));
            if (!useApi && (!info.TryGetProperty("account", out var account) ||
                    _plan == null || Plan(account) != _plan || !CompatibleSource(account)))
                throw new IOException(Loc.Text("Claude Code 对话进程未确认本机订阅，消息未发送。请检查登录和版本。"));
            return info;
        }
    }

    private async Task<JsonElement> ReadMessageAsync(Process cli, CancellationToken token)
    {
        // Windows 的管道读取可能不响应取消。统计超时后由下一轮接着读，避免并发读取或关闭会话。
        _pending ??= ReceiveAsync(cli, CancellationToken.None);
        var item = await _pending.WaitAsync(token).ConfigureAwait(false);
        _pending = null;
        return item;
    }

    private async Task ReadContextAsync(Process cli, CancellationToken token)
    {
        // summary 只用本次响应和本地统计。full 会额外发出计数请求。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var id = Guid.NewGuid().ToString("N");
            await SendAsync(cli, new { type = "control_request", request_id = id,
                request = new { subtype = "get_context_usage", detail = "summary" } }, timeout.Token).ConfigureAwait(false);
            while (true)
            {
                var item = await ReadMessageAsync(cli, timeout.Token).ConfigureAwait(false);
                if (Text(item, "type") == "system" && Text(item, "subtype") == "status") continue;
                if (Text(item, "type") != "control_response" || !item.TryGetProperty("response", out var result) ||
                    Text(result, "request_id") != id || Text(result, "subtype") != "success" ||
                    !result.TryGetProperty("response", out var info)) return;
                if (info.TryGetProperty("totalTokens", out var count) && count.TryGetInt64(out var used) && used >= 0 &&
                    info.TryGetProperty("maxTokens", out var size) && size.TryGetInt64(out var capacity) && capacity > 0)
                    Context = new ContextUsage(used, capacity);
                return;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            _summarySupported = false;
        }
    }

    protected override async Task<string> ExchangeAsync(Process cli, string system, string prompt,
        PetMcp mcp, bool first, CancellationToken token)
    {
        if (first && !useApi) await InitializeAsync(cli, token).ConfigureAwait(false);
        bool initialized = !first;
        var uuid = Guid.NewGuid().ToString("D");
        var request = new
        {
            type = "user", uuid, session_id = _id, parent_tool_use_id = (string?)null,
            message = new { role = "user", content = prompt }
        };
        await SendAsync(cli, request, token).ConfigureAwait(false);
        while (true)
        {
            var item = await ReadMessageAsync(cli, token).ConfigureAwait(false);
            string? Field(string key) => Text(item, key);
            if (Field("type") == "system" && Field("subtype") == "init")
            {
                if (Field("session_id") != _id || Field("apiKeySource") != (useApi ? "ANTHROPIC_API_KEY" : "none"))
                    throw new IOException(Loc.Text("Claude 会话或认证方式与设置不符，已停止对话。"));
                // 显式 MCP 配置被跳过时，CLI 仍可能以成功状态退出。
                if (!mcp.Listed || !item.TryGetProperty("mcp_servers", out var servers) || servers.GetArrayLength() != 1 ||
                    !servers[0].TryGetProperty("name", out var name) || name.GetString() != "vpet" ||
                    !servers[0].TryGetProperty("status", out var status) || status.GetString() != "connected" ||
                    item.TryGetProperty("mcp_server_errors", out var errors) && errors.GetArrayLength() != 0)
                    throw new IOException(Loc.Text("Claude 未能单独连接本宠工具，请检查插件安装和 MCP 管理策略。"));
                if (Field("permissionMode") != "dontAsk" ||
                    item.TryGetProperty("plugins", out var plugins) && plugins.GetArrayLength() != 0 ||
                    !item.TryGetProperty("tools", out var actual) || actual.EnumerateArray().Any(tool =>
                        tool.GetString() is not "EndConversation" && !_tools.Contains(tool.GetString())))
                    throw new IOException(Loc.Text("Claude 未能确认桌宠工具的权限范围，已停止对话。"));
                initialized = true;
                ActualModel = Field("model");
                _summarySupported = Version.TryParse(Field("claude_code_version"), out var version) &&
                    version >= new Version(2, 1, 257);
                mcp.AcceptClient();
            }
            else if (Field("type") == "control_request")
                throw new IOException(Loc.Text("Claude 请求额外权限，已停止对话。"));
            else if (Field("type") == "result")
            {
                if (!initialized || Field("session_id") != _id || Field("subtype") != "success" ||
                    Field("user_message_uuid") is { } origin && origin != uuid ||
                    item.TryGetProperty("user_message_uuids", out var origins) &&
                        !origins.EnumerateArray().Any(value => value.GetString() == uuid) ||
                    !item.TryGetProperty("is_error", out var error) || error.ValueKind != JsonValueKind.False)
                    throw new IOException(Failure);
                RecordUsage(item);
                if (_summarySupported) await ReadContextAsync(cli, token).ConfigureAwait(false);
                return Field("result") ?? throw new IOException(Failure);
            }
        }
    }
}
