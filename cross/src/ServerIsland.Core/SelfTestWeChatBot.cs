using System.Text;
using System.Text.Json;

namespace ServerIsland.Core;

/// 自检：微信龙虾 Bot（iLink）协议构造、响应解析、静默丢弃保护、二维码编码、设置兼容。不联网。与 Swift 版 SelfTestWeChatBot.swift 对应。
public static class SelfTestWeChatBot
{
    public static void Run(Action<bool, string> check)
    {
        // —— X-WECHAT-UIN 与基址回退 ——
        var uin = WeChatBotPush.MakeWechatUin();
        bool uinOk = false;
        try { uinOk = uint.TryParse(Encoding.UTF8.GetString(Convert.FromBase64String(uin)), out _); } catch { }
        check(uinOk, "微信推送：X-WECHAT-UIN 是随机 UInt32 十进制的 Base64");
        check(WeChatBotPush.EffectiveBaseUrl(null) == WeChatBotPush.DefaultBaseUrl
              && WeChatBotPush.EffectiveBaseUrl("  ") == WeChatBotPush.DefaultBaseUrl
              && WeChatBotPush.EffectiveBaseUrl("https://example.com/") == "https://example.com",
              "微信推送：baseurl 为空回退默认地址并去掉尾斜杠");

        // —— 请求头与鉴权 ——
        using var req = WeChatBotPush.MakeRequest("https://ilinkai.weixin.qq.com/ilink/bot/sendmessage",
            HttpMethod.Post, "tok-secret-123", "{}");
        check(req.Content?.Headers.ContentType?.MediaType == "application/json"
              && req.Headers.GetValues("AuthorizationType").FirstOrDefault() == "ilink_bot_token"
              && req.Headers.GetValues("Authorization").FirstOrDefault() == "Bearer tok-secret-123"
              && !string.IsNullOrEmpty(req.Headers.GetValues("X-WECHAT-UIN").FirstOrDefault()),
              "微信推送：通用头与鉴权头格式");

        // —— sendmessage 请求体 ——
        var payload = WeChatBotPush.SendMessagePayload("hello", "u1", "ctx1", "cid-1");
        var msg = payload["msg"]?.AsObject();
        var baseInfo = payload["base_info"]?.AsObject();
        var item0 = msg?["item_list"]?.AsArray().FirstOrDefault()?.AsObject();
        var textItem = item0?["text_item"]?.AsObject();
        check(msg?["from_user_id"]?.GetValue<string>() == ""
              && msg?["to_user_id"]?.GetValue<string>() == "u1"
              && msg?["client_id"]?.GetValue<string>() == "cid-1"
              && msg?["message_type"]?.GetValue<int>() == 2
              && msg?["message_state"]?.GetValue<int>() == 2
              && msg?["context_token"]?.GetValue<string>() == "ctx1"
              && item0?["type"]?.GetValue<int>() == 1
              && textItem?["text"]?.GetValue<string>() == "hello"
              && baseInfo?["channel_version"]?.GetValue<string>() == "1.0.3",
              "微信推送：sendmessage 请求体字段完整");

        // —— sendmessage 响应解析与静默丢弃保护 ——
        var okRes = WeChatBotPush.ParseSendResponse(200, """{"message_id": 7541043960111136776}""");
        check(okRes.Kind == WeChatBotPush.SendOutcomeKind.Ok && okRes.Detail == "7541043960111136776",
              "微信推送：有效 message_id 判定成功");
        check(WeChatBotPush.ParseSendResponse(200, "{}").Kind == WeChatBotPush.SendOutcomeKind.EmptyResponse,
              "微信推送：HTTP 200 空对象 {} 拦截为静默丢弃");
        check(WeChatBotPush.ParseSendResponse(401, "").Kind == WeChatBotPush.SendOutcomeKind.TokenExpired,
              "微信推送：HTTP 401 识别为登录态过期");
        check(WeChatBotPush.ParseSendResponse(200, """{"ret":-14,"errmsg":"expired"}""").Kind == WeChatBotPush.SendOutcomeKind.TokenExpired,
              "微信推送：ret -14 识别为登录态过期");
        check(WeChatBotPush.ParseSendResponse(200, """{"errcode":1001,"errmsg":"invalid context_token"}""").Kind == WeChatBotPush.SendOutcomeKind.ContextExpired,
              "微信推送：context_token 失效错误识别");

        // —— getupdates 响应解析 ——
        var upd = WeChatBotPush.ParseGetUpdatesResponse("""{"get_updates_buf":"buf-2","msgs":[{"from_user_id":"user-a","context_token":"ctx-a"}]}""");
        check(upd.Buf == "buf-2" && upd.UserId == "user-a" && upd.ContextToken == "ctx-a" && upd.ErrorCode == null,
              "微信推送：getupdates 提取 context_token 与 from_user_id");

        // —— 脱敏、凭据序列化与二维码矩阵 ——
        check(WeChatBotPush.MaskId("bot_12345678") == "bo****5678"
              && !WeChatBotPush.Scrub("failed token=sec999", "sec999").Contains("sec999"),
              "微信推送：ID 与 token 日志脱敏");
        var creds = new WeChatBotPush.Credentials("t", "https://example.com", "b", "u", "c", "g");
        var raw = JsonSerializer.Serialize(creds);
        var decoded = JsonSerializer.Deserialize<WeChatBotPush.Credentials>(raw);
        check(decoded == creds && decoded.IsActivated && raw.Contains("\"bot_token\""),
              "微信推送：凭据 JSON 编解码");
        var qr = QrCode.Encode("https://liteapp.weixin.qq.com/q/test");
        check(qr != null && qr.GetLength(0) >= 25 && qr.GetLength(0) == qr.GetLength(1)
              && qr[0, 0] && qr[3, 3] && !qr[1, 1] && qr[qr.GetLength(0) - 8, 8],
              "微信推送：纯 C# 二维码编码（定位图与固定黑点）");

        // —— 设置项兼容旧配置 ——
        var old = JsonSerializer.Deserialize<PhonePushSettings>("""{"enabled":false}""", Json.Options)!;
        check(!old.WechatEnabled, "微信推送：旧配置缺 wechatEnabled 时默认关闭");
        var st = new PhonePushSettings { WechatEnabled = true, Agents = true };
        check(st.WantsAgents, "微信推送：仅开启微信龙虾 Bot 时也支持 Agent 推送");
    }
}
