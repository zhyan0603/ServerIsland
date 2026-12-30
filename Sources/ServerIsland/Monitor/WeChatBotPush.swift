import AppKit
import CoreImage
import Foundation

/// 微信龙虾 Bot（iLink）推送通道：扫码绑定、按需刷新会话上下文、发送文本消息。
///
/// - 独立于企业微信群机器人，可并行开启。
/// - 凭据整体序列化为 JSON 存进系统钥匙串（账户 `wechat-ilink`），不写入 config.json 和日志。
/// - 平时不挂后台长轮询；仅在首次绑定激活或上下文失效点击"刷新会话"时调用 `getupdates`。
@MainActor
final class WeChatBotPush: ObservableObject {
    nonisolated static let keychainAccount = "wechat-ilink"
    nonisolated static let defaultBaseURL = "https://ilinkai.weixin.qq.com"
    nonisolated static let channelVersion = "1.0.3"
    nonisolated static let pollTimeout: TimeInterval = 45
    nonisolated static let activationBudget: TimeInterval = 180

    struct Credentials: Codable, Equatable {
        var botToken: String
        var baseURL: String
        var ilinkBotID: String
        var ilinkUserID: String
        var contextToken: String
        var getUpdatesBuf: String

        enum CodingKeys: String, CodingKey {
            case botToken = "bot_token"
            case baseURL = "baseurl"
            case ilinkBotID = "ilink_bot_id"
            case ilinkUserID = "ilink_user_id"
            case contextToken = "context_token"
            case getUpdatesBuf = "get_updates_buf"
        }

        var isActivated: Bool { !botToken.isEmpty && !contextToken.isEmpty && !ilinkUserID.isEmpty }
    }

    enum BindState: Equatable {
        case idle
        case loadingQR
        case waitingScan(qrContent: String, scanned: Bool)
        case waitingActivation
        case failed(String)

        var isBusy: Bool {
            switch self {
            case .loadingQR, .waitingScan, .waitingActivation: return true
            case .idle, .failed: return false
            }
        }
    }

    enum SendOutcome: Equatable {
        case ok(messageID: String)
        case tokenExpired(String)
        case contextExpired(String)
        case apiError(Int, String)
        case httpError(Int, String)
        case emptyResponse
    }

    struct UpdatesParseResult: Equatable {
        var buf: String?
        var userID: String?
        var contextToken: String?
        var errorCode: Int?
        var errorMessage: String?
    }

    @Published private(set) var hasCredentials = false
    @Published private(set) var isActivated = false
    @Published private(set) var maskedID: String?
    @Published private(set) var bindState: BindState = .idle
    @Published private(set) var status: PhonePush.Status?
    /// 登录态过期（HTTP 401/403 或 -14）：暂停推送，提示重新扫码。
    @Published private(set) var tokenExpired = false
    /// 上下文失效或空响应：提示点击"刷新会话"并在微信发一句话。
    @Published private(set) var contextExpired = false

    private let demo: Bool
    private var cached: Credentials?
    private var loadedFromKeychain = false
    private var bindTask: Task<Void, Never>?

    init(demo: Bool) {
        self.demo = demo
        hasCredentials = (!demo || PhonePush.demoPush) && Keychain.hasSecret(Self.keychainAccount)
    }

    /// 供 PhonePush 判断是否具备推送条件（不主动触发钥匙串弹窗）。
    var canPush: Bool { hasCredentials && !tokenExpired && !contextExpired }

    /// 仅在设置页打开或实际发送时懒加载钥匙串凭据。
    @discardableResult
    func ensureLoaded() -> Credentials? {
        if loadedFromKeychain { return cached }
        loadedFromKeychain = true
        guard !demo || PhonePush.demoPush else { return nil }
        guard let raw = Keychain.secret(Self.keychainAccount),
              let creds = try? JSONDecoder().decode(Credentials.self, from: Data(raw.utf8)) else {
            cached = nil
            hasCredentials = false
            isActivated = false
            maskedID = nil
            return nil
        }
        applyLoaded(creds)
        return creds
    }

