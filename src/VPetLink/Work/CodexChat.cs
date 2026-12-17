using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VPet.Plugin.VPetLink;

internal sealed class ThreadUnavailableException() : IOException(Loc.Text("会话已归档或无法找到。")) { }

internal static class CodexChat
{
    private static string Restricted => Loc.Text("无法确认 Codex 的工具和工作环境已隔离，请检查 Codex CLI 版本及专用配置。");
    private static string ChatGptOnly => Loc.Text("桌宠 Codex 仅接受 ChatGPT 登录，请检查这只桌宠的专用账号。");
    private static readonly string[] Disabled =
    [
        "shell_tool", "unified_exec", "shell_snapshot", "view_image", "apply_patch_freeform",
        "stable_environment_tools", "js_repl", "multi_agent", "hooks", "apps", "plugins",
        "plugin_hooks", "remote_plugin", "recommended_plugins", "skill_mcp_dependency_install",
        "memories", "goals", "browser_use", "computer_use", "image_generation", "config_tools",
        "tool_suggest", "request_permissions_tool"
    ];

    internal static readonly TimeSpan ReplyTimeout = TimeSpan.FromMinutes(3);

    internal static Task<string> LoginAsync(string directory, ChatProxy proxy, CancellationToken token) =>
        RunAsync(directory, proxy, client => client.LoginAsync(), TimeSpan.FromMinutes(5), token);

    internal static Task<string> ReauthenticateAsync(string directory, ChatProxy proxy, CancellationToken token) =>
        RunAsync(directory, proxy, client => client.AuthorizeAsync(), TimeSpan.FromMinutes(5), token);

    internal static Task<string> LogoutAsync(string directory, ChatProxy proxy, CancellationToken token) =>
        RunAsync(directory, proxy, client => client.LogoutAsync(), TimeSpan.FromSeconds(30), token);

    internal static Task<ChatModel[]> ListModelsAsync(string directory, ChatProxy proxy, CancellationToken token) =>
        RunAsync(directory, proxy, client => client.ModelsAsync(), TimeSpan.FromSeconds(20), token);

    internal static Task<(string Answer, string ThreadId, bool Compacted, JsonElement? Usage, string? Model, string? Effort)> GenerateAsync(
        string directory, string system, string prompt, PetMcp tools, string? threadId, ModelChoice? choice,
        ChatProxy proxy, Action submitting, IProgress<string> progress, CancellationToken token) =>
        RunAsync(directory, proxy, client => client.ReplyAsync(system, prompt, tools, threadId, choice, submitting, progress),
            ReplyTimeout, token);

