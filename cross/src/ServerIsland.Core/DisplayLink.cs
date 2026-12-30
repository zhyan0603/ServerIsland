using System.IO.Ports;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static ServerIsland.Core.Lang;

namespace ServerIsland.Core;

/// 副屏的蓝牙通道（各平台各自实现：Windows 用 WinRT，见 Desktop/Platform）。收发的都是"一行一条 JSON"。
/// 回调可能在任意线程上触发；DisplayLink 会转回界面线程。
public interface IDisplayBle
{
    /// 连上、配好对、订阅了通知，可以握手了。
    Action? OnReady { get; set; }
    Action<string>? OnLine { get; set; }
    Action? OnDisconnect { get; set; }
    /// 发一条完整的消息（带换行）；没就绪或队列满时返回 false。实现要按 MTU 切块，并且只替换还没开始发送的同类快照。
    bool Write(byte[] data, string? kind);
    /// 断开重连（握手超时时用）。
    void Reconnect();
    void Stop();
}

/// 外接副屏（ESP32-S3 + AMOLED，固件暂不进仓库）：把当前状态和提醒通过 USB 串口推过去（和 Mac 版 DisplayLink.swift 对应，协议相同）。
/// 只连 Espressif 的设备（USB 厂商号 0x303a），而且要先握手：发 hi，对方回 hello 才算副屏。
/// 在界面线程上创建和 Start：计时器的 await 回到界面线程，串口读到的行也 Post 回界面线程。
public sealed class DisplayLink
{
    public const int EspressifVendorID = 0x303a;

    readonly MonitorEngine _engine;
    readonly ConfigStore _store;
    SynchronizationContext? _ui;
    SerialLink? _port;
    bool _usbReady;
    IDisplayBle? _ble;
    bool _bleReady;
    int _bleHandshake;
    /// 现在用哪条通道：USB 优先，没有 USB 时用蓝牙。
    public enum Transport { Usb, Ble }
    public Transport? Current { get; private set; }
    /// 平台的蓝牙实现（没有就是不支持蓝牙）。在界面线程上调用。
    public Func<IDisplayBle?>? BleFactory;
    public bool BluetoothSupported => BleFactory != null;
    bool _started;
    /// 不是副屏固件（握手没回应）的设备，本次运行内不再尝试。
    readonly HashSet<string> _rejected = [];
    int _handshake;
    int _snapVersion;
    string _extrasKey = "";
    bool _lastLockSync;
    bool _locked;

    /// 电脑是否锁屏（由界面层按平台提供；没有就当作没锁）。在后台线程上调用。
    public Func<bool>? IsLocked;
    /// 连接状态、板子设置、电量、配网状态变化时（设置页据此刷新）。在界面线程上触发。
    public event Action? Changed;

    /// 仅自检注入：模拟已握手通道的发送成功 / 失败。
    internal Func<Transport, JsonObject, bool>? TestWrite;
    internal void ReceiveForTest(string line, Transport from) => Handle(line, from);
    internal void DisconnectForTest() { _usbReady = false; _bleReady = false; RefreshTransport(); }
    internal void TriggerAgentAlertForTest(AgentSession s) => SendAgentAlert(s);

    public bool Connected { get; private set; }
    /// 给上层（如 MonitorEngine）查询当前副屏是否已握手连接。
    public bool IsConnected => Connected;
    public string? Firmware { get; private set; }
    /// 板子上的设置（板子发来的 settings 消息，布尔值也转成 0 / 1）。
    public Dictionary<string, int> Board { get; private set; } = [];
    /// 配网状态（只来自 USB；不含 Wi-Fi 名称和密码）。
    public Dictionary<string, string> Network { get; private set; } = [];
    int? _networkClients;
    /// 板子的电量（固件 0.4.1 起才有）：百分比（-1 = 没有电池读数）、是否在充电、是否插着电。
    public sealed record BatteryInfo(int Percent, bool Charging, bool Usb);
    public BatteryInfo? Battery { get; private set; }

    /// AI 编程工具的会话（Claude Code / Codex / OpenCode）。
    public AgentMonitor Agents { get; } = new();
    /// 截止日期、天气。
    public DisplayExtras Extras { get; } = new();

    public DisplayLink(MonitorEngine engine, ConfigStore store)
    {
        _engine = engine;
        _store = store;
    }

    CancellationTokenSource? _scanCts;
    CancellationTokenSource? _connectedCts;
    CancellationTokenSource? _agentPollCts;

    public void Start()
    {
        if (_started) return;
        _started = true;
        _ui = SynchronizationContext.Current;
        _engine.Changed += ScheduleSnapshot;
        _store.Changed += SettingsChanged;
        _extrasKey = ExtrasKey(_store.Settings);
        _lastLockSync = _store.Settings.DisplayLockSync;
        WatchAgentEvents();
        SyncScanTimer();
        SyncAgentPollTimer();
        if (AgentsWanted) PollAgents();
    }

