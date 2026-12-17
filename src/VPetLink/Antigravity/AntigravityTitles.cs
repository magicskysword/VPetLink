using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace VPet.Plugin.VPetLink;

internal sealed class AntigravityTitles : IDisposable
{
    private static readonly Regex Row = new(
        @"^\s*(?<id>[a-f0-9-]{36})\s+\d+(?:\.\d+)?\s*(?:[kmgtpe]?i?b|bytes?)\s+" +
        @"\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}(?::\d{2})?\s+(?:active|idle)\s*(?<title>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private readonly Dictionary<string, string> _titles = new(StringComparer.OrdinalIgnoreCase);
    private Task<Dictionary<string, string>?>? _pending;
    private CancellationTokenSource? _timeout;
    private long _nextCheck;
    private string? _cli;

    // 仅在钩子监听循环中合并查询结果，迟到的标题不能复活已结束的任务。
    internal bool Refresh(IReadOnlyList<AgentStatus> active, bool enabled, CancellationToken token)
    {
        Dictionary<string, string>? snapshot = null;
        if (_pending?.IsCompleted == true)
        {
            if (_timeout != null)
            {
                _timeout.Dispose();
                _timeout = null;
                snapshot = _pending.IsCompletedSuccessfully ? _pending.Result : null;
                if (snapshot == null)
                {
                    _cli = null;
                    _nextCheck = Environment.TickCount64 + 180_000;
                }
            }
            _pending = null;
        }
        bool changed = false;
        if (!enabled || active.Count == 0)
        {
            changed = _titles.Count > 0;
            _titles.Clear();
            CancelQuery();
            return changed;
        }

        if (_pending != null || snapshot == null && Environment.TickCount64 < _nextCheck) return false;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in active)
        {
            if (Guid.TryParseExact(item.Id, "D", out _)) ids.Add(item.Id);
            if (Guid.TryParseExact(item.ParentId, "D", out _)) ids.Add(item.ParentId!);
        }
        if (snapshot != null)
        {
            foreach (var id in _titles.Keys)
                if (!ids.Contains(id) || !snapshot.ContainsKey(id)) changed |= _titles.Remove(id);
            foreach (var (id, title) in snapshot)
                if (ids.Contains(id) && _titles.GetValueOrDefault(id) != title)
                {
                    _titles[id] = title;
                    changed = true;
                }
        }
        if (ids.Count > 0 && Environment.TickCount64 >= _nextCheck)
        {
            _nextCheck = Environment.TickCount64 + 10_000;
            _timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            _timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var timeout = _timeout.Token;
            _pending = Task.Run(() => QueryAsync(ids, timeout), timeout);
        }
        return changed;
    }

    internal HarnessFrame Apply(HarnessFrame frame)
    {
        if (_titles.Count == 0) return frame;
        return frame with { Agents = frame.Agents.Select(agent => agent with
        {
            Title = _titles.GetValueOrDefault(agent.Id),
            RootTitle = agent.ParentId == null ? null : _titles.GetValueOrDefault(agent.ParentId)
        }).ToArray() };
    }

    private async Task<Dictionary<string, string>?> QueryAsync(HashSet<string> ids, CancellationToken token)
    {
        try
        {
            if (_cli == null)
            {
                // 旧版 CLI 可能把未知子命令当作提示。先确认会话列表子命令的专有选项。
                string cli = AntigravityChat.FindCli();
                string help = await RunAsync(cli, "--help", token);
                if (!help.Contains("--limit") || !help.Contains("--sort")) return null;
                _cli = cli;
            }
            return Parse(await RunAsync(_cli, "--limit 50", token), ids);
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException
            or UnauthorizedAccessException or ArgumentException or OperationCanceledException) { return null; }
    }

    private static Dictionary<string, string> Parse(string listing, HashSet<string> ids)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var lines = new StringReader(listing);
        while (lines.ReadLine() is { } line)
        {
            var match = Row.Match(line);
            if (!match.Success) continue;
            var id = match.Groups["id"].Value;
            if (ids.Contains(id) && TaskTitle.Clean(match.Groups["title"].Value) is { } title &&
                !title.Equals("(untitled)", StringComparison.OrdinalIgnoreCase)) result[id] = title;
        }
        return result;
    }

    private static async Task<string> RunAsync(string cli, string options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(cli, "conversations list " + options)
        {
            WorkingDirectory = Path.GetDirectoryName(cli)!,
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment["NO_COLOR"] = "1";
        using var process = Process.Start(start) ?? throw new IOException();
        try
        {
            process.StandardInput.Close();
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            var buffer = new byte[65537];
            int count = await process.StandardOutput.BaseStream.ReadAtLeastAsync(buffer, buffer.Length, false, token)
                .AsTask().WaitAsync(token);
            if (count == buffer.Length) throw new IOException();
            await process.WaitForExitAsync(token);
            await errors.WaitAsync(token);
            if (process.ExitCode != 0) throw new IOException();
            return Encoding.UTF8.GetString(buffer, 0, count);
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException) { }
        }
    }

    private void CancelQuery()
    {
        _timeout?.Cancel();
        _timeout?.Dispose();
        _timeout = null;
    }

    public void Dispose() => CancelQuery();
}
