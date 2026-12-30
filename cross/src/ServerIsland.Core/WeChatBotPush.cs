using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ServerIsland.Core.Ssh;
using static ServerIsland.Core.Lang;

namespace ServerIsland.Core;

/// 微信龙虾 Bot（iLink）推送通道：扫码绑定、按需刷新会话上下文、发送文本消息。与 Mac 版 WeChatBotPush.swift 对应。
///
/// - 独立于企业微信群机器人，可并行开启。
/// - 凭据整体序列化为 JSON 存进系统凭据库（账户 `wechat-ilink`），不写入 config.json 和日志。
/// - 平时不挂后台长轮询；仅在首次绑定激活或上下文失效点击"刷新会话"时调用 `getupdates`。
public sealed class WeChatBotPush
{
    public const string CredentialAccount = "wechat-ilink";
    public const string DefaultBaseUrl = "https://ilinkai.weixin.qq.com";
    public const string ChannelVersion = "1.0.3";
    public static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan ActivationBudget = TimeSpan.FromSeconds(180);

    static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    static readonly JsonSerializerOptions CredJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    public sealed record Credentials(
        [property: JsonPropertyName("bot_token")] string BotToken,
        [property: JsonPropertyName("baseurl")] string BaseUrl,
        [property: JsonPropertyName("ilink_bot_id")] string IlinkBotId,
        [property: JsonPropertyName("ilink_user_id")] string IlinkUserId,
        [property: JsonPropertyName("context_token")] string ContextToken,
        [property: JsonPropertyName("get_updates_buf")] string GetUpdatesBuf)
    {
        [JsonIgnore]
        public bool IsActivated => BotToken.Length > 0 && ContextToken.Length > 0 && IlinkUserId.Length > 0;
    }

    public enum BindStateKind { Idle, LoadingQr, WaitingScan, WaitingActivation, Failed }

    public sealed record BindState(BindStateKind Kind, string? QrContent = null, bool Scanned = false, string? Error = null)
    {
        public static readonly BindState Idle = new(BindStateKind.Idle);
        public static readonly BindState LoadingQr = new(BindStateKind.LoadingQr);
        public static readonly BindState WaitingActivation = new(BindStateKind.WaitingActivation);
        public static BindState WaitingScan(string content, bool scanned) => new(BindStateKind.WaitingScan, content, scanned);
        public static BindState Failed(string error) => new(BindStateKind.Failed, Error: error);
        public bool IsBusy => Kind is BindStateKind.LoadingQr or BindStateKind.WaitingScan or BindStateKind.WaitingActivation;
    }

    public enum SendOutcomeKind { Ok, TokenExpired, ContextExpired, ApiError, HttpError, EmptyResponse }
    public sealed record SendOutcome(SendOutcomeKind Kind, string Detail = "", int Code = 0);

    public sealed record UpdatesParseResult(string? Buf = null, string? UserId = null, string? ContextToken = null,
                                            int? ErrorCode = null, string? ErrorMessage = null);

    readonly ConfigStore _store;
    readonly bool _demo;
    Credentials? _cached;
    bool _loaded;
    bool _hasCredentials;
    CancellationTokenSource? _bindCts;

    public event Action? Changed;
    /// 懒加载凭据：未开启微信推送时不触发系统凭据库子进程，避免阻塞启动。
    public bool HasCredentials
    {
        get
        {
            if (!_loaded) EnsureLoaded();
            return _hasCredentials;
        }
        private set => _hasCredentials = value;
    }
    public bool IsActivated { get; private set; }
    public string? MaskedId { get; private set; }
    public BindState State { get; private set; } = BindState.Idle;
    public PhonePush.PushStatus? Status { get; private set; }
    /// 登录态过期（HTTP 401/403 或 -14）：暂停推送，提示重新扫码。
    public bool TokenExpired { get; private set; }
    /// 上下文失效或空响应：提示点击"刷新会话"并在微信发一句话。
    public bool ContextExpired { get; private set; }

    public WeChatBotPush(ConfigStore store, bool demo)
    {
        _store = store;
        _demo = demo;
    }

    /// 供 PhonePush 判断是否具备推送条件。
    public bool CanPush => HasCredentials && !TokenExpired && !ContextExpired;

