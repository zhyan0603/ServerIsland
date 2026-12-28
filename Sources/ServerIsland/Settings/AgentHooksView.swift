import AppKit
import SwiftUI

struct AgentSettingsView: View {
    @ObservedObject var store: ConfigStore
    let link: DisplayLink?

    var body: some View {
        Form {
            Section {
                Toggle(isOn: $store.settings.agentIslandEnabled) {
                    HelpLabel(L("启用 AgentIsland", "Enable AgentIsland"),
                              help: L("在灵动岛、桌宠、工作台和菜单栏里显示 AI 编程工具的会话与 Token 用量。关闭后隐藏全部入口并停止后台采集，已安装的钩子和偏好会保留。",
                                      "Show AI coding-tool sessions and token usage in the island, desktop pet, workbench, and menu bar. Turning this off hides all entry points and stops background polling while keeping your hooks and preferences."))
                }
                if store.settings.agentIslandEnabled {
                    Picker(selection: $store.settings.islandStartMode) {
                        ForEach(IslandStartMode.allCases) { Text($0.shortLabel).tag($0) }
                    } label: {
                        HelpLabel(L("默认优先", "Default Priority"),
                                  help: L("默认打开时显示哪一侧。关闭自动切换时始终按这里打开；开启自动切换时，两边都在忙或都空闲时按这里优先。",
                                          "Which view opens by default. Without auto-switch it always opens here; with auto-switch this side takes priority when both are busy or both are idle."))
                    }
                    Toggle(isOn: $store.settings.agentAutoSwitch) {
                        HelpLabel(L("空闲时自动切换", "Auto-Switch When Idle"),
                                  help: L("优先的一侧没有运行中任务、而另一侧正在忙碌时自动切换过去。关闭后只通过手动点击切换。",
                                          "Automatically switches to the other view when the preferred side is idle and the other side is active. Turn off to switch manually only."))
                    }
                }
            } header: {
                SettingsHeader(title: "AgentIsland", symbol: "sparkles", tint: .orange)
            } footer: {
                if !store.settings.agentIslandEnabled {
                    Text(L("已关闭 AgentIsland。之前配置的桌面提醒、远端采集和工具钩子均已保留，重新开启即可恢复。",
                           "AgentIsland is off. Your desktop alerts, remote agent settings, and tool hooks are preserved and will resume if you turn it back on."))
                        .font(.caption).foregroundStyle(.secondary)
                        .frame(maxWidth: .infinity, alignment: .leading)
                }
            }
            if store.settings.agentIslandEnabled {
                Section {
                    Toggle(isOn: $store.settings.agentDesktopAlerts) {
                        HelpLabel(L("本机提醒", "Desktop Alerts"),
                                  help: L("会话需要确认、回答结束或出错时，按通用设置在电脑上显示弹窗、发系统通知或播放提示音。",
                                          "Use your General settings to show a pop-up, post a system notification, or play a sound when a session needs your OK, finishes, or fails."))
                    }
                    if store.settings.agentDesktopAlerts {
                        LabeledContent {
                            HStack(spacing: 14) {
                                Toggle(L("需要你确认", "Needs you"), isOn: $store.settings.agentAlertAttention)
                                Toggle(L("回答完了", "Done"), isOn: $store.settings.agentAlertDone)
                                Toggle(L("出错", "Error"), isOn: $store.settings.agentAlertError)
                            }
                            .toggleStyle(.checkbox)
                        } label: {
                            HelpLabel(L("提醒这些事件", "Alert When"),
                                      help: L("分别开关需要你确认、回答完了和出错三类桌面提醒。",
                                              "Choose which agent events trigger desktop pop-ups, notifications, and sounds."))
                        }
                    }
                    Toggle(L("今日 Token 达到近 7 天日均的两倍", "Daily tokens reach twice the 7-day average"), isOn: $store.settings.agentUsageAlerts)
                    Stepper(value: $store.settings.agentDailyBudget, in: 0...10000) {
                        LabeledContent(L("每日费用提醒", "Daily cost alert"),
                                       value: store.settings.agentDailyBudget > 0 ? "$\(store.settings.agentDailyBudget)" : L("关闭", "Off"))
                    }
                    Toggle(isOn: $store.settings.agentSessionAlerts) {
                        HelpLabel(L("会话异常提醒", "Session alerts"),
                                  help: L("工作中的会话 5 分钟内增加 100 万 Token，或连续 20 分钟没有可见更新时提醒。",
                                          "Alert when a working session adds 1M tokens in 5 minutes or has no visible updates for 20 minutes."))
                    }
                } header: { SettingsHeader(title: L("提醒", "Alerts"), symbol: "bell.fill", tint: .orange) }
                Section {
                    if let link { AgentSessionRows(monitor: link.agents) }
                } header: { SettingsHeader(title: L("近期会话", "Recent Sessions"), symbol: "bubble.left.and.bubble.right.fill", tint: .blue) }
                Section {
                    AgentHooksRows()
                } header: { SettingsHeader(title: L("工具接入", "Tool Integrations"), symbol: "terminal.fill", tint: .orange) }
            }
        }
        .formStyle(.grouped)
        .navigationTitle(L("Agent", "Agents"))
        .onAppear { link?.setAgentPageVisible(store.settings.agentIslandEnabled) }
        .onChange(of: store.settings.agentIslandEnabled) { _, on in link?.setAgentPageVisible(on) }
        .onDisappear { link?.setAgentPageVisible(false) }
    }
}

