using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ServerIsland.Core;
using static ServerIsland.Core.Lang;

namespace ServerIsland.Desktop.Settings;

public sealed class AgentPage(SettingsWindow window, SettingsKit k, ConfigStore store, DisplayLink? link)
{
    static readonly Color Tint = Color.Parse("#FF9500");
    readonly ContentControl _sessions = new();

    public Control Build()
    {
        var enabled = store.Settings.AgentIslandEnabled;
        var topRows = new List<Control?>
        {
            k.ToggleRow(L("启用 AgentIsland", "Enable AgentIsland"),
                L("在灵动岛、桌宠、工作台和托盘菜单里显示 AI 编程工具的会话与 Token 用量。关闭后隐藏全部入口并停止后台采集，已安装的钩子和偏好会保留。",
                  "Show AI coding-tool sessions and token usage in the island, desktop pet, workbench, and tray menu. Turning this off hides all entry points and stops background polling while keeping your hooks and preferences."),
                enabled, value =>
                {
                    store.Settings.AgentIslandEnabled = value;
                    store.Touch();
                    link?.SetAgentPageVisible(value);
                    window.RefreshPage();
                }),
        };
        if (enabled)
        {
            topRows.Add(k.Row(L("默认优先", "Default Priority"),
                L("默认打开时显示哪一侧。关闭自动切换时始终按这里打开；开启自动切换时，两边都在忙或都空闲时按这里优先。",
                  "Which view opens by default. Without auto-switch it always opens here; with auto-switch this side takes priority when both are busy or both are idle."),
                k.Combo(Enum.GetValues<IslandStartMode>().Select(m => (m, m.ShortLabel())), store.Settings.IslandStartMode,
                    v => { store.Settings.IslandStartMode = v; store.Touch(); })));
            topRows.Add(k.ToggleRow(L("空闲时自动切换", "Auto-Switch When Idle"),
                L("优先的一侧没有运行中任务、而另一侧正在忙碌时自动切换过去。关闭后只通过手动点击切换。",
                  "Automatically switches to the other view when the preferred side is idle and the other side is active. Turn off to switch manually only."),
                store.Settings.AgentAutoSwitch, value => { store.Settings.AgentAutoSwitch = value; store.Touch(); }));
        }
        var col = new StackPanel
        {
            Spacing = 18,
            Children =
            {
                k.Text(L("Agent", "Agents"), 22, FontWeight.Bold),
                k.Section("AgentIsland", "wand", Tint, topRows,
                    enabled ? null : L("已关闭 AgentIsland。之前配置的桌面提醒、远端采集和工具钩子均已保留，重新开启即可恢复。",
                                       "AgentIsland is off. Your desktop alerts, remote agent settings, and tool hooks are preserved and will resume if you turn it back on.")),
            },
        };
        if (!enabled) return col;

        UpdateSessions();
        CheckBox Check(string title, bool value, Action<bool> set)
        {
            var cb = new CheckBox { IsChecked = value, Content = k.Text(title), MinWidth = 0 };
            cb.IsCheckedChanged += (_, _) => { set(cb.IsChecked == true); store.Touch(); };
            return cb;
        }
        var alertKinds = k.Row(L("提醒这些事件", "Alert When"),
            L("分别开关需要你确认、回答完了和出错三类桌面提醒。",
              "Choose which agent events trigger desktop pop-ups, notifications, and sounds."),
            new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 14,
                Children =
                {
                    Check(L("需要你确认", "Needs you"), store.Settings.AgentAlertAttention, v => store.Settings.AgentAlertAttention = v),
                    Check(L("回答完了", "Done"), store.Settings.AgentAlertDone, v => store.Settings.AgentAlertDone = v),
                    Check(L("出错", "Error"), store.Settings.AgentAlertError, v => store.Settings.AgentAlertError = v),
                },
            });
        alertKinds.IsVisible = store.Settings.AgentDesktopAlerts;
        var budget = new NumericUpDown { Minimum = 0, Maximum = 10000, Increment = 1, FormatString = "0", Width = 116, Value = store.Settings.AgentDailyBudget };
        budget.ValueChanged += (_, _) => { if (budget.Value is decimal v) { store.Settings.AgentDailyBudget = (int)v; store.Touch(); } };
        col.Children.Add(k.Section(L("提醒", "Alerts"), "bell", Tint, [
            k.ToggleRow(L("本机提醒", "Desktop Alerts"),
                L("需要确认、回答结束或出错时，按通用设置在电脑上显示弹窗、发系统通知或播放提示音。",
                  "Use your General settings for desktop alerts when a session needs your OK, finishes, or fails."),
                store.Settings.AgentDesktopAlerts, value => { store.Settings.AgentDesktopAlerts = value; alertKinds.IsVisible = value; store.Touch(); }),
            alertKinds,
            k.ToggleRow(L("今日 Token 达到近 7 天日均的两倍", "Daily tokens reach twice the 7-day average"),
                L("每天至多提醒一次", "At most once per day"), store.Settings.AgentUsageAlerts,
                v => { store.Settings.AgentUsageAlerts = v; store.Touch(); }),
            k.Row(L("每日费用提醒 · USD", "Daily cost alert · USD"), L("设为 0 关闭", "Set to 0 to disable"), budget),
            k.ToggleRow(L("会话异常提醒", "Session alerts"),
                L("工作中的会话 5 分钟内增加 100 万 Token，或连续 20 分钟没有可见更新时提醒。",
                  "Alert when a working session adds 1M tokens in 5 minutes or has no visible updates for 20 minutes."),
                store.Settings.AgentSessionAlerts, v => { store.Settings.AgentSessionAlerts = v; store.Touch(); }),
        ]));
        col.Children.Add(_sessions);
        col.Children.Add(Integrations());
        return col;
    }

    public Action? Attach()
    {
        if (link == null) return null;
        link.AgentListChanged += UpdateSessions;
        link.SetAgentPageVisible(store.Settings.AgentIslandEnabled);
        return () =>
        {
            link.AgentListChanged -= UpdateSessions;
            link.SetAgentPageVisible(false);
        };
    }

    void UpdateSessions()
    {
        var rows = new List<Control>();
        if (link != null)
            foreach (var session in link.AgentList)
            {
                var status = session.State switch
                {
                    AgentState.Working => L("运行中", "Working"),
                    AgentState.Attention => L("等待确认", "Needs your OK"),
                    AgentState.Error => L("出错", "Error"),
                    _ => L("已结束", "Done"),
                };
                var project = Path.GetFileName(session.Cwd.TrimEnd('/', '\\'));
                var detail = string.Join(" · ", new[] { project, session.Title, session.Message }.Where(x => !string.IsNullOrEmpty(x)));
                var left = new StackPanel { Spacing = 3 };
                left.Children.Add(k.Text(DisplayLink.ToolName(session.Tool)));
                if (detail.Length != 0)
                {
                    var note = k.Text(detail, 11.5, c: k.P.Secondary);
                    ToolTip.SetTip(note, detail);
                    left.Children.Add(note);
                }
                rows.Add(k.Row(left, k.Text(status, 13, c: session.State == AgentState.Attention ? Tint : k.P.Secondary)));
            }
        if (rows.Count == 0)
            rows.Add(k.Text(L("还没有近期会话。配置下方的工具后，开始一轮对话。",
                              "No recent sessions. Start a conversation after connecting a tool below."), c: k.P.Secondary, wrap: true));
        _sessions.Content = k.Section(L("近期会话", "Recent Sessions"), "list", Color.Parse("#0A84FF"), rows);
    }

    Control ManualRow(string name, string tool, string help)
    {
        Button? button = null;
        button = k.Button(L("复制钩子配置", "Copy Hook Config"), async () =>
        {
            if (window.Clipboard is not { } clipboard) return;
            await clipboard.SetTextAsync(AgentHooks.ManualConfig(tool));
            button!.Content = L("已复制", "Copied");
        });
        return k.Row(name, help, button);
    }

    Control Integrations()
    {
        var error = k.Status(Color.Parse("#E5484D"));
        Control Row(string name, bool available, bool installed, bool current, Func<string?> update, Func<string?> toggle, string help)
        {
            Control right;
            if (!available) right = k.Text(L("未安装", "Not installed"), 13, c: k.P.Secondary);
            else
            {
                var box = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                if (installed)
                {
                    box.Children.Add(k.Text(current ? L("已开启", "On") : L("需要更新", "Update needed"), 13,
                                            c: current ? Color.Parse("#2EAD87") : Color.Parse("#E8890C")));
                    if (!current) box.Children.Add(k.Button(L("更新", "Update"), () => { error.Text = update() ?? ""; if (error.Text.Length == 0) window.RefreshPage(); }));
                }
                box.Children.Add(k.Button(installed ? L("卸载", "Uninstall") : L("安装", "Install"), () => { error.Text = toggle() ?? ""; if (error.Text.Length == 0) window.RefreshPage(); }));
                right = box;
            }
            return k.Row(L($"{name} 提醒", $"{name} Alerts"), help, right);
        }
        var claude = AgentHooks.ClaudePresent();
        var opencode = AgentHooks.OpenCodeInstalled;
        var antigravity = AgentHooks.AntigravityPresent();
        return k.Section(L("工具接入", "Tool Integrations"), "terminal", Color.Parse("#FF9500"), [
            Row("Claude Code", AgentHooks.ClaudeAvailable, claude, AgentHooks.ClaudeInstalled() && AgentHooks.ClaudePointsHere(),
                () => AgentHooks.SetClaude(true), () => AgentHooks.SetClaude(!claude),
                L("在 ~/.claude/settings.json 里追加几条异步钩子（原有的配置不动，改之前备份为 settings.json.serverisland-backup）。对话回答完、需要你确认时，ServerIsland 会提醒。钩子从不替你批准或拒绝权限请求。",
                  "Adds a few async hooks to ~/.claude/settings.json (existing hooks are kept; a backup is saved as settings.json.serverisland-backup). ServerIsland then tells you when a reply is done or Claude needs your OK. The hooks never approve or deny anything.")),
            Row("OpenCode", AgentHooks.OpenCodeAvailable, opencode, AgentHooks.OpenCodeCurrent,
                () => AgentHooks.SetOpenCode(true), () => AgentHooks.SetOpenCode(!opencode),
                L("在 ~/.config/opencode/plugins/ 里放一个小插件，会话空闲、需要确认时通知 ServerIsland。卸载会删除这个文件。",
                  "Puts a small plugin in ~/.config/opencode/plugins/ that tells ServerIsland when a session is idle or needs your OK. Uninstall deletes it.")),
            Row("Antigravity", AgentHooks.AntigravityAvailable, antigravity, AgentHooks.AntigravityCurrent(),
                () => AgentHooks.SetAntigravity(true), () => AgentHooks.SetAntigravity(!antigravity),
                L("安装后，ServerIsland 会显示运行状态，并在整轮结束时提醒。请在 Antigravity 里确认钩子已启用。",
                  "Shows running status and alerts when the turn finishes. Check that the hooks are enabled in Antigravity.")),
            k.Row("Codex",
                L("直接读取 ~/.codex/sessions 里的会话记录。", "Reads ~/.codex/sessions."),
                k.Text(AgentHooks.CodexAvailable ? L("自动读取会话记录", "Reads sessions automatically") : L("未找到会话记录", "No session logs found"), 13, c: k.P.Secondary)),
            ManualRow("DeepSeek Harness", "dsh",
                L("保存为 JSON，并在 dsh-hooks-claude-code 桥接插件中把 configPath 指向该文件。", "Save as JSON, then set configPath in the dsh-hooks-claude-code bridge to that file.")),
            ManualRow("Kimi Code CLI", "kimi",
                L("将配置追加到 ~/.kimi-code/config.toml，然后新开会话。", "Append to ~/.kimi-code/config.toml, then start a new session.")),
            ManualRow("WorkBuddy", "workbuddy",
                L("将配置合并到 ~/.workbuddy/settings.json 的 hooks，再完全退出并重开 WorkBuddy。", "Merge into hooks in ~/.workbuddy/settings.json, then quit and reopen WorkBuddy.")),
            error,
        ]);
    }
}
