using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VPet.Plugin.VPetLink;

internal sealed class ClaudeObserver
{
    private sealed record Session(string? SessionId, string? Id, int? Pid, long StartedAt,
        string? Kind, string? State, string? Status, string? Name);

    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web);
    private static string Incompatible => Loc.Text("无法读取 Claude Code 会话，请确认 CLI 支持 claude agents --json。");
    private Dictionary<string, string> _jobs = new();

    internal async Task RunAsync(Action<HarnessFrame> publish, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var cli = FindCli();
        while (true)
        {
            // 默认列表会省略已退出的后台任务，仅在有待核对的任务时查询结束状态。
            var sessions = await QueryAsync(cli, _jobs.Count != 0, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var frame = Snapshot(sessions);
            publish(frame);
            await Task.Delay(TimeSpan.FromSeconds(frame.Agents.Count == 0 ? 9 : 4), token).ConfigureAwait(false);
        }
    }

    private HarnessFrame Snapshot(List<Session> sessions)
    {
        var active = new Dictionary<string, AgentStatus>();
        var jobs = new Dictionary<string, string>();
        var results = new Dictionary<string, AgentStatus>();
        foreach (var row in sessions)
        {
            if (row == null || row.Status == null && row.State == null)
                throw new InvalidDataException(Incompatible);
            if (row.SessionId != null && ClaudeChat.Owns(row.SessionId)) continue;
            string? id = !string.IsNullOrWhiteSpace(row.SessionId) ? row.SessionId :
                !string.IsNullOrWhiteSpace(row.Id) ? $"job:{row.Id}" :
                row.Pid > 0 ? $"pid:{row.Pid}:{row.StartedAt}" : null;
            if (id == null) continue;

            var job = row.Id ?? id;
            if (row.State is "done" or "failed" or "stopped")
            {
                // 只报告上次仍活跃的同一后台任务，交互会话变为空闲无法判断结束原因。
                if (row.State != "stopped" && _jobs.TryGetValue(job, out var previous))
                    results[previous] = new(previous, row.State == "done" ? PetState.Completed : PetState.Failed,
                        Title: TaskTitle.Clean(row.Name), SessionId: row.SessionId);
                continue;
            }
            var state = row.Status == "waiting" || row.State == "blocked" ? PetState.Waiting :
                row.Status == "busy" || row.State == "working" ? PetState.Running : PetState.Idle;
            if (state == PetState.Idle) continue;
            if (row.Kind == "background" || row.State != null) jobs[job] = id;
            if (!active.ContainsKey(id) || state == PetState.Waiting)
                active[id] = new(id, state, Title: TaskTitle.Clean(row.Name), SessionId: row.SessionId);
        }
        _jobs = jobs;
        return new(active.Values.ToArray(), results.Values.Where(r => !active.ContainsKey(r.Id)).ToArray());
    }

    internal static string FindCli()
    {
        string? npm = null;
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var path = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) continue;
            var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (dir.Equals(Environment.CurrentDirectory, StringComparison.OrdinalIgnoreCase) ||
                dir.Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase))
                continue;
            var exe = Path.Combine(dir, "claude.exe");
            if (File.Exists(exe)) return exe;
            var cmd = Path.Combine(dir, "claude.cmd");
            if (npm == null && File.Exists(cmd)) npm = cmd;
        }
        return npm ?? throw new FileNotFoundException(Loc.Text("未找到 Claude Code，请将 claude.exe 或 claude.cmd 加入 PATH。"));
    }

    private static async Task<List<Session>> QueryAsync(string cli, bool all, CancellationToken token)
    {
        string args = all ? "agents --json --all" : "agents --json";
        var start = cli.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            ? new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), @"/d /q /c .\claude.cmd " + args)
            : new ProcessStartInfo(cli, args);
        start.WorkingDirectory = Path.GetDirectoryName(cli)!;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new IOException();
            process.StandardInput.Close();
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            var rows = await JsonSerializer.DeserializeAsync<List<Session>>(process.StandardOutput.BaseStream,
                Format, timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await errors.WaitAsync(timeout.Token).ConfigureAwait(false);
            if (process.ExitCode != 0 || rows == null) throw new InvalidDataException(Incompatible);
            return rows;
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (OperationCanceledException) { throw new IOException(Loc.Text("读取 Claude Code 会话超时。")); }
        catch (Exception e) when (e is Win32Exception or IOException or JsonException or InvalidOperationException)
        {
            throw new IOException(Incompatible);
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException) { }
        }
    }
}