private struct AgentSessionRows: View {
    @ObservedObject var monitor: AgentMonitor

    var body: some View {
        if monitor.list.isEmpty {
            Text(L("还没有近期会话。配置下方的工具后，开始一轮对话。", "No recent sessions. Start a conversation after connecting a tool below."))
                .foregroundStyle(.secondary)
        }
        ForEach(monitor.list, id: \.sessionKey) { s in
            LabeledContent {
                Text(status(s.state)).foregroundStyle(s.state == .attention ? Color.orange : .secondary)
            } label: {
                VStack(alignment: .leading, spacing: 3) {
                    Text(DisplayLink.toolName(s.tool))
                    let project = (s.cwd as NSString).lastPathComponent
                    let detail = [project, s.title, s.message].filter { !$0.isEmpty }.joined(separator: " · ")
                    if !detail.isEmpty {
                        Text(detail).font(.caption).foregroundStyle(.secondary).lineLimit(1).help(detail)
                    }
                }
            }
        }
    }

    private func status(_ state: AgentSession.State) -> String {
        switch state {
        case .working: return L("运行中", "Working")
        case .attention: return L("等待确认", "Needs your OK")
        case .done: return L("已结束", "Done")
        case .error: return L("出错", "Error")
        }
    }
}

struct AgentHooksRows: View {
    @State private var claude = AgentHooks.claudePresent()
    @State private var claudeCurrent = AgentHooks.claudeInstalled()
    @State private var opencode = AgentHooks.opencodeInstalled
    @State private var opencodeCurrent = AgentHooks.opencodeCurrent
    @State private var antigravity = AgentHooks.antigravityPresent()
    @State private var antigravityCurrent = AgentHooks.antigravityCurrent()
    @State private var error: String?
    @State private var copiedTool: String?