    public Credentials? EnsureLoaded()
    {
        if (_loaded) return _cached;
        _loaded = true;
        if ((_demo && !PhonePush.DemoPush) || !_store.Persist) return null;
        var raw = CredentialStore.GetSecret(CredentialAccount);
        if (string.IsNullOrEmpty(raw))
        {
            ClearLoaded();
            return null;
        }
        try
        {
            var creds = JsonSerializer.Deserialize<Credentials>(raw, CredJson);
            if (creds == null) { ClearLoaded(); return null; }
            ApplyLoaded(creds);
            return creds;
        }
        catch
        {
            ClearLoaded();
            return null;
        }
    }

    void ClearLoaded()
    {
        _cached = null;
        HasCredentials = false;
        IsActivated = false;
        MaskedId = null;
    }

    void ApplyLoaded(Credentials creds)
    {
        _cached = creds;
        HasCredentials = creds.BotToken.Length > 0;
        IsActivated = creds.IsActivated;
        var src = creds.IlinkBotId.Length > 0 ? creds.IlinkBotId : creds.IlinkUserId;
        MaskedId = src.Length > 0 ? MaskId(src) : null;
    }

    bool Persist(Credentials creds)
    {
        var json = JsonSerializer.Serialize(creds, CredJson);
        if (!CredentialStore.SaveSecret(CredentialAccount, json, L("微信推送", "WeChat push"))) return false;
        _loaded = true;
        ApplyLoaded(creds);
        return true;
    }

    public void Unbind()
    {
        CancelBind();
        CredentialStore.DeleteSecret(CredentialAccount);
        _loaded = true;
        ClearLoaded();
        TokenExpired = false;
        ContextExpired = false;
        Status = null;
        DebugLog.Log("微信推送：已解除绑定");
        Changed?.Invoke();
    }

    public void CancelBind()
    {
        // 只取消并置空引用，CTS 由持有它的绑定协程在 finally 中安全 Dispose，避免 ObjectDisposedException 竞态。
        var cts = Interlocked.Exchange(ref _bindCts, null);
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        if (State.IsBusy)
        {
            State = BindState.Idle;
            Changed?.Invoke();
        }
    }

    /// 预览图用：不访问凭据库。
    public void PreviewState(bool activated, string? maskedId = null, PhonePush.PushStatus? status = null, BindState? bindState = null)
    {
        _loaded = true;
        HasCredentials = activated;
        IsActivated = activated;
        MaskedId = maskedId;
        Status = status;
        TokenExpired = false;
        ContextExpired = false;
        State = bindState ?? BindState.Idle;
    }

    // —— 扫码绑定与激活 ——

    public void StartBind(Action? onActivated = null)
    {
        var old = Interlocked.Exchange(ref _bindCts, null);
        try { old?.Cancel(); } catch (ObjectDisposedException) { }
        var cts = new CancellationTokenSource();
        _bindCts = cts;
        State = BindState.LoadingQr;
        Status = null;
        Changed?.Invoke();
        _ = RunBindFlow(onActivated, cts);
    }

    public void RefreshSession(Action? onActivated = null)
    {
        var creds = EnsureLoaded();
        if (creds == null || creds.BotToken.Length == 0)
        {
            State = BindState.Failed(L("尚未绑定，请先扫码绑定", "Not bound yet. Scan the QR code first."));
            Changed?.Invoke();
            return;
        }
        var old = Interlocked.Exchange(ref _bindCts, null);
        try { old?.Cancel(); } catch (ObjectDisposedException) { }
        var cts = new CancellationTokenSource();
        _bindCts = cts;
        State = BindState.WaitingActivation;
        Changed?.Invoke();
        _ = RunActivationLoop(creds, onActivated, cts);
    }

