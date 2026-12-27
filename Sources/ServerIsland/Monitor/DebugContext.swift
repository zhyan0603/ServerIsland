import Foundation

/// 把已采集的任务详情或失败历史条目整理成一段干净的 Markdown 排障上下文，可直接粘贴给 AI 编程助手排查。
/// 完全复用现有快照/详情数据，不发起任何额外 SSH 请求。
enum DebugContext {
    static func format(host: HostConfig, job: RemoteJob, detail: JobDetail?) -> String {
        var lines: [String] = []
        lines.append("### \(L("任务排障上下文", "Job Diagnostics")): \(job.name)")
        lines.append("- **\(L("服务器", "Server"))**: \(host.displayName) (\(host.kind.badge))")
        let sourceTag = job.array != nil ? L("数组作业", "Job array")
            : job.source == .slurm ? host.kind.badge
            : job.source == .process ? "PID" : L("进度文件", "Progress file")
        lines.append("- **\(L("任务 ID", "Job ID"))**: `\(job.id)` (\(sourceTag))")
        var stateLine = job.state.label
        if let reason = job.reason, !reason.isEmpty { stateLine += " · \(reason)" }
        lines.append("- **\(L("状态", "State"))**: \(stateLine)")

        if let elapsed = job.elapsed {
            var rt = Format.duration(elapsed)
            if let limit = job.limit, limit > 0 { rt += " / \(Format.duration(limit))" }
            lines.append("- **\(L("用时", "Runtime"))**: \(rt)")
        }
        if !job.detail.isEmpty {
            lines.append("- **\(L("资源与摘要", "Summary"))**: \(job.detail)")
        }

        let dir = job.app?.dir ?? job.workdir ?? detail?.fields.first(where: { $0.0 == L("工作目录", "Directory") })?.1
        if let dir, !dir.isEmpty {
            lines.append("- **\(L("工作目录", "Directory"))**: `\(dir)`")
        }

        if let app = job.app {
            var parts = [app.title]
            if let cur = app.current {
                var p = AppProgress.compact(cur) + (app.total.map { " / " + AppProgress.compact($0) } ?? "") + " \(app.unit)"
                if let fr = app.fraction { p += " (\(Format.percent(fr)))" }
                parts.append(p)
            }
            if let rate = app.rate { parts.append(AppProgress.compact(rate) + " \(app.unit)/s") }
            if let eta = app.eta { parts.append("ETA \(Format.duration(eta))") }
            if !app.losses.isEmpty {
                let ls = app.losses.filter { !["L1", "L2"].contains($0.label) }
                    .prefix(4).map { "\($0.label)=\(AppProgress.sci($0.value))" }.joined(separator: ", ")
                if !ls.isEmpty { parts.append(ls) }
            }
            lines.append("- **\(L("计算软件", "Software"))**: \(parts.joined(separator: " · "))")
        }

        if let detail {
            let skip = Set([L("工作目录", "Directory"), L("状态", "State"), L("已运行", "Elapsed"), L("时间上限", "Time limit")])
            let extra = detail.fields.filter { !skip.contains($0.0) && !$0.1.isEmpty }
            if !extra.isEmpty {
                lines.append("- **\(L("详情字段", "Fields"))**: " + extra.map { "\($0.0)=\($0.1)" }.joined(separator: " | "))
            }
            if let err = detail.error, !err.isEmpty {
                lines.append("- **\(L("读取提示", "Fetch Note"))**: \(err)")
            }
            let errLines = (detail.stderr?.lines ?? []).filter { !$0.trimmingCharacters(in: .whitespaces).isEmpty }
            let outLines = detail.stdout.lines.filter { !$0.trimmingCharacters(in: .whitespaces).isEmpty }
            let chosen = errLines.isEmpty ? outLines : errLines
            if !chosen.isEmpty {
                let label = errLines.isEmpty ? L("日志末尾 (stdout)", "Log Tail (stdout)") : L("错误输出 (stderr)", "Error Output (stderr)")
                let path = (errLines.isEmpty ? detail.stdout.path : detail.stderr?.path) ?? ""
                lines.append("")
                lines.append("#### \(label)" + (path.isEmpty ? "" : " (`\(path)`)"))
                lines.append("```")
                lines.append(contentsOf: chosen.suffix(20))
                lines.append("```")
            }
        }
        return lines.joined(separator: "\n")
    }

    static func format(host: HostConfig, entry: HistoryEntry) -> String {
        var lines: [String] = []
        lines.append("### \(L("历史任务排障上下文", "Finished Job Diagnostics")): \(entry.name)")
        lines.append("- **\(L("服务器", "Server"))**: \(host.displayName) (\(host.kind.badge))")
        lines.append("- **\(L("任务 ID", "Job ID"))**: `\(entry.id)`")
        var stateLine = "\(entry.stateLabel) (\(entry.state))"
        if let code = entry.exitCode, !code.isEmpty, code != "0:0" { stateLine += " · exit \(code)" }
        lines.append("- **\(L("状态", "State"))**: \(stateLine)")
        if let elapsed = entry.elapsed {
            lines.append("- **\(L("用时", "Runtime"))**: \(Format.duration(elapsed))")
        }
        if let dir = entry.dir, !dir.isEmpty {
            lines.append("- **\(L("工作目录", "Directory"))**: `\(dir)`")
        }
        if let result = entry.result, !result.isEmpty {
            lines.append("- **\(L("结果摘要", "Result"))**: \(result)")
        }
        if let note = entry.note, !note.isEmpty {
            lines.append("- **\(L("备注", "Note"))**: \(note)")
        }
        if let tail = entry.errorTail, !tail.isEmpty {
            lines.append("")
            lines.append("#### \(L("错误片段", "Error Tail"))")
            lines.append("```")
            lines.append(tail)
            lines.append("```")
        }
        return lines.joined(separator: "\n")
    }
}