    var body: some View {
        row("Claude Code", available: AgentHooks.claudeAvailable, installed: claude, current: claudeCurrent, update: {
            error = AgentHooks.setClaude(installed: true)
            claude = AgentHooks.claudePresent()
            claudeCurrent = AgentHooks.claudeInstalled()
        },
            help: L("在 ~/.claude/settings.json 里追加几条异步钩子（原有的配置不动，改之前备份为 settings.json.serverisland-backup）。对话回答完、需要你确认时，ServerIsland 会提醒。钩子从不替你批准或拒绝权限请求。",
                    "Adds a few async hooks to ~/.claude/settings.json (existing hooks are kept; a backup is saved as settings.json.serverisland-backup). ServerIsland then tells you when a reply is done or Claude needs your OK. The hooks never approve or deny anything.")) {
            error = AgentHooks.setClaude(installed: !claude)
            claude = AgentHooks.claudePresent()
            claudeCurrent = AgentHooks.claudeInstalled()
        }
        row("OpenCode", available: AgentHooks.opencodeAvailable, installed: opencode, current: opencodeCurrent, update: {
            error = AgentHooks.setOpenCode(installed: true)
            opencode = AgentHooks.opencodeInstalled
            opencodeCurrent = AgentHooks.opencodeCurrent
        },
            help: L("在 ~/.config/opencode/plugins/ 里放一个小插件，会话空闲、需要确认时通知 ServerIsland。卸载会删除这个文件。",
                    "Puts a small plugin in ~/.config/opencode/plugins/ that tells ServerIsland when a session is idle or needs your OK. Uninstall deletes it.")) {
            error = AgentHooks.setOpenCode(installed: !opencode)
            opencode = AgentHooks.opencodeInstalled
            opencodeCurrent = AgentHooks.opencodeCurrent
        }
        row("Antigravity", available: AgentHooks.antigravityAvailable, installed: antigravity, current: antigravityCurrent, update: {
            setAntigravity(true)
        },
            help: L("安装后，ServerIsland 会显示运行状态，并在整轮结束时提醒。请在 Antigravity 里确认钩子已启用。",
                    "Shows running status and alerts when the turn finishes. Check that the hooks are enabled in Antigravity.")) {
            setAntigravity(!antigravity)
        }
        LabeledContent {
            Text(AgentHooks.codexAvailable ? L("自动读取会话记录", "Reads sessions automatically") : L("未找到会话记录", "No session logs found"))
                .foregroundStyle(.secondary)
        } label: {
            HelpLabel("Codex", help: L("直接读取 ~/.codex/sessions 里的会话记录。", "Reads ~/.codex/sessions."))
        }
        manualRow("DeepSeek Harness", tool: "dsh",
                  help: L("保存为 JSON，并在 dsh-hooks-claude-code 桥接插件中把 configPath 指向该文件。", "Save as JSON, then set configPath in the dsh-hooks-claude-code bridge to that file."))
        manualRow("Kimi Code CLI", tool: "kimi",
                  help: L("将配置追加到 ~/.kimi-code/config.toml，然后新开会话。", "Append to ~/.kimi-code/config.toml, then start a new session."))
        manualRow("WorkBuddy", tool: "workbuddy",
                  help: L("将配置合并到 ~/.workbuddy/settings.json 的 hooks，再完全退出并重开 WorkBuddy。", "Merge into hooks in ~/.workbuddy/settings.json, then quit and reopen WorkBuddy."))
        if let error {
            Text(error).font(.caption).foregroundStyle(.red)
        }
    }

    private func manualRow(_ name: String, tool: String, help: String) -> some View {
        LabeledContent {
            Button(copiedTool == tool ? L("已复制", "Copied") : L("复制钩子配置", "Copy Hook Config")) {
                NSPasteboard.general.clearContents()
                if NSPasteboard.general.setString(AgentHooks.manualConfig(tool), forType: .string) { copiedTool = tool }
            }
        } label: {
            HelpLabel(name, help: help)
        }
    }

    private func setAntigravity(_ installed: Bool) {
        error = AgentHooks.setAntigravity(installed: installed)
        antigravity = AgentHooks.antigravityPresent()
        antigravityCurrent = AgentHooks.antigravityCurrent()
    }

    @ViewBuilder
    private func row(_ name: String, available: Bool, installed: Bool, current: Bool, update: @escaping () -> Void, help: String, toggle: @escaping () -> Void) -> some View {
        LabeledContent {
            if !available {
                Text(L("未安装", "Not installed")).foregroundStyle(.secondary)
            } else {
                HStack(spacing: 10) {
                    if installed {
                        Label(current ? L("已开启", "On") : L("需要更新", "Update needed"), systemImage: current ? "checkmark.circle.fill" : "arrow.triangle.2.circlepath")
                            .foregroundStyle(current ? Color.green : Color.orange).labelStyle(.titleAndIcon)
                        if !current { Button(L("更新", "Update"), action: update) }
                    }
                    Button(installed ? L("卸载", "Uninstall") : L("安装", "Install"), action: toggle)
                }
            }
        } label: {
            HelpLabel(L("\(name) 提醒", "\(name) Alerts"), help: help)
        }
    }
}