    async Task RunBindFlow(Action? onActivated, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            var (qrcode, qrContent) = await FetchQrCode(ct);
            if (ct.IsCancellationRequested) return;
            State = BindState.WaitingScan(qrContent, scanned: false);
            Changed?.Invoke();

            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                if (ct.IsCancellationRequested) return;
                var poll = await PollQrCodeStatus(qrcode, ct);
                switch (poll.Status)
                {
                    case "wait":
                        continue;
                    case "scaned":
                    case "scanned":
                        if (!State.Scanned)
                        {
                            State = BindState.WaitingScan(qrContent, scanned: true);
                            Changed?.Invoke();
                        }
                        break;
                    case "expired":
                        State = BindState.Failed(L("二维码已过期，请重新获取", "QR code expired. Try again."));
                        Changed?.Invoke();
                        return;
                    case "confirmed":
                        if (string.IsNullOrEmpty(poll.BotToken))
                        {
                            State = BindState.Failed(L("扫码确认成功，但未返回 token", "Confirmed, but no bot token was returned."));
                            Changed?.Invoke();
                            return;
                        }
                        var creds = new Credentials(
                            poll.BotToken,
                            EffectiveBaseUrl(poll.BaseUrl),
                            poll.BotId ?? "",
                            poll.UserId ?? "",
                            "",
                            "");
                        if (!Persist(creds))
                        {
                            State = BindState.Failed(L("保存到凭据库失败（Linux 需要 secret-tool）", "Couldn't save to the credential store (Linux needs secret-tool)"));
                            Changed?.Invoke();
                            return;
                        }
                        TokenExpired = false;
                        ContextExpired = false;
                        DebugLog.Log($"微信推送：扫码确认成功 {MaskedId ?? ""}，等待激活");
                        State = BindState.WaitingActivation;
                        Changed?.Invoke();
                        await RunActivationLoopCore(creds, onActivated, ct);
                        return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception e)
        {
            State = BindState.Failed(L("获取二维码失败：", "QR code error: ") + e.Message);
            DebugLog.Log("微信推送：扫码流程出错 " + e.Message);
            Changed?.Invoke();
        }
        finally
        {
            Interlocked.CompareExchange(ref _bindCts, null, cts);
            cts.Dispose();
        }
    }

    async Task RunActivationLoop(Credentials initial, Action? onActivated, CancellationTokenSource cts)
    {
        try
        {
            await RunActivationLoopCore(initial, onActivated, cts.Token);
        }
        catch (ObjectDisposedException) { }
        finally
        {
            Interlocked.CompareExchange(ref _bindCts, null, cts);
            cts.Dispose();
        }
    }