    private func applyLoaded(_ creds: Credentials) {
        cached = creds
        hasCredentials = !creds.botToken.isEmpty
        isActivated = creds.isActivated
        let idSource = creds.ilinkBotID.isEmpty ? creds.ilinkUserID : creds.ilinkBotID
        maskedID = idSource.isEmpty ? nil : Self.maskID(idSource)
    }

    @discardableResult
    private func persist(_ creds: Credentials) -> Bool {
        guard let data = try? JSONEncoder().encode(creds),
              let json = String(data: data, encoding: .utf8),
              Keychain.saveSecret(json, account: Self.keychainAccount, label: L("微信推送", "WeChat push")) else {
            return false
        }
        loadedFromKeychain = true
        applyLoaded(creds)
        return true
    }

    func unbind() {
        cancelBind()
        Keychain.deleteSecret(Self.keychainAccount)
        cached = nil
        loadedFromKeychain = true
        hasCredentials = false
        isActivated = false
        maskedID = nil
        tokenExpired = false
        contextExpired = false
        status = nil
        DebugLog.log("微信推送：已解除绑定")
    }

    func cancelBind() {
        bindTask?.cancel()
        bindTask = nil
        if bindState.isBusy { bindState = .idle }
    }

    /// 预览图用：不访问钥匙串。
    func previewState(activated: Bool, maskedID: String? = nil, status: PhonePush.Status? = nil) {
        loadedFromKeychain = true
        hasCredentials = activated
        isActivated = activated
        self.maskedID = maskedID
        self.status = status
        tokenExpired = false
        contextExpired = false
        bindState = .idle
    }

    // MARK: - 扫码绑定与激活

    /// 开始扫码绑定；首次激活成功后会调用 `onActivated`（用于自动开启总开关）。
    func startBind(onActivated: @escaping @MainActor () -> Void = {}) {
        bindTask?.cancel()
        bindState = .loadingQR
        status = nil
        bindTask = Task { [weak self] in
            await self?.runBindFlow(onActivated: onActivated)
        }
    }

    /// 刷新会话上下文（或继续完成未激活的绑定）：长轮询 `getupdates`，等待用户在微信发一句话。
    func refreshSession(onActivated: @escaping @MainActor () -> Void = {}) {
        guard let creds = ensureLoaded(), !creds.botToken.isEmpty else {
            bindState = .failed(L("尚未绑定，请先扫码绑定", "Not bound yet. Scan the QR code first."))
            return
        }
        bindTask?.cancel()
        bindState = .waitingActivation
        bindTask = Task { [weak self] in
            await self?.runActivationLoop(initial: creds, onActivated: onActivated)
        }
    }

    private func runBindFlow(onActivated: @escaping @MainActor () -> Void) async {
        do {
            let (qrcode, qrContent) = try await fetchQRCode()
            guard !Task.isCancelled else { return }
            bindState = .waitingScan(qrContent: qrContent, scanned: false)

            while !Task.isCancelled {
                try await Task.sleep(for: .seconds(2))
                guard !Task.isCancelled else { return }
                let poll = try await pollQRCodeStatus(qrcode: qrcode)
                switch poll.status {
                case "wait":
                    continue
                case "scaned", "scanned":
                    bindState = .waitingScan(qrContent: qrContent, scanned: true)
                case "expired":
                    bindState = .failed(L("二维码已过期，请重新获取", "QR code expired. Try again."))
                    return
                case "confirmed":
                    guard let token = poll.botToken, !token.isEmpty else {
                        bindState = .failed(L("扫码确认成功，但未返回 token", "Confirmed, but no bot token was returned."))
                        return
                    }
                    let creds = Credentials(
                        botToken: token,
                        baseURL: Self.effectiveBaseURL(poll.baseURL),
                        ilinkBotID: poll.botID ?? "",
                        ilinkUserID: poll.userID ?? "",
                        contextToken: "",
                        getUpdatesBuf: ""
                    )
                    guard persist(creds) else {
                        bindState = .failed(L("保存到钥匙串失败", "Couldn't save to the keychain"))
                        return
                    }
                    tokenExpired = false
                    contextExpired = false
                    DebugLog.log("微信推送：扫码确认成功 \(maskedID ?? "")，等待激活")
                    bindState = .waitingActivation
                    await runActivationLoop(initial: creds, onActivated: onActivated)
                    return
                default:
                    continue
                }
            }
        } catch is CancellationError {
            return
        } catch {
            bindState = .failed(L("获取二维码失败：", "QR code error: ") + error.localizedDescription)
            DebugLog.log("微信推送：扫码流程出错 \(error.localizedDescription)")
        }
    }

