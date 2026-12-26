import Foundation

/// 自检：微信龙虾 Bot（iLink）协议构造、响应解析、静默丢弃保护、二维码生成、设置兼容。不联网。
enum SelfTestWeChatBot {
    static func run(_ check: (Bool, String) -> Void) {
        // —— X-WECHAT-UIN 与基址回退 ——
        let uin = WeChatBotPush.makeWechatUIN()
        let decodedUIN = Data(base64Encoded: uin).flatMap { String(data: $0, encoding: .utf8) }
        check(decodedUIN.flatMap { UInt32($0) } != nil, "微信推送：X-WECHAT-UIN 是随机 UInt32 十进制的 Base64")
        check(WeChatBotPush.effectiveBaseURL(nil) == WeChatBotPush.defaultBaseURL
              && WeChatBotPush.effectiveBaseURL("  ") == WeChatBotPush.defaultBaseURL
              && WeChatBotPush.effectiveBaseURL("https://example.com/") == "https://example.com",
              "微信推送：baseurl 为空回退默认地址并去掉尾斜杠")

        // —— 请求头与鉴权 ——
        let req = WeChatBotPush.makeRequest(url: URL(string: "https://ilinkai.weixin.qq.com/ilink/bot/sendmessage")!,
                                            method: "POST", token: "tok-secret-123", timeout: 15)
        check(req.value(forHTTPHeaderField: "Content-Type") == "application/json"
              && req.value(forHTTPHeaderField: "AuthorizationType") == "ilink_bot_token"
              && req.value(forHTTPHeaderField: "Authorization") == "Bearer tok-secret-123"
              && !(req.value(forHTTPHeaderField: "X-WECHAT-UIN") ?? "").isEmpty,
              "微信推送：通用头与鉴权头格式")

        // —— sendmessage 请求体 ——
        let payload = WeChatBotPush.sendMessagePayload(text: "hello", toUserID: "u1", contextToken: "ctx1", clientID: "cid-1")
        let msg = payload["msg"] as? [String: Any]
        let baseInfo = payload["base_info"] as? [String: Any]
        let items = msg?["item_list"] as? [[String: Any]]
        let textItem = items?.first?["text_item"] as? [String: Any]
        check(msg?["from_user_id"] as? String == ""
              && msg?["to_user_id"] as? String == "u1"
              && msg?["client_id"] as? String == "cid-1"
              && msg?["message_type"] as? Int == 2
              && msg?["message_state"] as? Int == 2
              && msg?["context_token"] as? String == "ctx1"
              && items?.first?["type"] as? Int == 1
              && textItem?["text"] as? String == "hello"
              && baseInfo?["channel_version"] as? String == "1.0.3",
              "微信推送：sendmessage 请求体字段完整")

        // —— sendmessage 响应解析与静默丢弃保护 ——
        let okData = Data(#"{"message_id": 7541043960111136776}"#.utf8)
        check(WeChatBotPush.parseSendResponse(statusCode: 200, data: okData) == .ok(messageID: "7541043960111136776"),
              "微信推送：有效 message_id 判定成功")
        check(WeChatBotPush.parseSendResponse(statusCode: 200, data: Data("{}".utf8)) == .emptyResponse,
              "微信推送：HTTP 200 空对象 {} 拦截为静默丢弃")
        if case .tokenExpired = WeChatBotPush.parseSendResponse(statusCode: 401, data: Data()) {
            check(true, "微信推送：HTTP 401 识别为登录态过期")
        } else {
            check(false, "微信推送：HTTP 401 识别为登录态过期")
        }
        if case .tokenExpired = WeChatBotPush.parseSendResponse(statusCode: 200, data: Data(#"{"ret":-14,"errmsg":"expired"}"#.utf8)) {
            check(true, "微信推送：ret -14 识别为登录态过期")
        } else {
            check(false, "微信推送：ret -14 识别为登录态过期")
        }
        if case .contextExpired = WeChatBotPush.parseSendResponse(statusCode: 200, data: Data(#"{"errcode":1001,"errmsg":"invalid context_token"}"#.utf8)) {
            check(true, "微信推送：context_token 失效错误识别")
        } else {
            check(false, "微信推送：context_token 失效错误识别")
        }

        // —— getupdates 响应解析 ——
        let updJSON = #"{"get_updates_buf":"buf-2","msgs":[{"from_user_id":"user-a","context_token":"ctx-a"}]}"#
        let upd = WeChatBotPush.parseGetUpdatesResponse(data: Data(updJSON.utf8))
        check(upd.buf == "buf-2" && upd.userID == "user-a" && upd.contextToken == "ctx-a" && upd.errorCode == nil,
              "微信推送：getupdates 提取 context_token 与 from_user_id")

        // —— 脱敏、凭据序列化与二维码渲染 ——
        check(WeChatBotPush.maskID("bot_12345678") == "bo****5678"
              && !WeChatBotPush.scrub("failed token=sec999", token: "sec999").contains("sec999"),
              "微信推送：ID 与 token 日志脱敏")
        let creds = WeChatBotPush.Credentials(botToken: "t", baseURL: "https://example.com", ilinkBotID: "b",
                                              ilinkUserID: "u", contextToken: "c", getUpdatesBuf: "g")
        if let raw = try? JSONEncoder().encode(creds),
           let decoded = try? JSONDecoder().decode(WeChatBotPush.Credentials.self, from: raw) {
            check(decoded == creds && decoded.isActivated, "微信推送：凭据 JSON 编解码")
        } else {
            check(false, "微信推送：凭据 JSON 编解码")
        }
        check(WeChatBotPush.generateQRImage(from: "https://liteapp.weixin.qq.com/q/test") != nil,
              "微信推送：CoreImage 生成二维码图片")

        // —— 设置项兼容旧配置 ——
        if let old = try? JSONDecoder().decode(PhonePushSettings.self, from: Data(#"{"enabled":false}"#.utf8)) {
            check(!old.wechatEnabled, "微信推送：旧配置缺 wechatEnabled 时默认关闭")
        } else {
            check(false, "微信推送：旧配置缺 wechatEnabled 时默认关闭")
        }
        var st = PhonePushSettings()
        st.wechatEnabled = true
        st.agents = true
        check(st.wantsAgents, "微信推送：仅开启微信龙虾 Bot 时也支持 Agent 推送")
    }
}
