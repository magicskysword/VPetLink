using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;

namespace VPet.Plugin.VPetLink;

internal enum ChatProxyMode { System, Custom, Direct }

internal sealed record ChatProxy(ChatProxyMode Mode = ChatProxyMode.System, string Address = "")
{
    private const string Local = "localhost,127.0.0.1,::1,[::1]";

    private static Uri? Parse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length > 512) return null;
        string text = input.Trim();
        if (!text.Contains("://", StringComparison.Ordinal)) text = "http://" + text;
        var authority = text[(text.IndexOf("://", StringComparison.Ordinal) + 3)..];
        if (authority.EndsWith('/')) authority = authority[..^1];
        if (authority.Length == 0 || authority.EndsWith(':') ||
            authority.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or '?' or '#' or '@' or '%') ||
            !Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(uri.UserInfo) || uri.HostNameType == UriHostNameType.Unknown || uri.Port <= 0)
            return null;
        return uri;
    }

    internal string? Error() => Mode switch
    {
        ChatProxyMode.System or ChatProxyMode.Direct => null,
        ChatProxyMode.Custom when Parse(Address) != null => null,
        _ => Loc.Text("请填写 HTTP 或 HTTPS 代理地址，例如 http://127.0.0.1:7890。地址只包含主机和端口。")
    };

    internal static ChatProxy Normalize(ChatProxy? value)
    {
        if (value == null || !Enum.IsDefined(value.Mode)) return new();
        if (value.Mode != ChatProxyMode.Custom) return new(value.Mode);
        return value.Error() == null ? value : new(ChatProxyMode.Custom);
    }

    internal void Apply(ProcessStartInfo start, AgentKind agent)
    {
        if (Error() is { } error) throw new IOException(error);
        var env = start.Environment;
        foreach (string key in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY", "WS_PROXY", "WSS_PROXY" })
            env.Remove(key);

        if (agent == AgentKind.Codex)
        {
            // Codex 的原生系统路由覆盖 HTTPS 和 WebSocket，并能按目标应用 Windows 代理规则。
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(Mode == ChatProxyMode.System
                ? "features.respect_system_proxy=true" : "features.respect_system_proxy=false");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("features.system_proxy_fallback=false");
            if (Mode == ChatProxyMode.System) return;
        }

        if (Mode == ChatProxyMode.Direct)
        {
            env["NO_PROXY"] = "*";
            return;
        }

        Uri? proxy;
        if (Mode == ChatProxyMode.Custom)
            proxy = Parse(Address);
        else
        {
            var destination = new Uri(agent == AgentKind.ClaudeCode
                ? "https://api.anthropic.com/" : "https://cloudcode-pa.googleapis.com/");
            var route = HttpClient.DefaultProxy.GetProxy(destination);
            if (route == null || route == destination)
            {
                env["NO_PROXY"] = "*";
                return;
            }
            proxy = Parse(route.AbsoluteUri);
        }
        if (proxy == null)
            throw new IOException(Loc.Text("当前代理配置无法用于桌宠对话，请在「工作」页选择 HTTP 或 HTTPS 代理。"));
        env["HTTP_PROXY"] = env["HTTPS_PROXY"] = env["ALL_PROXY"] = proxy.GetLeftPart(UriPartial.Authority);
        env["NO_PROXY"] = Local;
        if (Mode == ChatProxyMode.System && Environment.GetEnvironmentVariable("NO_PROXY") is { Length: > 0 } bypass)
            env["NO_PROXY"] += "," + bypass;
    }
}