    private func runActivationLoop(initial: Credentials, onActivated: @escaping @MainActor () -> Void) async {
        var creds = initial
        let deadline = Date().addingTimeInterval(Self.activationBudget)
        while !Task.isCancelled, Date() < deadline {
            do {
                let (code, data) = try await requestGetUpdates(creds: creds)
                guard !Task.isCancelled else { return }
                if code == 401 || code == 403 {
                    tokenExpired = true
                    bindState = .failed(L("登录态已过期，请重新扫码绑定", "Session expired. Scan the QR code again."))
                    DebugLog.log("微信推送：getupdates 返回 HTTP \(code)，需要重新扫码")
                    return
                }
                let parsed = Self.parseGetUpdatesResponse(data: data)
                if let err = parsed.errorCode, err != 0 {
                    if err == -14 {
                        tokenExpired = true
                        bindState = .failed(L("登录态已过期（-14），请重新扫码绑定", "Session expired (-14). Scan the QR code again."))
                        return
                    }
                    bindState = .failed(L("拉取消息失败（\(err)）", "Failed to poll messages (\(err))"))
                    return
                }
                if let buf = parsed.buf, !buf.isEmpty {
                    creds.getUpdatesBuf = buf
                }
                if let ctx = parsed.contextToken, !ctx.isEmpty {
                    creds.contextToken = ctx
                    if let uid = parsed.userID, !uid.isEmpty {
                        creds.ilinkUserID = uid
                    }
                    guard persist(creds) else {
                        bindState = .failed(L("保存到钥匙串失败", "Couldn't save to the keychain"))
                        return
                    }
                    tokenExpired = false
                    contextExpired = false
                    bindState = .idle
                    status = PhonePush.Status(date: Date(), ok: true, message: L("会话已激活", "Session activated"))
                    DebugLog.log("微信推送：会话已激活 \(maskedID ?? "")")
                    onActivated()
                    return
                }
            } catch is CancellationError {
                return
            } catch let e as URLError where e.code == .timedOut {
                // 长轮询挂起超时属正常现象，继续下一轮
                continue
            } catch {
                let msg = Self.scrub(error.localizedDescription, token: creds.botToken)
                bindState = .failed(L("网络错误：", "Network error: ") + msg)
                DebugLog.log("微信推送：激活出错 \(msg)")
                return
            }
        }
        if !Task.isCancelled {
            bindState = .failed(L("等待超时：请在微信向机器人发一句话后再试", "Timed out waiting for a message in WeChat. Try again."))
        }
    }

    // MARK: - 发送消息

    func sendTest() async {
        await send(PhonePush.testMessage(), retry: false, test: true)
    }