    async Task Every(TimeSpan interval, Action action, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(interval, ct); }
            catch (OperationCanceledException) { return; }
            if (ct.IsCancellationRequested) return;
            try { action(); } catch (Exception e) { DebugLog.Log("副屏：" + e.Message); }
        }
    }

    /// 仅在开启副屏开关时启动 3 秒插拔扫描循环；关闭时立刻取消并断开现有连接。
    void SyncScanTimer()
    {
        if (!_started) return;
        if (_store.Settings.UsbDisplay)
        {
            if (_scanCts == null)
            {
                _scanCts = new CancellationTokenSource();
                _ = Every(TimeSpan.FromSeconds(3), Scan, _scanCts.Token);
            }
            Scan();
        }
        else
        {
            _scanCts?.Cancel();
            _scanCts?.Dispose();
            _scanCts = null;
            UpdateBluetooth();
            if (_port != null) Disconnect("设置里关闭了副屏");
        }
    }

    /// 仅在副屏已握手连接期间运行心跳、AI 用量、慢速推送与锁屏检测循环。
    void StartConnectedTimers()
    {
        if (!_started || _connectedCts != null) return;
        var cts = _connectedCts = new CancellationTokenSource();
        var ct = cts.Token;
        // 状态一变就推，另外每 10 秒推一次当心跳，副屏 35 秒收不到就显示断开。
        _ = Every(TimeSpan.FromSeconds(10), SendSnapshot, ct);
        // 用量只供参考，三分钟读一次。
        _ = Every(TimeSpan.FromSeconds(180), SendAIUsage, ct);
        // Agents 列表（里面有"多久之前"）和任务历史：半分钟发一次；截止日期和天气 5 分钟一次（天气自己有 30 分钟的缓存）。
        var tick = 0;
        _ = Every(TimeSpan.FromSeconds(30), () =>
        {
            SendAgents();
            SendHistory();
            if (++tick % 10 == 0) SendExtras(false);
        }, ct);
        _ = Every(TimeSpan.FromSeconds(3), PollLock, ct);
    }

    void StopConnectedTimers()
    {
        _connectedCts?.Cancel();
        _connectedCts?.Dispose();
        _connectedCts = null;
    }

    void SyncAgentPollTimer()
    {
        if (!_started) return;
        if (AgentsWanted)
        {
            if (_agentPollCts == null)
            {
                _agentPollCts = new CancellationTokenSource();
                _ = Every(TimeSpan.FromSeconds(5), PollAgents, _agentPollCts.Token);
            }
        }
        else
        {
            _agentPollCts?.Cancel();
            _agentPollCts?.Dispose();
            _agentPollCts = null;
        }
    }

    void Post(Action a)
    {
        if (_ui != null) _ui.Post(_ => a(), null);
        else a();
    }

    /// 钩子写事件文件时马上读一次（不用等 5 秒的轮询）。
    void WatchAgentEvents()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.ConfigDirectory);
            var w = new FileSystemWatcher(AppPaths.ConfigDirectory, Path.GetFileName(AgentEvents.FilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            w.Changed += (_, _) => Post(PollAgents);
            w.Created += (_, _) => Post(PollAgents);
            w.EnableRaisingEvents = true;
            _watcher = w;
        }
        catch { }
    }
    FileSystemWatcher? _watcher;

    /// 有页面或提醒使用时才读，启动时先静默加载现有会话。
    bool AgentsWanted => !_engine.Demo && (Connected || (_store.Settings.AgentIslandEnabled && (_agentPageVisible || _agentIslandActive || _store.Settings.WantsAgentDesktopAlerts || _store.Settings.WantsAgentPhonePush)));
    bool _agentPageVisible;
    bool _agentIslandActive;

    public void SetAgentIslandActive(bool active)
    {
        _agentIslandActive = active;
        if (_started)
        {
            SyncAgentPollTimer();
            if (AgentsWanted) PollAgents();
            else StopAgentsIfIdle();
        }
    }
    public IReadOnlyList<AgentSession> AgentList => _agentList;
    internal int AgentListVersion { get; private set; }
    public event Action? AgentListChanged;

    public void SetAgentPageVisible(bool visible)
    {
        _agentPageVisible = visible;
        if (_started)
        {
            SyncAgentPollTimer();
            if (AgentsWanted) PollAgents();
            else StopAgentsIfIdle();
        }
    }

    void StopAgentsIfIdle()
    {
        if (AgentsWanted) return;
        _agentPollCts?.Cancel();
        _agentPollCts?.Dispose();
        _agentPollCts = null;
        if (_agentsLive || _agentsReading) _agentsGeneration++;
        _agentsLive = false;
        if (_agentList.Count == 0) return;
        _agentList = [];
        AgentListVersion++;
        AgentListChanged?.Invoke();
    }

    public void PollAgentsNow() => PollAgents();

    async void PollAgents()
    {
        if (!AgentsWanted) { StopAgentsIfIdle(); return; }
        if (_agentsReading) return;
        _agentsReading = true;
        var generation = _agentsGeneration;
        var silent = !_agentsLive;
        try
        {
            var result = await Task.Run(() =>
            {
                var alerts = new List<AgentSession>();
                Agents.OnAlert = alerts.Add;
                try
                {
                    if (silent) Agents.LoadInitial(); else Agents.Poll();
                    return (List: Agents.List, Alerts: alerts);
                }
                finally { Agents.OnAlert = null; }
            });
            if (AgentsWanted && generation == _agentsGeneration)
            {
                _agentsLive = true;
                var changed = !_agentList.SequenceEqual(result.List);
                if (changed)
                {
                    _agentList = result.List;
                    AgentListVersion++;
                    AgentListChanged?.Invoke();
                }
                if (silent || changed) SendAgents();
                foreach (var alert in result.Alerts)
                {
                    SendAgentAlert(alert);
                }
            }
        }
        catch (Exception e) { DebugLog.Log("Agent 状态：" + e.Message); }
        finally
        {
            _agentsReading = false;
            if (AgentsWanted && generation != _agentsGeneration) PollAgents();
        }
    }
    bool _agentsLive;
    bool _agentsReading;
    int _agentsGeneration;
    List<AgentSession> _agentList = [];

    /// 由 MonitorEngine.Emit 调用（静音的服务器和勿扰时段在那之前就被过滤掉了）。
    /// 返回 true 表示实际握手的副屏已接管该事件，本机可跳过重复提醒。
    public bool Send(IslandEvent ev)
    {
        if (!Connected || ev.IsAgent) return false;
        var kind = ev.Kind switch
        {
            EventKind.Finished => "finished",
            EventKind.Failed => "failed",
            EventKind.Started => "started",
            EventKind.Warning => "warning",
            _ => "info",
        };
        return Write(new JsonObject { ["t"] = "event", ["kind"] = kind, ["title"] = ev.Title, ["sub"] = ev.Subtitle, ["host"] = ev.HostName });
    }

    // —— 连接 ——

    void Scan()
    {
        UpdateBluetooth();
        if (!_store.Settings.UsbDisplay)
        {
            if (_port != null) Disconnect("设置里关闭了副屏");
            return;
        }
        var devices = EspressifPorts().Where(p => !_rejected.Contains(p)).ToList();
        if (_port is { } p)
        {
            if (!devices.Contains(p.Path) && !_rejected.Contains(p.Path)) Disconnect("副屏已拔出");
            return;
        }
        if (devices.FirstOrDefault() is not { } path) return;
        SerialLink? link = null;
        link = SerialLink.Open(
            path,
            line => Post(() => { if (_port != link) return; Handle(line, Transport.Usb); }),
            () => Post(() => { if (_port != link) return; Disconnect("串口断开"); }));
        if (link == null)
        {
            DebugLog.Log("副屏：打不开 " + path);
            _rejected.Add(path);
            return;
        }
        DebugLog.Log($"副屏：发现 {path}，握手中");
        _port = link;
        _ = Handshake(link, ++_handshake);
    }

    /// 刚打开时最先写入的字节可能丢失，所以每 0.5 秒重发一次 hi，3 秒内没有 hello 就放弃这台设备。
    async Task Handshake(SerialLink link, int id)
    {
        for (var tries = 0; tries <= 6; tries++)
        {
            if (_port != link || id != _handshake || _usbReady) return;
            link.Write(Encode(new JsonObject { ["t"] = "hi" }));
            await Task.Delay(500);
        }
        if (_port != link || _usbReady) return;
        DebugLog.Log($"副屏：{link.Path} 没有回应握手，不是 ServerIsland 副屏固件");
        _rejected.Add(link.Path);
        Disconnect("握手超时");
    }

    void Disconnect(string reason)
    {
        if (_port != null && Connected) DebugLog.Log($"副屏：USB 断开（{reason}）");
        _handshake++;
        _port?.Close();
        _port = null;
        _usbReady = false;
        Network = [];  // 配网状态只来自 USB；改走蓝牙时别显示旧状态
        RefreshTransport();
        Changed?.Invoke();
    }

    /// 蓝牙：设置里打开了、平台支持才创建（会用到系统的蓝牙），关了就断开。
    void UpdateBluetooth()
    {
        var want = _store.Settings.UsbDisplay && _store.Settings.DisplayBluetooth && BleFactory != null;
        if (want && _ble == null)
        {
            var b = BleFactory!();
            if (b == null) return;
            b.OnReady = () => Post(() =>
            {
                if (_ble != b) return;
                DebugLog.Log("副屏蓝牙：通道就绪，握手中");
                _ = BleHandshake(b, ++_bleHandshake);
            });
            b.OnLine = line => Post(() => { if (_ble == b) Handle(line, Transport.Ble); });
            b.OnDisconnect = () => Post(() =>
            {
                if (_ble != b) return;
                _bleHandshake++;
                _bleReady = false;
                RefreshTransport();
            });
            _ble = b;
        }
        else if (!want && _ble != null)
        {
            _bleHandshake++;
            _ble.Stop();
            _ble = null;
            _bleReady = false;
            RefreshTransport();
        }
    }

    /// 第一次连接要在电脑上输入配对码，给足两分钟；每秒发一次 hi。
    async Task BleHandshake(IDisplayBle b, int id)
    {
        for (var tries = 0; tries < 120; tries++)
        {
            if (_ble != b || id != _bleHandshake || _bleReady) return;
            b.Write(Encode(new JsonObject { ["t"] = "hi" }), "hi");
            await Task.Delay(1000);
        }
        if (_ble == b && id == _bleHandshake && !_bleReady) b.Reconnect();
    }

    /// 根据两条通道的握手状态决定用哪条；换了通道（或刚连上）就把所有数据重发一遍。
    void RefreshTransport()
    {
        Transport? now = _usbReady ? Transport.Usb : _bleReady ? Transport.Ble : null;
        if (now == Current) return;
        var wasConnected = Connected;
        Current = now;
        Connected = now != null;
        if (wasConnected != Connected) _agentsGeneration++;
        if (now == null)
        {
            StopConnectedTimers();
            StopAgentsIfIdle();
            DebugLog.Log("副屏：断开");
            Firmware = null;
            Board = [];
            Network = [];
            Battery = null;
            Changed?.Invoke();
            return;
        }
        Linked();
    }

    void Linked()
    {
        StartConnectedTimers();
        SyncAgentPollTimer();
        DebugLog.Log($"副屏：通过{(Current == Transport.Usb ? "USB" : "蓝牙")}连接（固件 {Firmware ?? "?"}）");
        _lastRemoteUsageSig = "";
        _lastRemoteAgentSig = "";
        Changed?.Invoke();
        Write(new JsonObject { ["t"] = "getsettings" });
        SendSnapshot();
        SendAIUsage();
        PollAgents();
        SendAgents();
        SendHistory();
        SendExtras(false);
        SendScreenState();
    }

    void Handle(string line, Transport from)
    {
        if (!line.StartsWith('{')) return;
        JsonObject? obj;
        try { obj = JsonNode.Parse(line) as JsonObject; } catch { return; }
        if (obj == null) return;
        var t = AgentEvents.Str(obj, "t");
        if (t == "network" && from == Transport.Usb && _usbReady)
        {
            var next = obj.Where(kv => kv.Value is JsonValue v && v.TryGetValue<string>(out _))
                          .ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<string>());
            // 只记状态变化（不含 Wi-Fi 名称和密码），排查配网用。
            int? clients = obj["clients"] is JsonValue cv && cv.TryGetValue<int>(out var c) ? c : null;
            if (clients != _networkClients)
            {
                _networkClients = clients;
                if (clients != null && next.GetValueOrDefault("ap_ip", "").Length > 0) DebugLog.Log($"副屏 Wi-Fi：热点上有 {clients} 台设备");
            }
            if (next.GetValueOrDefault("state") != Network.GetValueOrDefault("state") || next.GetValueOrDefault("error") != Network.GetValueOrDefault("error"))
            {
                var err = next.GetValueOrDefault("error", "");
                DebugLog.Log($"副屏 Wi-Fi：{next.GetValueOrDefault("state", "?")}{(err.Length > 0 ? $"（{err}）" : "")}{(next.GetValueOrDefault("ap_ip", "").Length > 0 ? "，热点已开" : "")}");
            }
            Network = next;
            Changed?.Invoke();
            return;
        }
        if (t == "battery" && Connected)
        {
            Battery = new BatteryInfo(obj["pct"] is JsonValue pv && pv.TryGetValue<int>(out var pct) ? pct : -1,
                                      obj["charging"] is JsonValue chv && chv.TryGetValue<bool>(out var ch) && ch,
                                      obj["usb"] is JsonValue uv && uv.TryGetValue<bool>(out var u) && u);
            Changed?.Invoke();
            return;
        }
        if (t == "settings" && Connected)
        {
            var b = new Dictionary<string, int>();
            foreach (var (k, v) in obj)
            {
                if (k == "t" || v is not JsonValue jv) continue;
                if (jv.TryGetValue<int>(out var n)) b[k] = n;
                else if (jv.TryGetValue<bool>(out var bo)) b[k] = bo ? 1 : 0;
                else if (jv.TryGetValue<double>(out var dbl)) b[k] = (int)dbl;
            }
            Board = b;
            Changed?.Invoke();
            return;
        }
        if (t != "hello" || AgentEvents.Str(obj, "app") != "serverisland-display") return;
        Firmware = AgentEvents.Str(obj, "fw");
        if (from == Transport.Usb && !_usbReady)
        {
            _usbReady = true;
            RefreshTransport();
            return;
        }
        if (from == Transport.Ble && !_bleReady)
        {
            DebugLog.Log($"副屏蓝牙：握手成功（固件 {Firmware ?? "?"}）{(_usbReady ? "，插着 USB 时仍走 USB" : "")}");
            _bleReady = true;
            RefreshTransport();
            return;
        }
        if (from == Current) SendSnapshot();
    }

    static byte[] Encode(JsonObject obj) => Encoding.UTF8.GetBytes(obj.ToJsonString(WireOptions) + "\n");

    static readonly JsonSerializerOptions WireOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// 发给副屏：走当前已握手通道，返回是否已提交发送。
    bool Write(JsonObject obj)
    {
        if (!Connected || Current is not { } t) return false;
        if (TestWrite != null) return TestWrite(t, obj);
        return t switch
        {
            Transport.Usb when _usbReady && _port is { } p => p.Write(Encode(obj)),
            Transport.Ble when _bleReady && _ble is { } b => b.Write(Encode(obj), AgentEvents.Str(obj, "t")),
            _ => false,
        };
    }

    /// 设置页改了板子上的某一项：先在本地显示新值，再发给板子（板子应用后会回一条完整的 settings）。
    public void SetBoard(string key, int value)
    {
        if (!Connected) return;
        Board[key] = value;
        Write(new JsonObject { ["t"] = "set", [key] = value });
        Changed?.Invoke();
    }

    /// Wi-Fi 配置只通过 USB 发给板子，不保存进 App 配置或日志。
    public void ConfigureNetwork(JsonObject fields)
    {
        if (!_usbReady || Current != Transport.Usb || _port == null) return;
        fields["t"] = "network";
        _port.Write(Encode(fields));
    }

    static string ExtrasKey(AppSettings s) =>
        string.Join(";", s.Deadlines.Select(d => d.Title + "@" + d.Date?.ToString("O"))) + "|" + s.WeatherCity.Trim();

    void SettingsChanged()
    {
        // 设置页改了截止日期、城市：马上发一次。
        var key = ExtrasKey(_store.Settings);
        if (key != _extrasKey)
        {
            var cityChanged = key.Split('|').Last() != _extrasKey.Split('|').Last();
            _extrasKey = key;
            SendExtras(cityChanged);
        }
        if (_lastLockSync != _store.Settings.DisplayLockSync)
        {
            _lastLockSync = _store.Settings.DisplayLockSync;
            SendScreenState();
        }
        SyncScanTimer();
        SyncAgentPollTimer();
        if (!AgentsWanted) StopAgentsIfIdle();
        else if (!_agentsLive) PollAgents();
    }

    public void SendExtras(bool forceWeather)
    {
        if (!Connected) return;
        Write(DisplayExtras.CalendarMessage(_store.Settings));
        _ = Extras.RefreshWeather(_store.Settings.WeatherCity, forceWeather, msg => Write(msg));
    }

    /// 锁屏检测：每 3 秒在后台问一次，状态变了才发。
    void PollLock()
    {
        if (IsLocked is not { } probe || !Connected) return;
        Task.Run(() => { try { return probe(); } catch { return false; } })
            .ContinueWith(t => Post(() =>
            {
                if (t.Result == _locked) return;
                _locked = t.Result;
                SendScreenState();
            }));
    }

    void SendScreenState()
    {
        if (!Connected) return;
        Write(new JsonObject { ["t"] = "screen", ["on"] = !_store.Settings.DisplayLockSync || !_locked });
    }

    // —— 快照 ——

    /// AI 用量（合并本机 CC Switch / 直读日志与远端 AI Agent 采集）：装了本机代理或开启了远端 Agent 就发。在后台线程里统计，读完回界面线程发。
    bool _aiReading;
    string _lastRemoteUsageSig = "";
    string _lastRemoteAgentSig = "";
    async void SendAIUsage()
    {
        var remotes = _engine.RemoteAgentHosts;
        if (!Connected || _aiReading || (!AIUsage.Available && remotes.Count == 0)) return;
        _aiReading = true;
        _lastRemoteUsageSig = RemoteUsageSignature();
        try
        {
            var (local, prices) = await _engine.RefreshLocalAgentUsageAsync(dashboard: true);
            var curRemotes = _engine.RemoteAgentHosts;
            var precomputed = curRemotes.Select(r => _engine.CachedRemoteSnapshot(r.Id, r.Data.Buckets, prices)).ToList();
            var localClone = local?.DeepClone().AsObject();
            var remClones = precomputed.Select(s => s.DeepClone().AsObject()).ToList();
            var msg = await Task.Run(() => AiUsageMessage(localClone, curRemotes, prices, precomputedRemotes: remClones));
            if (Connected && msg != null) Write(msg);
        }
        catch (Exception e) { DebugLog.Log("AI 用量：" + e.Message); }
        finally
        {
            _aiReading = false;
            if (Connected && RemoteUsageSignature() != _lastRemoteUsageSig) SendAIUsage();
        }
    }

    string RemoteUsageSignature() => string.Join(";", _engine.RemoteAgentHosts.Select(h =>
    {
        int calls = h.Data.Buckets.Sum(b => b.Calls);
        long total = h.Data.Buckets.Sum(b => b.InputTokens + b.OutputTokens + b.CacheReadTokens + b.CacheWriteTokens);
        return $"{h.Id}:{h.Data.Buckets.Count}:{calls}:{total}";
    }));

    string RemoteAgentSignature() => string.Join(";", _engine.AllAgentSessions.Where(s => s.HostName.Length > 0).Select(s =>
        $"{s.Id}|{StateRaw(s.State)}|{s.Title}|{s.Message}|{s.Plan.Done}/{s.Plan.Total}|{new DateTimeOffset(s.ChangedAt).ToUnixTimeSeconds()}"));

    /// 组装发给 ESP32 副屏的 `ai` 消息：汇总本机 + 所有远端、附带 `sources`（按来源明细），去掉副屏不画的大模型列表，控制体积。
    public static JsonObject? AiUsageMessage(JsonObject? local,
        IReadOnlyList<(Guid Id, string Name, RemoteAgentData Data)> remotes,
        IReadOnlyDictionary<string, AIUsage.ModelPrice>? prices = null,
        DateTime? nowArg = null,
        IReadOnlyList<JsonObject>? precomputedRemotes = null)
    {
        var now = nowArg ?? DateTime.Now;
        IReadOnlyList<JsonObject> remoteSnaps = precomputedRemotes != null && precomputedRemotes.Count == remotes.Count
            ? precomputedRemotes
            : remotes.Select(r => AIUsage.RemoteSnapshot(r.Data.Buckets, now, prices: prices)).ToList();
        var msg = AIUsage.MergedSnapshot(local, remoteSnaps);
        if (msg == null) return null;

        msg.Remove("daily");
        msg.Remove("dashboard");
        if (msg["week"] is JsonObject weekObj)
        {
            weekObj.Remove("models");
            weekObj.Remove("mix");
        }
        if (msg["tools"] is JsonArray toolsArr)
        {
            foreach (var row in toolsArr.OfType<JsonObject>())
            {
                row.Remove("models");
                row.Remove("hours");
                row.Remove("month");
                (row["today"] as JsonObject)?.Remove("mix");
                if (row["week"] is JsonObject rwObj)
                {
                    rwObj.Remove("models");
                    rwObj.Remove("mix");
                }
            }
        }

        if (remoteSnaps.Count > 0)
        {
            if (msg["month"] is JsonObject monthObj)
            {
                monthObj.Remove("models");
                monthObj.Remove("mix");
                monthObj["tokens"] = Math.Max(monthObj["tokens"]?.GetValue<long>() ?? 0,
                    msg["week"]?["tokens"]?.GetValue<long>() ?? 0L);
            }
            else
            {
                int remCalls = 0;
                long remTokens = 0, remIn = 0, remOut = 0, remCR = 0, remCW = 0;
                double remCost = 0;
                foreach (var r in remoteSnaps)
                {
                    var rw = r["week"] as JsonObject;
                    remCalls += rw?["calls"]?.GetValue<int>() ?? 0;
                    remTokens += rw?["tokens"]?.GetValue<long>() ?? 0;
                    remCost += rw?["cost"]?.GetValue<double>() ?? 0;
                    if (rw?["mix"] is JsonArray m && m.Count == 4)
                    {
                        remIn += m[0]?.GetValue<long>() ?? 0;
                        remOut += m[1]?.GetValue<long>() ?? 0;
                        remCR += m[2]?.GetValue<long>() ?? 0;
                        remCW += m[3]?.GetValue<long>() ?? 0;
                    }
                }
                long cacheable = remIn + remCR + remCW;
                msg["month"] = new JsonObject
                {
                    ["calls"] = remCalls,
                    ["tokens"] = Math.Max(remTokens, msg["week"]?["tokens"]?.GetValue<long>() ?? 0L),
                    ["in"] = remIn, ["out"] = remOut, ["cr"] = remCR, ["cw"] = remCW,
                    ["cost"] = Cents(remCost), ["sessions"] = 0,
                    ["cache"] = cacheable > 0 ? (int)Math.Round(remCR * 1000.0 / cacheable) : 0,
                };
                msg["monthScope"] = "7d";
            }
        }
        else if (msg["month"] is JsonObject lm)
        {
            lm.Remove("models");
            lm.Remove("mix");
        }

        if (remotes.Count > 0)
        {
            var srcList = new List<JsonObject>();
            if (local != null)
            {
                var lt = local["today"] as JsonObject;
                var lw = local["week"] as JsonObject;
                double lc = lt?["cost"]?.GetValue<double>() ?? 0;
                bool lHasCost = local["hasCost"]?.GetValue<bool>() ?? (local["src"]?.GetValue<string>() == "cc-switch" || lc > 0);
                srcList.Add(new JsonObject
                {
                    ["name"] = L("本机", "Local"),
                    ["local"] = true,
                    ["tokens"] = lt?["tokens"]?.GetValue<long>() ?? 0,
                    ["calls"] = lt?["calls"]?.GetValue<int>() ?? 0,
                    ["cost"] = Cents(lc),
                    ["hasCost"] = lHasCost,
                    ["partialCost"] = local["partialCost"]?.GetValue<bool>() ?? false,
                    ["week"] = lw?["tokens"]?.GetValue<long>() ?? 0,
                    ["weekCost"] = Cents(lw?["cost"]?.GetValue<double>() ?? 0),
                    ["cache"] = lt?["cache"]?.GetValue<int>() ?? -1,
                });
            }
            for (int i = 0; i < remotes.Count; i++)
            {
                var host = remotes[i];
                var r = remoteSnaps[i];
                var rt = r["today"] as JsonObject;
                var rw = r["week"] as JsonObject;
                srcList.Add(new JsonObject
                {
                    ["name"] = Clip(host.Name, 40),
                    ["local"] = false,
                    ["tokens"] = rt?["tokens"]?.GetValue<long>() ?? 0,
                    ["calls"] = rt?["calls"]?.GetValue<int>() ?? 0,
                    ["cost"] = Cents(rt?["cost"]?.GetValue<double>() ?? 0),
                    ["hasCost"] = r["hasCost"]?.GetValue<bool>() ?? false,
                    ["partialCost"] = r["partialCost"]?.GetValue<bool>() ?? false,
                    ["week"] = rw?["tokens"]?.GetValue<long>() ?? 0,
                    ["weekCost"] = Cents(rw?["cost"]?.GetValue<double>() ?? 0),
                    ["cache"] = rt?["cache"]?.GetValue<int>() ?? -1,
                });
            }
            var sorted = srcList
                .OrderByDescending(o => o["tokens"]?.GetValue<long>() ?? 0)
                .ThenByDescending(o => o["local"]?.GetValue<bool>() ?? false)
                .ThenBy(o => o["name"]?.GetValue<string>() ?? "", StringComparer.Ordinal)
                .Select(o => (JsonNode)o)
                .ToArray();
            msg["sources"] = new JsonArray(sorted);
        }

        return msg;
    }

    public static string ToolName(string tool) => tool switch
    {
        "claude" => "Claude Code",
        "codex" => "Codex",
        "opencode" => "OpenCode",
        "antigravity" or "agy" => "Antigravity",
        "dsh" => "DeepSeek Harness",
        "kimi" => "Kimi Code",
        "workbuddy" => "WorkBuddy",
        _ => tool,
    };

    public static string Project(string cwd) =>
        cwd.Length == 0 ? "" : Path.GetFileName(cwd.TrimEnd('/', '\\')) is { Length: > 0 } n ? n : cwd;

    static string StateRaw(AgentState s) => s.ToString().ToLowerInvariant();

    public static string MoodName(PetMood m) => m switch
    {
        PetMood.LongTraining => "longTraining",
        _ => m.ToString().ToLowerInvariant(),
    };

    public void SendAgents()
    {
        if (!Connected) return;
        var now = DateTime.Now;
        Write(new JsonObject
        {
            ["t"] = "agents",
            ["mood"] = MoodName(_engine.AgentPetMood),
            ["list"] = new JsonArray(_engine.AllAgentSessions.Take(10).Select(s =>
            {
                var proj = Project(s.Cwd);
                var o = new JsonObject
                {
                    ["tool"] = s.Tool, ["proj"] = proj.Length > 0 ? proj : s.HostName, ["title"] = s.Title,
                    ["state"] = StateRaw(s.State), ["msg"] = s.Message,
                    ["ago"] = (int)(now - s.ChangedAt).TotalSeconds,
                };
                if (s.HostName.Length > 0) o["host"] = s.HostName;
                if (s.Plan.Total > 0) o["todo"] = new JsonObject { ["done"] = s.Plan.Done, ["total"] = s.Plan.Total, ["now"] = s.Plan.Now };
                return (JsonNode)o;
            }).ToArray()),
        });
    }

    public bool SendAgentHardwareAlert(AgentSession s)
    {
        if (!Connected) return false;
        var name = ToolName(s.Tool);
        var (kind, title, detail) = s.State switch
        {
            AgentState.Attention => ("attention", L($"{name} 需要你确认", $"{name} needs you"), s.Message),
            AgentState.Error => ("failed", L($"{name} 出错了", $"{name} hit an error"), s.Title),
            _ => ("agent_done", L($"{name} 回答完了", $"{name} is done"), s.Title),
        };
        var sub = string.Join(" · ", new[] { Project(s.Cwd), detail }.Where(x => x.Length > 0));
        if (!Write(new JsonObject { ["t"] = "event", ["kind"] = kind, ["title"] = title, ["sub"] = sub, ["host"] = s.HostName, ["tool"] = s.Tool }))
            return false;
        DebugLog.Log($"副屏 Agent：{s.Tool} {StateRaw(s.State)}");
        SendAgents();
        return true;
    }

    void SendAgentAlert(AgentSession s)
    {
        if (s.HostID is { } hid && _store.Host(hid)?.Muted == true) return;
        if (!SendAgentHardwareAlert(s))
            _engine.EmitAgentDesktopAlert(s);
        _engine.PhonePush.Agent(s);
    }

    /// 最近结束的任务（所有服务器合在一起，新的在前）。
    void SendHistory()
    {
        if (!Connected) return;
        var now = DateTime.Now;
        var all = _engine.OrderedHosts.SelectMany(h => _engine.History.Entries(h.Host.Id).Select(e => (h.Host, e)))
                         .OrderByDescending(x => x.e.EndedAt).Take(20);
        Write(new JsonObject
        {
            ["t"] = "history",
            ["list"] = new JsonArray(all.Select(x =>
            {
                var o = new JsonObject
                {
                    ["name"] = Clip(x.e.Name, 60), ["host"] = x.Host.DisplayName, ["label"] = x.e.StateLabel,
                    ["state"] = x.e.State == HistoryEntry.EndedUnknown ? "other" : x.e.JobState.Raw(),
                    ["ago"] = (int)(now - x.e.EndedAt).TotalSeconds,
                };
                if (x.e.Elapsed is { } el) o["el"] = (int)el;
                if (_engine.BillingActive(x.Host) && _engine.Costs.CostOf(x.Host.Id, x.e.Id) is { } cost) o["cost"] = Cents(cost);
                return (JsonNode)o;
            }).ToArray()),
        });
    }

    /// 状态一变就推（合并 0.3 秒内的连续变化）。
    void ScheduleSnapshot()
    {
        if (!Connected) return;
        var raSig = RemoteAgentSignature();
        if (raSig != _lastRemoteAgentSig)
        {
            _lastRemoteAgentSig = raSig;
            SendAgents();
        }
        if (RemoteUsageSignature() != _lastRemoteUsageSig)
            SendAIUsage();
        var v = ++_snapVersion;
        _ = Task.Delay(300).ContinueWith(_ => Post(() => { if (v == _snapVersion) SendSnapshot(); }));
    }

    void SendSnapshot()
    {
        if (!Connected) return;
        Write(Snapshot(_engine, _store));
    }

    /// 每台机器最多带这么多任务（副屏一张卡片显示 4 个，多带几个以后翻页用）。
    public const int MaxJobs = 8;

    public static JsonObject Snapshot(MonitorEngine engine, ConfigStore store, DateTime? nowArg = null)
    {
        var now = nowArg ?? DateTime.Now;
        var hosts = new JsonArray();
        foreach (var (host, snap) in engine.OrderedHosts)
        {
            var h = new JsonObject { ["name"] = host.DisplayName };
            switch (snap.Health.Kind)
            {
                case HealthKind.Ok: h["health"] = "ok"; break;
                case HealthKind.Unknown: h["health"] = "unknown"; break;
                case HealthKind.NeedsLogin: h["health"] = "login"; h["msg"] = snap.Health.Message; break;
                case HealthKind.Error: h["health"] = "error"; h["msg"] = snap.Health.Message; break;
            }
            if (host.ShowCPU && snap.Metrics.CpuPercent is { } c) h["cpu"] = Round(c);
            if (host.ShowMemory && snap.Metrics.MemoryFraction is { } f) h["mem"] = Round(f * 100);
            if (host.ShowGPU && snap.Gpus.Count > 0)
            {
                h["gpu"] = Round(snap.Gpus.Average(g => g.Utilization));
                // 每张卡：利用率、显存占用、温度（资源页用）。
                h["gpus"] = new JsonArray(snap.Gpus.Take(8).Select(g =>
                {
                    var o = new JsonObject { ["u"] = Round(g.Utilization), ["m"] = Round(g.MemoryFraction * 100) };
                    if (g.Temperature is { } t) o["t"] = Round(t);
                    return (JsonNode)o;
                }).ToArray());
            }
            if (host.ShowDisk && snap.Disks.Count > 0)
                h["disks"] = new JsonArray(snap.Disks.Take(4).Select(d => (JsonNode)new JsonObject { ["m"] = Clip(d.Mount, 24), ["p"] = Round(d.Fraction * 100) }).ToArray());
            var starred = store.Settings.StarredJobs.Where(s => s.HostID == host.Id).Select(s => s.JobID).ToHashSet();
            var jobs = MonitorEngine.StarredFirst(snap.Jobs, j => starred.Contains(j.Id));
            // 已运行 / 剩余时间是采样时刻的值，按距采样过去的时间修正。
            var age = snap.LastUpdate is { } lu ? Math.Max(0, (now - lu).TotalSeconds) : 0;
            // 计费：每个任务已花多少（cs）、每小时多少（cr），整台机器每小时多少（cr）。
            h["jobs"] = new JsonArray(jobs.Take(MaxJobs).Select(j =>
            {
                var o = Job(j, age, starred.Contains(j.Id));
                if (engine.JobCost(host, j) is { } jc)
                {
                    o["cs"] = Cents(jc.Spent + jc.PerHour * age / 3600);
                    if (jc.PerHour > 0) o["cr"] = Cents(jc.PerHour);
                }
                return (JsonNode)o;
            }).ToArray());
            var rate = jobs.Sum(j => engine.JobCost(host, j)?.PerHour ?? 0);
            if (rate > 0) h["cr"] = Cents(rate);
            h["njobs"] = jobs.Count;
            hosts.Add(h);
        }
        var mood = engine.PetMood switch
        {
            PetMood.Training or PetMood.LongTraining or PetMood.Sprint or PetMood.Sprout or PetMood.Coffee or PetMood.Music => "working",
            PetMood.Wave or PetMood.Bubble or PetMood.Moon => "idle",
            PetMood.Sparkle or PetMood.Flower => "happy",
            var other => other.ToString().ToLowerInvariant()
        };
        var petMood = MoodName(engine.PetMood);
        // now / tz：副屏的时钟用电脑的时间（UTC 秒 + 时区偏移秒）。
        var message = new JsonObject
        {
            ["t"] = "snap", ["lang"] = IsEnglish ? "en" : "zh", ["mood"] = mood,
            ["run"] = engine.TotalRunning, ["pend"] = engine.TotalPending, ["hosts"] = hosts,
            ["now"] = new DateTimeOffset(now).ToUnixTimeSeconds(), ["tz"] = (int)TimeZoneInfo.Local.GetUtcOffset(now).TotalSeconds,
        };
        if (petMood != mood) message["petMood"] = petMood;
        // 计费打开时：今天 / 本月 / 上月已结束任务的费用、正在运行的每小时费用（都是估算）。
        if (store.Settings.BillingEnabled)
        {
            var s = new CostSummary(engine.CostEntriesWithRunning(), now);
            message["cost"] = new JsonObject
            {
                ["cur"] = store.Settings.Currency, ["today"] = Cents(s.Today), ["month"] = Cents(s.Month),
                ["last"] = Cents(s.LastMonth), ["rate"] = Cents(engine.TotalBurnRate),
            };
        }
        return FitSnapshot(message);
    }

    /// 金额保留两位小数（JSON 里是数字）。
    public static double Cents(double v) => Math.Round(v * 100) / 100;

    /// 按 UTF-8 总字节数裁剪，关注任务最后才裁掉；不修改调用者的消息。
    public static JsonObject FitSnapshot(JsonObject message, int limit = 30 * 1024)
    {
        var result = (JsonObject)message.DeepClone();
        var hosts = result["hosts"] as JsonArray ?? [];
        bool Fits() => Encode(result).Length <= limit;
        if (Fits()) return result;
        foreach (var host in hosts.OfType<JsonObject>())
            foreach (var job in (host["jobs"] as JsonArray ?? []).OfType<JsonObject>())
                foreach (var key in new[] { "detail", "msg", "dir", "app" }) job.Remove(key);
        while (!Fits() && hosts.Count > 0)
        {
            var removed = false;
            foreach (var starred in new[] { false, true })
            {
                foreach (var host in hosts.OfType<JsonObject>().Reverse())
                {
                    if (host["jobs"] is not JsonArray jobs) continue;
                    for (var j = jobs.Count - 1; j >= 0; j--)
                        if ((jobs[j]?["star"]?.GetValue<bool>() ?? false) == starred)
                        {
                            jobs.RemoveAt(j);
                            removed = true;
                            break;
                        }
                    if (removed) break;
                }
                if (removed) break;
            }
            if (!removed) hosts.RemoveAt(hosts.Count - 1);
        }
        return result;
    }

    /// Swift 的 rounded()：四舍五入，.5 远离 0。
    static int Round(double v) => (int)Math.Round(v, MidpointRounding.AwayFromZero);

    /// 详情页的文字字段截短，免得一条 snap 太大（副屏的接收缓冲是 32KB）。
    static string Clip(string s, int n = 120) => s.Length > n ? s[..(n - 1)] + "…" : s;

    static JsonObject Job(RemoteJob j, double age, bool starred)
    {
        var o = new JsonObject { ["id"] = j.Id, ["name"] = Clip(j.Name, 80), ["state"] = j.State.Raw() };
        if (starred) o["star"] = true;
        if (j.Fraction is { } f) o["pct"] = Round(f * 100);
        if (j.HasRealProgress) o["real"] = true;
        if (j.Array is { } a) o["array"] = $"{a.Done + a.Failed}/{a.Total}";
        if (j.State is JobState.Running or JobState.Completing)
        {
            if (j.Eta is { } e) o["eta"] = (int)Math.Max(0, e - age);
            if (j.Elapsed is { } el) o["el"] = (int)(el + age);
        }
        if (j.State == JobState.Pending && j.Reason is { } r) o["reason"] = r;
        // 任务详情页用的字段。
        if (j.Limit is { } l && l > 0) o["limit"] = (int)l;
        if (j.Detail.Length > 0) o["detail"] = Clip(j.Detail);
        if (j.App is { } app)
        {
            o["app"] = app.Title;
            if (app.Summary is { Length: > 0 } summary) o["msg"] = Clip(summary);
        }
        else if (j.Message is { Length: > 0 } m) o["msg"] = Clip(m);
        if (j.CpuPercent is { } cpu) o["cpu"] = Round(cpu);
        if (j.MemoryBytes is { } mem) o["memMB"] = (int)(mem / 1_048_576);
        if (j.GpuMemoryMB is { } g) o["gpuMB"] = (int)g;
        if (j.Workdir is { Length: > 0 } d) o["dir"] = Clip(d);
        return o;
    }

    // —— 找串口 ——

    /// 当前插着的 Espressif USB 串口。
    /// Windows：注册表里 USB\VID_303A 设备的 PortName（再和现有的 COM 口取交集）；Linux：/sys/class/tty 里往上找 idVendor；
    /// macOS（只用于在 Mac 上试用）：/dev/cu.usbmodem*，靠握手过滤。
    public static List<string> EspressifPorts()
    {
        var result = new List<string>();
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var present = SerialPort.GetPortNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
                using var usb = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
                if (usb != null)
                    foreach (var dev in usb.GetSubKeyNames().Where(n => n.StartsWith("VID_303A", StringComparison.OrdinalIgnoreCase)))
                    {
                        using var dk = usb.OpenSubKey(dev);
                        if (dk == null) continue;
                        foreach (var inst in dk.GetSubKeyNames())
                        {
                            using var pk = dk.OpenSubKey(inst + @"\Device Parameters");
                            if (pk?.GetValue("PortName") is string name && present.Contains(name)) result.Add(name);
                        }
                    }
            }
            else if (OperatingSystem.IsLinux())
            {
                foreach (var tty in Directory.GetDirectories("/sys/class/tty"))
                {
                    var name = Path.GetFileName(tty);
                    if (!name.StartsWith("ttyACM") && !name.StartsWith("ttyUSB")) continue;
                    var dev = Path.Combine(tty, "device");
                    if (!Directory.Exists(dev)) continue;
                    var dir = new DirectoryInfo(dev).ResolveLinkTarget(true)?.FullName ?? dev;
                    for (var i = 0; i < 6 && dir != null; i++, dir = Path.GetDirectoryName(dir))
                    {
                        var vid = Path.Combine(dir, "idVendor");
                        if (!File.Exists(vid)) continue;
                        if (Convert.ToInt32(File.ReadAllText(vid).Trim(), 16) == EspressifVendorID) result.Add("/dev/" + name);
                        break;
                    }
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                result.AddRange(Directory.GetFiles("/dev", "cu.usbmodem*"));
            }
        }
        catch (Exception e) { DebugLog.Log("副屏：找串口失败 " + e.Message); }
        result.Sort(StringComparer.Ordinal);
        return result.Distinct().ToList();
    }
}