    async Task RunActivationLoopCore(Credentials initial, Action? onActivated, CancellationToken ct)
    {
        var creds = initial;
        var deadline = DateTime.UtcNow + ActivationBudget;
        while (!ct.IsCancellationRequested && DateTime.UtcNow < deadline)
        {
            try
            {
                var (code, raw) = await RequestGetUpdates(creds, ct);
                if (ct.IsCancellationRequested) return;
                if (code is 401 or 403)
                {
                    TokenExpired = true;
                    State = BindState.Failed(L("登录态已过期，请重新扫码绑定", "Session expired. Scan the QR code again."));
                    DebugLog.Log($"微信推送：getupdates 返回 HTTP {code}，需要重新扫码");
                    Changed?.Invoke();
                    return;
                }
                var parsed = ParseGetUpdatesResponse(raw);
                if (parsed.ErrorCode is { } err && err != 0)
                {
                    if (err == -14)
                    {
                        TokenExpired = true;
                        State = BindState.Failed(L("登录态已过期（-14），请重新扫码绑定", "Session expired (-14). Scan the QR code again."));
                    }
                    else
                    {
                        State = BindState.Failed(L($"拉取消息失败（{err}）", $"Failed to poll messages ({err})"));
                    }
                    Changed?.Invoke();
                    return;
                }
                if (!string.IsNullOrEmpty(parsed.Buf))
                    creds = creds with { GetUpdatesBuf = parsed.Buf };
                if (!string.IsNullOrEmpty(parsed.ContextToken))
                {
                    creds = creds with
                    {
                        ContextToken = parsed.ContextToken,
                        IlinkUserId = !string.IsNullOrEmpty(parsed.UserId) ? parsed.UserId : creds.IlinkUserId,
                    };
                    if (!Persist(creds))
                    {
                        State = BindState.Failed(L("保存到凭据库失败（Linux 需要 secret-tool）", "Couldn't save to the credential store (Linux needs secret-tool)"));
                        Changed?.Invoke();
                        return;
                    }
                    TokenExpired = false;
                    ContextExpired = false;
                    State = BindState.Idle;
                    Status = new PhonePush.PushStatus(DateTime.Now, true, L("会话已激活", "Session activated"));
                    DebugLog.Log($"微信推送：会话已激活 {MaskedId ?? ""}");
                    onActivated?.Invoke();
                    Changed?.Invoke();
                    return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (ObjectDisposedException) { return; }
            catch (OperationCanceledException)
            {
                // 单次长轮询超时属正常现象，继续下一轮
                continue;
            }
            catch (Exception e)
            {
                var msg = Scrub(e.Message, creds.BotToken);
                State = BindState.Failed(L("网络错误：", "Network error: ") + msg);
                DebugLog.Log("微信推送：激活出错 " + msg);
                Changed?.Invoke();
                return;
            }
        }
        if (!ct.IsCancellationRequested)
        {
            State = BindState.Failed(L("等待超时：请在微信向机器人发一句话后再试", "Timed out waiting for a message in WeChat. Try again."));
            Changed?.Invoke();
        }
    }

    // —— 发送消息 ——

    public Task SendTest() => Send(PhonePush.TestMessage(), retry: false, test: true);

    public async Task Send(string text, bool retry, bool test = false)
    {
        var creds = EnsureLoaded();
        if (creds == null || creds.BotToken.Length == 0) return;
        if (creds.ContextToken.Length == 0 || creds.IlinkUserId.Length == 0)
        {
            ContextExpired = true;
            Status = new PhonePush.PushStatus(DateTime.Now, false,
                L("请先在微信向机器人发一句话激活会话", "Send any message to the bot in WeChat to activate"));
            Changed?.Invoke();
            return;
        }
        var url = EffectiveBaseUrl(creds.BaseUrl) + "/ilink/bot/sendmessage";
        var content = PhonePush.Truncate(text);
        var payload = SendMessagePayload(content, creds.IlinkUserId, creds.ContextToken);
        var title = content.Split('\n')[0];
        try
        {
            using var req = MakeRequest(url, HttpMethod.Post, creds.BotToken, payload.ToJsonString());
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var resp = await Http.SendAsync(req, cts.Token);
            var raw = await resp.Content.ReadAsStringAsync(cts.Token);
            var outcome = ParseSendResponse((int)resp.StatusCode, raw);
            switch (outcome.Kind)
            {
                case SendOutcomeKind.Ok:
                    TokenExpired = false;
                    ContextExpired = false;
                    Status = new PhonePush.PushStatus(DateTime.Now, true, test ? L("测试消息已发送", "Test message sent") : title);
                    DebugLog.Log("微信推送：已发送 " + title);
                    break;
                case SendOutcomeKind.TokenExpired:
                    TokenExpired = true;
                    Status = new PhonePush.PushStatus(DateTime.Now, false, outcome.Detail);
                    DebugLog.Log($"微信推送失败（登录态过期）：{Scrub(outcome.Detail, creds.BotToken)} · {title}");
                    break;
                case SendOutcomeKind.ContextExpired:
                    ContextExpired = true;
                    Status = new PhonePush.PushStatus(DateTime.Now, false, outcome.Detail);
                    DebugLog.Log($"微信推送失败（上下文失效）：{Scrub(outcome.Detail, creds.BotToken)} · {title}");
                    break;
                case SendOutcomeKind.EmptyResponse:
                    ContextExpired = true;
                    var detail = L("服务端返回空响应，会话上下文可能已失效，请点击“刷新会话”",
                                   "Empty server response; context may have expired. Click Refresh Session.");
                    Status = new PhonePush.PushStatus(DateTime.Now, false, detail);
                    DebugLog.Log($"微信推送失败（空响应）：{title}");
                    break;
                case SendOutcomeKind.ApiError:
                    var apiMsg = $"{outcome.Code} {outcome.Detail}".Trim();
                    Status = new PhonePush.PushStatus(DateTime.Now, false, apiMsg);
                    DebugLog.Log($"微信推送失败（{outcome.Code}）：{Scrub(outcome.Detail, creds.BotToken)} · {title}");
                    break;
                case SendOutcomeKind.HttpError:
                    var httpMsg = $"HTTP {outcome.Code}" + (outcome.Detail.Length == 0 ? "" : " " + outcome.Detail);
                    Status = new PhonePush.PushStatus(DateTime.Now, false, httpMsg);
                    DebugLog.Log($"微信推送失败（HTTP {outcome.Code}）：{Scrub(outcome.Detail, creds.BotToken)} · {title}");
                    break;
            }
            Changed?.Invoke();
        }
        catch (Exception e)
        {
            var m = Scrub(e.Message, creds.BotToken);
            Status = new PhonePush.PushStatus(DateTime.Now, false, L("网络错误：", "Network error: ") + m);
            DebugLog.Log($"微信推送失败（网络）：{m} · {title}" + (retry ? "，30 秒后重试" : ""));
            Changed?.Invoke();
            if (retry)
            {
                await Task.Delay(TimeSpan.FromSeconds(30));
                if (CanPush && _store.Settings.PhonePush.WechatEnabled)
                    await Send(text, retry: false);
            }
        }
    }

    // —— 底层接口 ——

    sealed record QrPollResponse(string Status, string? BaseUrl, string? BotToken, string? BotId, string? UserId);

    async Task<(string QrCode, string Content)> FetchQrCode(CancellationToken ct)
    {
        using var req = MakeRequest(DefaultBaseUrl + "/ilink/bot/get_bot_qrcode?bot_type=3", HttpMethod.Get, null);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        using var resp = await Http.SendAsync(req, cts.Token);
        var raw = await resp.Content.ReadAsStringAsync(cts.Token);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        var qr = root.TryGetProperty("qrcode", out var q) ? q.GetString() : null;
        var content = root.TryGetProperty("qrcode_img_content", out var c) ? c.GetString() : null;
        if (string.IsNullOrEmpty(qr) || string.IsNullOrEmpty(content))
            throw new InvalidOperationException(L("服务端未返回有效二维码", "Server did not return a valid QR code"));
        return (qr, content);
    }

    async Task<QrPollResponse> PollQrCodeStatus(string qrcode, CancellationToken ct)
    {
        var url = DefaultBaseUrl + "/ilink/bot/get_qrcode_status?qrcode=" + Uri.EscapeDataString(qrcode);
        using var req = MakeRequest(url, HttpMethod.Get, null);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        using var resp = await Http.SendAsync(req, cts.Token);
        var raw = await resp.Content.ReadAsStringAsync(cts.Token);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        string? Str(string k) => root.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return new QrPollResponse(Str("status") ?? "wait", Str("baseurl"), Str("bot_token"), Str("ilink_bot_id"), Str("ilink_user_id"));
    }

    async Task<(int Code, string Raw)> RequestGetUpdates(Credentials creds, CancellationToken ct)
    {
        var url = EffectiveBaseUrl(creds.BaseUrl) + "/ilink/bot/getupdates";
        using var req = MakeRequest(url, HttpMethod.Post, creds.BotToken, GetUpdatesPayload(creds.GetUpdatesBuf).ToJsonString());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(PollTimeout);
        using var resp = await Http.SendAsync(req, cts.Token);
        var raw = await resp.Content.ReadAsStringAsync(cts.Token);
        return ((int)resp.StatusCode, raw);
    }

    // —— 纯函数（供自检与网络层共用） ——

    public static string MakeWechatUin()
    {
        var v = (uint)Random.Shared.NextInt64(1, (long)uint.MaxValue + 1);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(v.ToString()));
    }

    public static string EffectiveBaseUrl(string? raw)
    {
        var s = (raw ?? "").Trim().TrimEnd('/');
        return s.Length == 0 ? DefaultBaseUrl : s;
    }

    public static HttpRequestMessage MakeRequest(string url, HttpMethod method, string? token, string? jsonBody = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("X-WECHAT-UIN", MakeWechatUin());
        if (!string.IsNullOrEmpty(token))
        {
            req.Headers.TryAddWithoutValidation("AuthorizationType", "ilink_bot_token");
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        }
        if (jsonBody != null)
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        else
            req.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        return req;
    }

    public static JsonObject GetUpdatesPayload(string buf) => new()
    {
        ["get_updates_buf"] = buf,
        ["base_info"] = new JsonObject { ["channel_version"] = ChannelVersion },
    };

    public static JsonObject SendMessagePayload(string text, string toUserId, string contextToken, string? clientId = null) => new()
    {
        ["msg"] = new JsonObject
        {
            ["from_user_id"] = "",
            ["to_user_id"] = toUserId,
            ["client_id"] = clientId ?? Guid.NewGuid().ToString("D").ToLowerInvariant(),
            ["message_type"] = 2,
            ["message_state"] = 2,
            ["context_token"] = contextToken,
            ["item_list"] = new JsonArray
            {
                new JsonObject { ["type"] = 1, ["text_item"] = new JsonObject { ["text"] = text } },
            },
        },
        ["base_info"] = new JsonObject { ["channel_version"] = ChannelVersion },
    };

    public static UpdatesParseResult ParseGetUpdatesResponse(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return new();
            var root = doc.RootElement;
            var errCode = ExtractErrorCode(root);
            var errMsg = FirstString(root, "errmsg", "err_msg", "msg");
            var buf = FirstString(root, "get_updates_buf");
            string? foundCtx = null, foundUser = null;
            if (root.TryGetProperty("msgs", out var msgs) && msgs.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in msgs.EnumerateArray())
                {
                    if (m.ValueKind != JsonValueKind.Object) continue;
                    var ctx = FirstString(m, "context_token");
                    if (!string.IsNullOrEmpty(ctx))
                    {
                        foundCtx = ctx;
                        var uid = FirstString(m, "from_user_id");
                        if (!string.IsNullOrEmpty(uid)) foundUser = uid;
                    }
                }
            }
            return new UpdatesParseResult(buf, foundUser, foundCtx, errCode, errMsg);
        }
        catch { return new(); }
    }

    public static SendOutcome ParseSendResponse(int statusCode, string raw)
    {
        if (statusCode is 401 or 403)
            return new(SendOutcomeKind.TokenExpired,
                L($"登录态已过期（HTTP {statusCode}），请重新扫码绑定", $"Session expired (HTTP {statusCode}). Scan the QR code again."), statusCode);
        JsonDocument? doc = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(raw)) doc = JsonDocument.Parse(raw);
        }
        catch { }
        using (doc)
        {
            if (doc?.RootElement.ValueKind == JsonValueKind.Object)
            {
                var root = doc.RootElement;
                if (ExtractErrorCode(root) is { } err && err != 0)
                {
                    var msg = FirstString(root, "errmsg", "err_msg", "msg") ?? "";
                    if (err == -14)
                        return new(SendOutcomeKind.TokenExpired, L("登录态已过期（-14），请重新扫码绑定", "Session expired (-14). Scan the QR code again."), err);
                    if (msg.Contains("context", StringComparison.OrdinalIgnoreCase))
                        return new(SendOutcomeKind.ContextExpired,
                            L("会话上下文已失效，请点击“刷新会话”并在微信向机器人发一句话",
                              "Context expired. Click Refresh Session and send a message in WeChat."), err);
                    return new(SendOutcomeKind.ApiError, msg, err);
                }
                if (statusCode == 200 && ExtractMessageId(root) is { } mid)
                    return new(SendOutcomeKind.Ok, mid);
            }
            if (statusCode != 200)
            {
                var preview = raw.Length > 200 ? raw[..200].Trim() : raw.Trim();
                return new(SendOutcomeKind.HttpError, preview, statusCode);
            }
            return new(SendOutcomeKind.EmptyResponse);
        }
    }

    static int? ExtractErrorCode(JsonElement obj)
    {
        foreach (var key in new[] { "ret", "errcode" })
            if (obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n))
                return n;
        return null;
    }

    static string? ExtractMessageId(JsonElement obj)
    {
        if (!obj.TryGetProperty("message_id", out var v)) return null;
        if (v.ValueKind == JsonValueKind.String)
        {
            var s = (v.GetString() ?? "").Trim();
            return s.Length > 0 && s != "0" ? s : null;
        }
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n > 0)
            return n.ToString();
        return null;
    }

    static string? FirstString(JsonElement obj, params string[] keys)
    {
        foreach (var k in keys)
            if (obj.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
        return null;
    }

    public static string MaskId(string raw) => raw.Length <= 6 ? "****" : raw[..2] + "****" + raw[^4..];

    public static string Scrub(string s, string token) => token.Length == 0 ? s : s.Replace(token, "****");
}