    func send(_ text: String, retry: Bool, test: Bool = false, shouldRetry: (@MainActor () -> Bool)? = nil) async {
        guard let creds = ensureLoaded(), !creds.botToken.isEmpty else { return }
        guard !creds.contextToken.isEmpty, !creds.ilinkUserID.isEmpty else {
            contextExpired = true
            status = PhonePush.Status(date: Date(), ok: false, message: L("请先在微信向机器人发一句话激活会话", "Send any message to the bot in WeChat to activate"))
            return
        }
        let base = Self.effectiveBaseURL(creds.baseURL)
        guard let url = URL(string: base + "/ilink/bot/sendmessage") else { return }
        let content = PhonePush.truncate(text)
        let payload = Self.sendMessagePayload(text: content, toUserID: creds.ilinkUserID, contextToken: creds.contextToken)
        var req = Self.makeRequest(url: url, method: "POST", token: creds.botToken, timeout: 15)
        req.httpBody = try? JSONSerialization.data(withJSONObject: payload)
        let title = content.components(separatedBy: "\n").first ?? ""

        do {
            let (data, resp) = try await URLSession.shared.data(for: req)
            let code = (resp as? HTTPURLResponse)?.statusCode ?? 0
            switch Self.parseSendResponse(statusCode: code, data: data) {
            case .ok:
                tokenExpired = false
                contextExpired = false
                status = PhonePush.Status(date: Date(), ok: true, message: test ? L("测试消息已发送", "Test message sent") : title)
                DebugLog.log("微信推送：已发送 \(title)")
            case .tokenExpired(let detail):
                tokenExpired = true
                status = PhonePush.Status(date: Date(), ok: false, message: detail)
                DebugLog.log("微信推送失败（登录态过期）：\(Self.scrub(detail, token: creds.botToken)) · \(title)")
            case .contextExpired(let detail):
                contextExpired = true
                status = PhonePush.Status(date: Date(), ok: false, message: detail)
                DebugLog.log("微信推送失败（上下文失效）：\(Self.scrub(detail, token: creds.botToken)) · \(title)")
            case .emptyResponse:
                contextExpired = true
                let detail = L("服务端返回空响应，会话上下文可能已失效，请点击“刷新会话”", "Empty server response; context may have expired. Click Refresh Session.")
                status = PhonePush.Status(date: Date(), ok: false, message: detail)
                DebugLog.log("微信推送失败（空响应）：\(title)")
            case .apiError(let err, let msg):
                let detail = "\(err) \(msg)".trimmingCharacters(in: .whitespaces)
                status = PhonePush.Status(date: Date(), ok: false, message: detail)
                DebugLog.log("微信推送失败（\(err)）：\(Self.scrub(msg, token: creds.botToken)) · \(title)")
            case .httpError(let httpCode, let preview):
                let detail = "HTTP \(httpCode)" + (preview.isEmpty ? "" : " \(preview)")
                status = PhonePush.Status(date: Date(), ok: false, message: detail)
                DebugLog.log("微信推送失败（HTTP \(httpCode)）：\(Self.scrub(preview, token: creds.botToken)) · \(title)")
            }
        } catch {
            let m = Self.scrub(error.localizedDescription, token: creds.botToken)
            status = PhonePush.Status(date: Date(), ok: false, message: L("网络错误：", "Network error: ") + m)
            DebugLog.log("微信推送失败（网络）：\(m) · \(title)" + (retry ? "，30 秒后重试" : ""))
            if retry {
                try? await Task.sleep(for: .seconds(30))
                // 重试前再次确认凭据与总开关仍有效，避免等待期间关闭推送或解绑后仍重发。
                guard canPush && (shouldRetry?() ?? true) else { return }
                await send(text, retry: false)
            }
        }
    }

    // MARK: - 底层接口

    private struct QRPollResponse {
        var status: String
        var baseURL: String?
        var botToken: String?
        var botID: String?
        var userID: String?
    }

    private func fetchQRCode() async throws -> (qrcode: String, content: String) {
        guard let url = URL(string: Self.defaultBaseURL + "/ilink/bot/get_bot_qrcode?bot_type=3") else {
            throw NSError(domain: "WeChatBotPush", code: -2,
                          userInfo: [NSLocalizedDescriptionKey: L("无效的二维码接口地址", "Invalid QR code API URL")])
        }
        let req = Self.makeRequest(url: url, method: "GET", token: nil, timeout: 15)
        let (data, _) = try await URLSession.shared.data(for: req)
        let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
        guard let qrcode = obj?["qrcode"] as? String, !qrcode.isEmpty,
              let content = obj?["qrcode_img_content"] as? String, !content.isEmpty else {
            throw NSError(domain: "WeChatBotPush", code: -1,
                          userInfo: [NSLocalizedDescriptionKey: L("服务端未返回有效二维码", "Server did not return a valid QR code")])
        }
        return (qrcode, content)
    }

