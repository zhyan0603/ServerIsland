using static ServerIsland.Core.Lang;

namespace ServerIsland.Core;

/// 把已采集的任务详情或失败历史条目整理成一段干净的 Markdown 排障上下文，可直接粘贴给 AI 编程助手排查。
/// 完全复用现有快照 / 详情数据，不发起任何额外 SSH 请求（与 Swift 版 DebugContext.swift 一致）。
public static class DebugContext
{
    public static string Format(HostConfig host, RemoteJob job, JobDetail? detail)
    {
        var lines = new List<string>
        {
            $"### {L("任务排障上下文", "Job Diagnostics")}: {job.Name}",
            $"- **{L("服务器", "Server")}**: {host.DisplayName} ({host.Kind.Badge()})",
        };
        var sourceTag = job.Array != null ? L("数组作业", "Job array")
            : job.Source == JobSource.Slurm ? host.Kind.Badge()
            : job.Source == JobSource.Process ? "PID" : L("进度文件", "Progress file");
        lines.Add($"- **{L("任务 ID", "Job ID")}**: `{job.Id}` ({sourceTag})");

        var stateLine = job.State.Label();
        if (!string.IsNullOrEmpty(job.Reason)) stateLine += $" · {job.Reason}";
        lines.Add($"- **{L("状态", "State")}**: {stateLine}");

        if (job.Elapsed is double elapsed)
        {
            var rt = Core.Format.Duration(elapsed);
            if (job.Limit is double limit && limit > 0) rt += $" / {Core.Format.Duration(limit)}";
            lines.Add($"- **{L("用时", "Runtime")}**: {rt}");
        }
        if (!string.IsNullOrEmpty(job.Detail))
            lines.Add($"- **{L("资源与摘要", "Summary")}**: {job.Detail}");

        var dir = job.App?.Dir ?? job.Workdir ?? detail?.Fields.FirstOrDefault(f => f.Key == L("工作目录", "Directory")).Value;
        if (!string.IsNullOrEmpty(dir))
            lines.Add($"- **{L("工作目录", "Directory")}**: `{dir}`");

        if (job.App is { } app)
        {
            var parts = new List<string> { app.Title };
            if (app.Current is double cur)
            {
                var p = AppProgress.Compact(cur) + (app.Total is double tot ? " / " + AppProgress.Compact(tot) : "") + $" {app.Unit}";
                if (app.Fraction is double fr) p += $" ({Core.Format.Percent(fr)})";
                parts.Add(p);
            }
            if (app.Rate is double rate) parts.Add($"{AppProgress.Compact(rate)} {app.Unit}/s");
            if (app.Eta is double eta) parts.Add($"ETA {Core.Format.Duration(eta)}");
            if (app.Losses.Count > 0)
            {
                var ls = string.Join(", ", app.Losses.Where(l => l.Label is not ("L1" or "L2")).Take(4)
                    .Select(l => $"{l.Label}={AppProgress.Sci(l.V)}"));
                if (ls.Length > 0) parts.Add(ls);
            }
            lines.Add($"- **{L("计算软件", "Software")}**: {string.Join(" · ", parts)}");
        }

        if (detail != null)
        {
            var skip = new HashSet<string> { L("工作目录", "Directory"), L("状态", "State"), L("已运行", "Elapsed"), L("时间上限", "Time limit") };
            var extra = detail.Fields.Where(kv => !skip.Contains(kv.Key) && !string.IsNullOrEmpty(kv.Value)).ToList();
            if (extra.Count > 0)
                lines.Add($"- **{L("详情字段", "Fields")}**: " + string.Join(" | ", extra.Select(kv => $"{kv.Key}={kv.Value}")));
            if (!string.IsNullOrEmpty(detail.Error))
                lines.Add($"- **{L("读取提示", "Fetch Note")}**: {detail.Error}");

            var errLines = (detail.Stderr?.Lines ?? []).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
            var outLines = detail.Stdout.Lines.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
            var chosen = errLines.Count > 0 ? errLines : outLines;
            if (chosen.Count > 0)
            {
                var label = errLines.Count > 0 ? L("错误输出 (stderr)", "Error Output (stderr)") : L("日志末尾 (stdout)", "Log Tail (stdout)");
                var path = (errLines.Count > 0 ? detail.Stderr?.Path : detail.Stdout.Path) ?? "";
                lines.Add("");
                lines.Add($"#### {label}" + (path.Length == 0 ? "" : $" (`{path}`)"));
                lines.Add("```");
                lines.AddRange(chosen.TakeLast(20));
                lines.Add("```");
            }
        }
        return string.Join("\n", lines);
    }

    public static string Format(HostConfig host, HistoryEntry entry)
    {
        var lines = new List<string>
        {
            $"### {L("历史任务排障上下文", "Finished Job Diagnostics")}: {entry.Name}",
            $"- **{L("服务器", "Server")}**: {host.DisplayName} ({host.Kind.Badge()})",
            $"- **{L("任务 ID", "Job ID")}**: `{entry.Id}`",
        };
        var stateLine = $"{entry.StateLabel} ({entry.State})";
        if (!string.IsNullOrEmpty(entry.ExitCode) && entry.ExitCode != "0:0")
            stateLine += $" · exit {entry.ExitCode}";
        lines.Add($"- **{L("状态", "State")}**: {stateLine}");
        if (entry.Elapsed is double elapsed)
            lines.Add($"- **{L("用时", "Runtime")}**: {Core.Format.Duration(elapsed)}");
        if (!string.IsNullOrEmpty(entry.Dir))
            lines.Add($"- **{L("工作目录", "Directory")}**: `{entry.Dir}`");
        if (!string.IsNullOrEmpty(entry.Result))
            lines.Add($"- **{L("结果摘要", "Result")}**: {entry.Result}");
        if (!string.IsNullOrEmpty(entry.Note))
            lines.Add($"- **{L("备注", "Note")}**: {entry.Note}");
        if (!string.IsNullOrEmpty(entry.ErrorTail))
        {
            lines.Add("");
            lines.Add($"#### {L("错误片段", "Error Tail")}");
            lines.Add("```");
            lines.Add(entry.ErrorTail);
            lines.Add("```");
        }
        return string.Join("\n", lines);
    }
}