/// 一个打开的串口：后台读取、按行回调；写入在后台按顺序进行。
sealed class SerialLink
{
    public string Path { get; }
    readonly SerialPort _port;
    readonly Action<string> _onLine;
    readonly Action _onClose;
    readonly System.Threading.Channels.Channel<byte[]> _writes = System.Threading.Channels.Channel.CreateBounded<byte[]>(
        new System.Threading.Channels.BoundedChannelOptions(64)
        {
            // 队满时 TryWrite 立即返回 false，让提醒走本机兜底，不挤掉已接收的事件。
            FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait,
            SingleReader = true,
        });
    int _closed;
    bool IsClosed => Volatile.Read(ref _closed) != 0;

    SerialLink(string path, SerialPort port, Action<string> onLine, Action onClose)
    {
        Path = path;
        _port = port;
        _onLine = onLine;
        _onClose = onClose;
    }

    public static SerialLink? Open(string path, Action<string> onLine, Action onClose)
    {
        try
        {
            // ESP32-S3 的 USB 串口把"RTS 有效、DTR 无效"当成复位信号：保持 DTR 有效、关掉 RTS，板子就不会被复位。
            var port = new SerialPort(path, 115200)
            {
                DtrEnable = true, RtsEnable = false, Handshake = Handshake.None, ReadTimeout = SerialPort.InfiniteTimeout,
                WriteTimeout = 2000, ReadBufferSize = 64 * 1024, WriteBufferSize = 64 * 1024,
            };
            port.Open();
            var link = new SerialLink(path, port, onLine, onClose);
            new Thread(link.ReadLoop) { IsBackground = true, Name = "display-read" }.Start();
            _ = Task.Run(link.WriteLoop);
            return link;
        }
        catch (Exception e)
        {
            DebugLog.Log($"副屏：打开 {path} 失败 {e.Message}");
            return null;
        }
    }