    private func pollQRCodeStatus(qrcode: String) async throws -> QRPollResponse {
        guard var comps = URLComponents(string: Self.defaultBaseURL + "/ilink/bot/get_qrcode_status") else {
            throw NSError(domain: "WeChatBotPush", code: -2,
                          userInfo: [NSLocalizedDescriptionKey: L("无效的扫码状态接口地址", "Invalid QR status API URL")])
        }
        comps.queryItems = [URLQueryItem(name: "qrcode", value: qrcode)]
        guard let url = comps.url else {
            throw NSError(domain: "WeChatBotPush", code: -2,
                          userInfo: [NSLocalizedDescriptionKey: L("无法构造扫码状态查询地址", "Couldn't build QR status query URL")])
        }
        let req = Self.makeRequest(url: url, method: "GET", token: nil, timeout: 15)
        let (data, _) = try await URLSession.shared.data(for: req)
        let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
        return QRPollResponse(
            status: obj?["status"] as? String ?? "wait",
            baseURL: obj?["baseurl"] as? String,
            botToken: obj?["bot_token"] as? String,
            botID: obj?["ilink_bot_id"] as? String,
            userID: obj?["ilink_user_id"] as? String
        )
    }

    private func requestGetUpdates(creds: Credentials) async throws -> (Int, Data) {
        let base = Self.effectiveBaseURL(creds.baseURL)
        guard let url = URL(string: base + "/ilink/bot/getupdates") else {
            throw NSError(domain: "WeChatBotPush", code: -2,
                          userInfo: [NSLocalizedDescriptionKey: L("无效的服务地址：", "Invalid server URL: ") + base])
        }
        var req = Self.makeRequest(url: url, method: "POST", token: creds.botToken, timeout: Self.pollTimeout)
        req.httpBody = try? JSONSerialization.data(withJSONObject: Self.getUpdatesPayload(buf: creds.getUpdatesBuf))
        let (data, resp) = try await URLSession.shared.data(for: req)
        return ((resp as? HTTPURLResponse)?.statusCode ?? 0, data)
    }

    // MARK: - 纯函数（供自检与网络层共用）

    nonisolated static func makeWechatUIN() -> String {
        let value = UInt32.random(in: 1...UInt32.max)
        return Data(String(value).utf8).base64EncodedString()
    }