    private static ProcessStartInfo StartInfo(string directory, ChatProxy proxy)
    {
        static string Local(string root, string name)
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, name));
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException(Restricted);
            return dir.FullName;
        }

        var root = Local(directory, "codex");
        var cwd = Local(root, "empty");
        if (Directory.EnumerateFileSystemEntries(cwd).Any()) throw new IOException(Restricted);
        var start = new ProcessStartInfo(CodexProxyStream.FindExecutable())
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = cwd,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        // 专用登录与缓存按存档隔离。子进程仅继承系统运行所需的环境。
        var env = start.Environment;
        env.Clear();
        foreach (var key in new[] { "SystemRoot", "WINDIR", "COMSPEC", "PATHEXT", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS" })
            if (Environment.GetEnvironmentVariable(key) is { } value) env[key] = value;
        env["PATH"] = Path.GetDirectoryName(start.FileName) + Path.PathSeparator + Environment.SystemDirectory;
        env["CODEX_HOME"] = Local(root, "home");
        env["USERPROFILE"] = env["HOME"] = env["APPDATA"] = env["LOCALAPPDATA"] = Local(root, "profile");
        env["TMP"] = env["TEMP"] = Local(root, "temp");
        start.ArgumentList.Add("app-server");
        start.ArgumentList.Add("--stdio");
        proxy.Apply(start, AgentKind.Codex);
        foreach (var setting in new[]
        {
            "model_provider=\"openai\"", "cli_auth_credentials_store=\"keyring\"",
            "approval_policy=\"never\"", "sandbox_mode=\"read-only\"", "allow_login_shell=false",
            "web_search=\"live\"", "agents.enabled=false", "project_doc_max_bytes=0",
            "check_for_update_on_startup=false", "analytics.enabled=false", "feedback.enabled=false"
        })
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(setting);
        }
        foreach (var feature in Disabled)
        {
            start.ArgumentList.Add("--disable");
            start.ArgumentList.Add(feature);
        }
        return start;
    }

    private static async Task<T> RunAsync<T>(string directory, ChatProxy proxy, Func<Client, Task<T>> action,
        TimeSpan limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(limit);
        using var process = new Process { StartInfo = StartInfo(directory, proxy) };
        void Stop()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or AggregateException) { }
        }
        try
        {
            if (!process.Start()) throw new IOException(Loc.Text("未能启动 Codex。"));
            using var stop = timeout.Token.Register(Stop);
            process.BeginErrorReadLine();
            var client = new Client(process, timeout.Token);
            await client.InitializeAsync(proxy.Mode).ConfigureAwait(false);
            var result = await action(client).ConfigureAwait(false);
            // 正常结束时给 App Server 留出刷写会话记录的时间。
            try
            {
                process.StandardInput.Close();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception e) when (e is TimeoutException or IOException or InvalidOperationException) { }
            return result;
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (Exception) when (timeout.IsCancellationRequested) { throw new IOException(Loc.Text("Codex 等待超时，请检查「工作 → 对话代理」和网络连接。")); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or JsonException or EndOfStreamException)
        {
            throw new IOException(Restricted);
        }
        finally { Stop(); }
    }

    private sealed class Client(Process process, CancellationToken token)
    {
        private int _next;
        private bool _signedIn;
        private static JsonElement Field(JsonElement value, string key) =>
            value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) ? item : default;
        private static string? Text(JsonElement value, string key) =>
            Field(value, key) is { ValueKind: JsonValueKind.String } item ? item.GetString() : null;
        private static bool Empty(JsonElement value) => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0;

        internal async Task InitializeAsync(ChatProxyMode proxyMode)
        {
            await CallAsync("initialize", new
            {
                clientInfo = new { name = "vpet_link_work", title = "VPetLink", version = typeof(CodexChat).Assembly.GetName().Version!.ToString(3) },
                capabilities = new { experimentalApi = true, requestAttestation = false }
            });
            await SendAsync(new { method = "initialized" });
            var cfg = Field(await CallAsync("config/read", new { includeLayers = false }), "config");
            var features = Field(cfg, "features");
            var system = proxyMode == ChatProxyMode.System ? JsonValueKind.True : JsonValueKind.False;
            if (Field(features, "respect_system_proxy").ValueKind != system ||
                Field(features, "system_proxy_fallback").ValueKind != JsonValueKind.False)
                throw new IOException(Loc.Text("Codex 未应用所选代理模式，请检查 CLI 版本及「工作 → 对话代理」。"));
            if (Disabled.Any(key => Field(features, key).ValueKind != JsonValueKind.False)
                || Field(Field(cfg, "agents"), "enabled").ValueKind != JsonValueKind.False
                || Text(cfg, "cli_auth_credentials_store") != "keyring"
                || Text(cfg, "model_provider") != "openai" || Text(cfg, "web_search") != "live"
                || Field(cfg, "openai_base_url").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                || Field(cfg, "notify").ValueKind != JsonValueKind.Null || Field(cfg, "hooks").ValueKind != JsonValueKind.Null)
                throw new IOException(Restricted);
            foreach (var key in new[] { "plugins", "mcp_servers" })
                if (Field(cfg, key) is not { ValueKind: JsonValueKind.Object } map || map.EnumerateObject().Any())
                    throw new IOException(Restricted);
            var plugins = await CallAsync("plugin/installed", new { });
            if (!Empty(Field(plugins, "marketplaceLoadErrors")) ||
                Field(plugins, "marketplaces") is not { ValueKind: JsonValueKind.Array } markets ||
                markets.EnumerateArray().Any(m => !Empty(Field(m, "plugins")))) throw new IOException(Restricted);
        }

        // 让 Codex 自己管理登录。强制登录策略会在账号类型不匹配时清掉已有登录。
        private async Task<bool> CheckAccountAsync()
        {
            var result = await CallAsync("account/read", new { refreshToken = false });
            var account = Field(result, "account");
            if (Field(result, "requiresOpenaiAuth").ValueKind == JsonValueKind.False)
                throw new IOException(ChatGptOnly);
            if (account.ValueKind == JsonValueKind.Null) return false;
            if (Text(account, "type") != "chatgpt") throw new IOException(ChatGptOnly);
            _signedIn = true;
            return true;
        }

        internal async Task<string> LogoutAsync()
        {
            await CallAsync("account/logout", new { });
            if (await CheckAccountAsync()) throw new IOException(Loc.Text("桌宠仍处于登录状态，请稍后重试。"));
            return Loc.Text("已退出这只桌宠的 ChatGPT 登录。");
        }

        internal async Task<string> LoginAsync()
        {
            if (await CheckAccountAsync()) return Loc.Text("这只桌宠已登录 ChatGPT，将沿用该账号的 Codex 额度。");
            return await AuthorizeAsync();
        }

        internal async Task<string> AuthorizeAsync()
        {
            var login = await CallAsync("account/login/start", new { type = "chatgpt" });
            if (Text(login, "type") != "chatgpt" || Text(login, "loginId") is not { Length: > 0 } id
                || !Uri.TryCreate(Text(login, "authUrl"), UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0
                || uri.IdnHost is not ("auth.openai.com" or "chatgpt.com"))
                throw new IOException(Loc.Text("Codex 未提供可验证的登录地址。"));
            using var browser = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            while (true)
            {
                var message = await ReceiveAsync();
                if (Text(message, "method") != "account/login/completed") continue;
                var result = Field(message, "params");
                if (Text(result, "loginId") != id) continue;
                if (Field(result, "success").ValueKind != JsonValueKind.True || !await CheckAccountAsync())
                    throw new IOException(Loc.Text("ChatGPT 登录未完成，请重试。"));
                return Loc.Text("登录成功，这只桌宠将使用 ChatGPT 账号的 Codex 额度。");
            }
        }

        private ChatModel? _defaultModel;

        internal async Task<ChatModel[]> ModelsAsync()
        {
            var models = new Dictionary<string, ChatModel>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            do
            {
                var page = await CallAsync("model/list", new { limit = 100, includeHidden = false, cursor });
                var data = Field(page, "data");
                if (data.ValueKind != JsonValueKind.Array) throw new IOException(Loc.Text("无法读取 Codex 模型列表。"));
                foreach (var row in data.EnumerateArray())
                {
                    if (Field(row, "hidden").ValueKind == JsonValueKind.True ||
                        (Text(row, "model") ?? Text(row, "id")) is not { Length: > 0 } id) continue;
                    var levels = Field(row, "supportedReasoningEfforts");
                    var efforts = levels.ValueKind == JsonValueKind.Array
                        ? levels.EnumerateArray().Select(item => Text(item, "reasoningEffort"))
                            .OfType<string>().Distinct().ToArray() : [];
                    var model = new ChatModel(id, Text(row, "displayName") ?? id, efforts, Text(row, "defaultReasoningEffort"));
                    models[id] = model;
                    if (Field(row, "isDefault").ValueKind == JsonValueKind.True) _defaultModel = model;
                }
                cursor = Text(page, "nextCursor");
            } while (!string.IsNullOrEmpty(cursor) && seen.Add(cursor));
            return models.Values.ToArray();
        }

        internal async Task<(string Answer, string ThreadId, bool Compacted, JsonElement? Usage, string? Model, string? Effort)> ReplyAsync(
            string system, string prompt, PetMcp tools, string? savedThreadId, ModelChoice? choice, Action submitting,
            IProgress<string> progress)
        {
            progress.Report(Loc.Text("检查 Codex 登录…"));
            if (!await CheckAccountAsync())
                throw new IOException(Loc.Text("请先在「工作」页为这只桌宠登录 ChatGPT，再使用 Codex。"));
            progress.Report(Loc.Text("读取可用模型…"));
            var models = await ModelsAsync();
            var selected = choice == null ? _defaultModel : models.FirstOrDefault(m => m.Id == choice.Id);
            if (choice != null && (selected == null || choice.Effort != null && !selected.Efforts.Contains(choice.Effort)))
                throw new IOException(Loc.Text("当前 Codex 账号未提供所选模型或推理强度，请在聊天框重新选择。"));
            var model = selected?.Id;
            var effort = choice?.Effort ?? selected?.DefaultEffort;
            var cwd = process.StartInfo.WorkingDirectory;
            progress.Report(savedThreadId == null ? Loc.Text("创建 Codex 会话…") : Loc.Text("恢复 Codex 会话…"));
            // Codex 将动态工具定义随线程保存，恢复时由本轮的 PetMcp 校验实际调用。
            var started = savedThreadId == null
                ? await CallAsync("thread/start", new
                {
                    ephemeral = false, modelProvider = "openai", model, cwd,
                    approvalPolicy = "never", sandbox = "read-only", environments = Array.Empty<object>(),
                    useSearchMcp = false, baseInstructions = system,
                    dynamicTools = tools.Tools.Select(t => new { type = "function", t.name, t.description, t.inputSchema })
                })
                : await CallAsync("thread/resume", new
                {
                    threadId = savedThreadId, excludeTurns = true, modelProvider = "openai", model, cwd,
                    approvalPolicy = "never", sandbox = "read-only", useSearchMcp = false, baseInstructions = system
                }, savedThreadId);
            var thread = Field(started, "thread");
            var actual = Text(started, "model");
            if (model != null && actual != null && actual != model)
                throw new IOException(Loc.Text("Codex 启动的模型与所选模型不一致，请重新选择。"));
            var sandbox = Field(started, "sandbox");
            if (!Empty(Field(started, "instructionSources"))
                || Text(started, "approvalPolicy") != "never" || Text(started, "modelProvider") != "openai"
                || Text(sandbox, "type") != "readOnly" || Field(sandbox, "networkAccess").ValueKind != JsonValueKind.False
                || Field(thread, "ephemeral").ValueKind != JsonValueKind.False || Text(thread, "id") is not { Length: > 0 } threadId
                || savedThreadId != null && savedThreadId != threadId)
                throw new IOException(Restricted);

            // resume 可能重新选中默认环境。先清空并回读，只有明确返回 [] 才可提交输入。
            var environments = Field(thread, "environments");
            if (savedThreadId != null && environments.ValueKind == JsonValueKind.Array && !Empty(environments))
            {
                await CallAsync("thread/settings/update", new { threadId, environments = Array.Empty<object>() });
                thread = Field(await CallAsync("thread/read", new { threadId, includeTurns = false }), "thread");
            }
            if (Text(thread, "id") != threadId || !Empty(Field(thread, "environments"))) throw new IOException(Restricted);
            var mcp = await CallAsync("mcpServerStatus/list", new { threadId });
            if (!Empty(Field(mcp, "data")) || Field(mcp, "nextCursor").ValueKind != JsonValueKind.Null)
                throw new IOException(Restricted);
            // 登录或选型检查在此之前结束，失败时仍可继续上一次保存的对话。
            token.ThrowIfCancellationRequested();
            submitting();
            var start = await CallAsync("turn/start", new
            {
                threadId, model, effort, environments = Array.Empty<object>(), input = new[] { new { type = "text", text = prompt } }
            });
            if (Text(Field(start, "turn"), "id") is not { Length: > 0 } turnId) throw new IOException(Restricted);
            progress.Report(Loc.Text("等待 Codex 回复…"));
            string? answer = null;
            bool compacted = false;
            bool retrying = false;
            JsonElement? usage = null;
            while (true)
            {
                var message = await ReceiveAsync(allowPetTools: true);
                var p = Field(message, "params");
                if (Text(message, "method") == "item/tool/call")
                {
                    if (Text(p, "threadId") != threadId || Text(p, "turnId") != turnId ||
                        Field(p, "namespace").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ||
                        Field(message, "id").ValueKind is not (JsonValueKind.Number or JsonValueKind.String))
                        throw new IOException(Restricted);
                    var reply = await tools.CallAsync(Text(p, "tool"), Field(p, "arguments"));
                    await SendAsync(new
                    {
                        id = Field(message, "id"),
                        result = new { success = reply.Success, contentItems = new[] { new { type = "inputText", text = reply.Text } } }
                    });
                    progress.Report(Loc.Text("等待 Codex 继续回复…"));
                    continue;
                }
                if (Text(p, "threadId") != threadId) continue;
                switch (Text(message, "method"))
                {
                    case "error" when Text(p, "turnId") == turnId && Field(p, "willRetry").ValueKind == JsonValueKind.True:
                        retrying = true;
                        progress.Report(Loc.Text("Codex 正在重试，请检查网络或代理…"));
                        break;
                    case "item/started" when Text(p, "turnId") == turnId:
                        progress.Report(Text(Field(p, "item"), "type") switch
                        {
                            "webSearch" => Loc.Text("搜索中…"),
                            "dynamicToolCall" => Loc.Text("调用桌宠工具…"),
                            "agentMessage" => Loc.Text("正在接收回复…"),
                            "reasoning" => Loc.Text("思考中…"),
                            _ => Loc.Text("等待 Codex 回复…")
                        });
                        break;
                    case "thread/tokenUsage/updated":
                        if (Text(p, "turnId") == turnId && Field(p, "tokenUsage") is { ValueKind: JsonValueKind.Object } counts)
                            usage = counts;
                        break;
                    case "thread/compacted":
                        if (Text(p, "turnId") == turnId) { compacted = true; usage = null; }
                        break;
                    case "item/completed":
                        if (Text(p, "turnId") != turnId) continue;
                        var item = Field(p, "item");
                        if (Text(item, "type") == "contextCompaction") { compacted = true; usage = null; }
                        if (Text(item, "type") == "agentMessage" && Text(item, "phase") is null or "final_answer")
                            answer = Text(item, "text");
                        break;
                    case "turn/completed":
                        if (Text(Field(p, "turn"), "id") != turnId) continue;
                        if (Text(Field(p, "turn"), "status") == "completed" && !string.IsNullOrWhiteSpace(answer))
                            return (answer, threadId, compacted, usage, selected?.Name ?? actual, effort ?? Text(started, "reasoningEffort"));
                        var failure = Field(Field(p, "turn"), "error");
                        throw new IOException(FailureMessage(Field(failure, "codexErrorInfo"), retrying));
                }
            }
        }

        private static string FailureMessage(JsonElement info, bool retried)
        {
            string? kind = info.ValueKind switch
            {
                JsonValueKind.String => info.GetString(),
                JsonValueKind.Object => info.EnumerateObject().Select(p => p.Name).FirstOrDefault(),
                _ => null
            };
            return kind switch
            {
                "usageLimitExceeded" => Loc.Text("Codex 使用额度已达上限。"),
                "unauthorized" => Loc.Text("请在「工作」页重新授权 ChatGPT。"),
                "contextWindowExceeded" => Loc.Text("上下文窗口已满，请开启新对话。"),
                "httpConnectionFailed" or "responseStreamConnectionFailed" or "responseStreamDisconnected" =>
                    Loc.Text("Codex 连接失败，请检查「工作 → 对话代理」和网络连接。"),
                _ when retried => Loc.Text("Codex 重试后仍未完成回复，请检查网络、代理和账号状态。"),
                _ => Loc.Text("Codex 没有完成回复，请检查登录状态和可用额度。")
            };
        }

        private Task SendAsync(object message) =>
            process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), token);

        private async Task<JsonElement> CallAsync(string method, object parameters, string? resumeId = null)
        {
            var id = ++_next;
            await SendAsync(new { id, method, @params = parameters });
            while (true)
            {
                var message = await ReceiveAsync();
                if (Field(message, "id") is not { ValueKind: JsonValueKind.Number } key || key.GetInt32() != id) continue;
                if (message.TryGetProperty("error", out var error))
                {
                    // 只有恢复请求明确报告历史不可用时，调用方才可以在新线程提交这条输入。
                    if (method == "thread/resume" && resumeId != null &&
                        Field(error, "code") is { ValueKind: JsonValueKind.Number } code && code.TryGetInt32(out int n) && n == -32600 &&
                        Text(error, "message") is { } detail &&
                        (detail == $"no rollout found for thread id {resumeId}" || detail == $"thread not found: {resumeId}" ||
                         detail.StartsWith($"session {resumeId} is archived.", StringComparison.Ordinal)))
                        throw new ThreadUnavailableException();
                    throw new IOException(Restricted);
                }
                return Field(message, "result");
            }
        }

        private async Task<JsonElement> ReceiveAsync(bool allowPetTools = false)
        {
            var line = await process.StandardOutput.ReadLineAsync(token) ?? throw new EndOfStreamException();
            var message = JsonSerializer.Deserialize<JsonElement>(line);
            if (Text(message, "method") is { } method)
            {
                var p = Field(message, "params");
                if (_signedIn && method == "account/updated" && Text(p, "authMode") != "chatgpt")
                    throw new IOException(ChatGptOnly);
                if (message.TryGetProperty("id", out _) && !(allowPetTools && method == "item/tool/call")
                    || method.StartsWith("hook/", StringComparison.Ordinal)
                    || method == "thread/settings/updated" && !Empty(Field(Field(p, "threadSettings"), "environments"))
                    || method is "item/started" or "item/completed" &&
                        Text(Field(p, "item"), "type") is not ("userMessage" or "agentMessage" or "reasoning" or "webSearch"
                            or "dynamicToolCall" or "contextCompaction"))
                    throw new IOException(Restricted);
            }
            return message;
        }
    }
}
