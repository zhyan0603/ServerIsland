import SwiftUI

/// 设置 → 手机推送中的独立区块：微信龙虾 Bot（iLink）扫码绑定与测试。
struct WeChatBotSection: View {
    @ObservedObject var store: ConfigStore
    @ObservedObject var bot: WeChatBotPush
    @State private var testing = false
    @State private var confirmUnbind = false

    private var s: Binding<PhonePushSettings> { $store.settings.phonePush }

    var body: some View {
        Section {
            Toggle(isOn: s.wechatEnabled) {
                HelpLabel(L("推送到微信（龙虾 Bot）", "Push to WeChat (ClawBot)"),
                          help: L("扫码绑定微信龙虾机器人后，由这台电脑直接把提醒发到你的微信。与企业微信群机器人相互独立，可以同时开启；共用下方的推送内容、合并与勿扰设置。",
                                  "Bind a WeChat ClawBot via QR code so this computer sends alerts directly to your WeChat. Works alongside the WeCom bot and shares the filter, batching, and quiet-hours settings below."))
            }

            bindRow

            if case .waitingScan(let content, let scanned) = bot.bindState {
                qrView(content: content, scanned: scanned)
            }

            if bot.hasCredentials && bot.isActivated && !bot.bindState.isBusy {
                LabeledContent(L("测试", "Test")) {
                    HStack(spacing: 8) {
                        if let st = bot.status {
                            Image(systemName: st.ok ? "checkmark.circle.fill" : "exclamationmark.triangle.fill")
                                .foregroundStyle(st.ok ? .green : .orange)
                            Text(Format.relative(st.date) + " · " + st.message)
                                .foregroundStyle(.secondary).lineLimit(1).truncationMode(.tail)
                        }
                        Button(testing ? L("发送中…", "Sending…") : L("发送测试消息", "Send Test Message")) {
                            testing = true
                            Task { await bot.sendTest(); testing = false }
                        }
                        .disabled(testing)
                    }
                }
            }

            if bot.tokenExpired {
                Label(L("微信登录态已过期，推送已暂停。请点击“重新扫码”完成绑定。",
                        "WeChat session expired and pushing is paused. Click Re-scan to bind again."),
                      systemImage: "exclamationmark.triangle.fill")
                    .foregroundStyle(.orange).font(.callout)
            } else if bot.contextExpired {
                Label(L("微信会话上下文已失效，推送已暂停。请点击“刷新会话”并在微信向机器人发一句话。",
                        "WeChat context expired and pushing is paused. Click Refresh Session and send any message to the bot in WeChat."),
                      systemImage: "exclamationmark.triangle.fill")
                    .foregroundStyle(.orange).font(.callout)
            }
        } header: {
            SettingsHeader(title: L("微信龙虾 Bot", "WeChat ClawBot"), symbol: "message.fill", tint: .green)
        } footer: {
            VStack(alignment: .leading, spacing: 4) {
                footnote(L("绑定步骤：点击“扫码绑定” → 用微信扫码并确认 → 在微信向机器人发送任意一句话完成激活。",
                           "Setup: click Bind via QR Code → scan and confirm in WeChat → send any message to the bot in WeChat to activate."))
                footnote(L("凭据只存在系统钥匙串里，不写进配置文件和日志；平时不挂后台长连接，只在激活或刷新会话时短时拉取。",
                           "Credentials are kept only in the system keychain, never in the settings file or logs. No persistent background connection is kept."))
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        .onAppear {
            if bot.hasCredentials { bot.ensureLoaded() }
        }
        .onDisappear {
            bot.cancelBind()
        }
    }

    @ViewBuilder
    private var bindRow: some View {
        LabeledContent(L("微信机器人", "WeChat bot")) {
            VStack(alignment: .trailing, spacing: 6) {
                switch bot.bindState {
                case .loadingQR:
                    HStack(spacing: 8) {
                        ProgressView().controlSize(.small)
                        Text(L("正在获取二维码…", "Loading QR code…")).foregroundStyle(.secondary)
                        Button(L("取消", "Cancel")) { bot.cancelBind() }
                    }
                case .waitingScan(_, let scanned):
                    HStack(spacing: 8) {
                        ProgressView().controlSize(.small)
                        Text(scanned ? L("已扫码，请在微信点击确认…", "Scanned — confirm in WeChat…")
                                     : L("等待微信扫码…", "Waiting for scan…"))
                            .foregroundStyle(.secondary)
                        Button(L("取消", "Cancel")) { bot.cancelBind() }
                    }
                case .waitingActivation:
                    HStack(spacing: 8) {
                        ProgressView().controlSize(.small)
                        Text(L("请在微信向机器人发一句话激活…", "Send any message to the bot in WeChat…"))
                            .foregroundStyle(.secondary)
                        Button(L("取消", "Cancel")) { bot.cancelBind() }
                    }
                case .failed(let msg):
                    VStack(alignment: .trailing, spacing: 6) {
                        HStack(spacing: 8) {
                            if bot.hasCredentials {
                                Button(L("刷新会话", "Refresh Session")) { startRefresh() }
                            }
                            Button(L("重新扫码", "Scan Again")) { startBind() }
                        }
                        Text(msg).font(.caption).foregroundStyle(.orange).multilineTextAlignment(.trailing)
                    }
                case .idle:
                    if bot.hasCredentials {
                        HStack(spacing: 8) {
                            if bot.isActivated {
                                Text(L("已绑定 ", "Bound ") + (bot.maskedID ?? "****"))
                                    .foregroundStyle(.secondary).monospaced()
                                Button(L("刷新会话", "Refresh Session")) { startRefresh() }
                            } else {
                                Text(L("待激活", "Needs activation")).foregroundStyle(.orange)
                                Button(L("等待激活", "Activate")) { startRefresh() }
                            }
                            Button(L("重新扫码", "Re-scan")) { startBind() }
                            Button(L("解绑", "Unbind"), role: .destructive) { confirmUnbind = true }
                                .confirmationDialog(L("解除微信龙虾 Bot 绑定？", "Unbind WeChat ClawBot?"), isPresented: $confirmUnbind) {
                                    Button(L("解绑", "Unbind"), role: .destructive) { bot.unbind() }
                                } message: {
                                    Text(L("将从钥匙串删除保存的凭据，之后不再通过微信推送。", "Saved credentials will be removed from the keychain and WeChat pushing will stop."))
                                }
                        }
                    } else {
                        Button(L("扫码绑定", "Bind via QR Code")) { startBind() }
                    }
                }
            }
        }
    }

    @ViewBuilder
    private func qrView(content: String, scanned: Bool) -> some View {
        VStack(spacing: 8) {
            if let img = WeChatBotPush.generateQRImage(from: content, scale: 6) {
                Image(nsImage: img)
                    .interpolation(.none)
                    .resizable()
                    .frame(width: 168, height: 168)
                    .padding(10)
                    .background(Color.white)
                    .clipShape(RoundedRectangle(cornerRadius: 8))
            }
            Text(scanned
                 ? L("已在微信扫码，请在手机上点击确认", "QR scanned — tap Confirm on your phone")
                 : L("请使用微信扫描上方二维码", "Scan this QR code with WeChat"))
                .font(.caption)
                .foregroundStyle(.secondary)
        }
        .frame(maxWidth: .infinity)
        .padding(.vertical, 6)
    }

    private func startBind() {
        bot.startBind {
            if !store.settings.phonePush.wechatEnabled {
                store.settings.phonePush.wechatEnabled = true
            }
        }
    }

    private func startRefresh() {
        bot.refreshSession {
            if !store.settings.phonePush.wechatEnabled {
                store.settings.phonePush.wechatEnabled = true
            }
        }
    }

    private func footnote(_ text: String) -> some View {
        Text(text)
            .font(.caption).foregroundStyle(.secondary)
            .multilineTextAlignment(.leading)
            .fixedSize(horizontal: false, vertical: true)
            .frame(maxWidth: .infinity, alignment: .leading)
    }
}