    nonisolated static func effectiveBaseURL(_ raw: String?) -> String {
        var s = (raw ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        while s.hasSuffix("/") { s.removeLast() }
        return s.isEmpty ? defaultBaseURL : s
    }

    nonisolated static func makeRequest(url: URL, method: String, token: String?, timeout: TimeInterval) -> URLRequest {
        var req = URLRequest(url: url, timeoutInterval: timeout)
        req.httpMethod = method
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        req.setValue(makeWechatUIN(), forHTTPHeaderField: "X-WECHAT-UIN")
        if let token, !token.isEmpty {
            req.setValue("ilink_bot_token", forHTTPHeaderField: "AuthorizationType")
            req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        }
        return req
    }

    nonisolated static func getUpdatesPayload(buf: String) -> [String: Any] {
        [
            "get_updates_buf": buf,
            "base_info": ["channel_version": channelVersion],
        ]
    }

    nonisolated static func sendMessagePayload(text: String, toUserID: String, contextToken: String,
                                               clientID: String = UUID().uuidString.lowercased()) -> [String: Any] {
        [
            "msg": [
                "from_user_id": "",
                "to_user_id": toUserID,
                "client_id": clientID,
                "message_type": 2,
                "message_state": 2,
                "context_token": contextToken,
                "item_list": [
                    ["type": 1, "text_item": ["text": text]]
                ],
            ],
            "base_info": ["channel_version": channelVersion],
        ]
    }

    nonisolated static func parseGetUpdatesResponse(data: Data) -> UpdatesParseResult {
        guard let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else {
            return UpdatesParseResult()
        }
        let errCode = extractErrorCode(obj)
        let errMsg = (obj["errmsg"] as? String) ?? (obj["err_msg"] as? String) ?? (obj["msg"] as? String)
        let buf = obj["get_updates_buf"] as? String
        var foundCtx: String?
        var foundUser: String?
        if let msgs = obj["msgs"] as? [[String: Any]] {
            for m in msgs {
                if let ctx = m["context_token"] as? String, !ctx.isEmpty {
                    foundCtx = ctx
                    if let uid = m["from_user_id"] as? String, !uid.isEmpty {
                        foundUser = uid
                    }
                }
            }
        }
        return UpdatesParseResult(buf: buf, userID: foundUser, contextToken: foundCtx, errorCode: errCode, errorMessage: errMsg)
    }

    nonisolated static func parseSendResponse(statusCode: Int, data: Data) -> SendOutcome {
        if statusCode == 401 || statusCode == 403 {
            return .tokenExpired(L("登录态已过期（HTTP \(statusCode)），请重新扫码绑定",
                                   "Session expired (HTTP \(statusCode)). Scan the QR code again."))
        }
        let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
        if let obj, let err = extractErrorCode(obj), err != 0 {
            let msg = (obj["errmsg"] as? String) ?? (obj["err_msg"] as? String) ?? (obj["msg"] as? String) ?? ""
            if err == -14 {
                return .tokenExpired(L("登录态已过期（-14），请重新扫码绑定", "Session expired (-14). Scan the QR code again."))
            }
            if msg.localizedCaseInsensitiveContains("context") {
                return .contextExpired(L("会话上下文已失效，请点击“刷新会话”并在微信向机器人发一句话",
                                         "Context expired. Click Refresh Session and send a message in WeChat."))
            }
            return .apiError(err, msg)
        }
        guard statusCode == 200 else {
            let preview = String(decoding: data.prefix(200), as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
            return .httpError(statusCode, preview)
        }
        if let obj, let mid = extractMessageID(obj) {
            return .ok(messageID: mid)
        }
        return .emptyResponse
    }

    private nonisolated static func extractErrorCode(_ obj: [String: Any]) -> Int? {
        for key in ["ret", "errcode"] {
            if let num = obj[key] as? NSNumber, CFGetTypeID(num) != CFBooleanGetTypeID() {
                return num.intValue
            }
        }
        return nil
    }

    private nonisolated static func extractMessageID(_ obj: [String: Any]) -> String? {
        guard let raw = obj["message_id"] else { return nil }
        if let s = raw as? String {
            let trimmed = s.trimmingCharacters(in: .whitespacesAndNewlines)
            return (!trimmed.isEmpty && trimmed != "0") ? trimmed : nil
        }
        if let num = raw as? NSNumber, CFGetTypeID(num) != CFBooleanGetTypeID() {
            let v = num.int64Value
            return v > 0 ? String(v) : nil
        }
        return nil
    }

    nonisolated static func maskID(_ raw: String) -> String {
        guard raw.count > 6 else { return "****" }
        return String(raw.prefix(2)) + "****" + String(raw.suffix(4))
    }

    nonisolated static func scrub(_ s: String, token: String) -> String {
        token.isEmpty ? s : s.replacingOccurrences(of: token, with: "****")
    }

    /// 用 CoreImage 渲染二维码为清晰的 NSImage。
    nonisolated static func generateQRImage(from content: String, scale: CGFloat = 6) -> NSImage? {
        guard let filter = CIFilter(name: "CIQRCodeGenerator") else { return nil }
        filter.setValue(Data(content.utf8), forKey: "inputMessage")
        filter.setValue("M", forKey: "inputCorrectionLevel")
        guard let output = filter.outputImage else { return nil }
        let transformed = output.transformed(by: CGAffineTransform(scaleX: scale, y: scale))
        let ctx = CIContext(options: [.useSoftwareRenderer: true])
        if let cg = ctx.createCGImage(transformed, from: transformed.extent) {
            return NSImage(cgImage: cg, size: NSSize(width: transformed.extent.width, height: transformed.extent.height))
        }
        let rep = NSCIImageRep(ciImage: transformed)
        let img = NSImage(size: rep.size)
        img.addRepresentation(rep)
        return img.size.width > 0 ? img : nil
    }
}