    public bool Write(byte[] data) => !IsClosed && _writes.Writer.TryWrite(data);

    async Task WriteLoop()
    {
        try
        {
            await foreach (var data in _writes.Reader.ReadAllAsync())
            {
                if (IsClosed) break;
                try { _port.BaseStream.Write(data, 0, data.Length); _port.BaseStream.Flush(); }
                catch (TimeoutException) { Fail(); break; }
                catch { Fail(); break; }
            }
        }
        catch { }
    }

    void ReadLoop()
    {
        var buffer = new List<byte>(4096);
        var chunk = new byte[4096];
        while (!IsClosed)
        {
            int n;
            try { n = _port.BaseStream.Read(chunk, 0, chunk.Length); }
            catch (TimeoutException) { continue; }
            catch { Fail(); return; }
            if (n <= 0) { Fail(); return; }
            for (var i = 0; i < n; i++)
            {
                if (chunk[i] != (byte)'\n') { buffer.Add(chunk[i]); continue; }
                var line = Encoding.UTF8.GetString(buffer.ToArray()).Trim();
                buffer.Clear();
                _onLine(line);
            }
            // 截图等二进制数据不需要：缓冲过大就丢掉。
            if (buffer.Count > 64 * 1024) buffer.Clear();
        }
    }

    void Fail()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _writes.Writer.TryComplete();
        try { _port.Close(); } catch { }
        _onClose();
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _writes.Writer.TryComplete();
        try { _port.Close(); } catch { }
    }
}
