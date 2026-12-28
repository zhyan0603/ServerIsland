using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using ServerIsland.Core;
using ServerIsland.Desktop.Platform;
using ServerIsland.Desktop.Ui;
using static ServerIsland.Core.Lang;
using static ServerIsland.Desktop.Ui.Kit;

namespace ServerIsland.Desktop.Island;

/// 桌宠模式：薄荷软糖或像素 Tako（可拖动、悬停互动、单击开关面板、双击摸一摸、右键菜单、贴边半隐藏）。
public sealed class PetWindow : Window
{
    readonly MonitorEngine _engine;
    readonly ConfigStore _store;
    readonly IslandWindow _island;
    readonly Action _openWorkbench;
    readonly Action _openSettings;
    readonly Grid _root = new();
    Tako3DScene _cueScene = Tako3DScene.Standard;
    Guid? _cueId;
    DateTime _cueUntil = DateTime.MinValue;
    Tako3DView? _tako3d;
    PetView? _pet2d;
    Control? _badge;
    Control? _bubbleView;
    PetMood _mood = (PetMood)(-1);
    PetRole _role = PetRole.Server;
    PetStyle _style = (PetStyle)(-1);
    PetSize _size = (PetSize)(-1);
    string _badgeKey = "";
    string _bubbleKey = "";

    // 交互时临时提频，平时沿用低频呼吸。
    double _phase;
    Point? _gaze;
    double _yaw = -0.16, _pitch = 0.13, _roll, _squash;
    double _targetRoll, _restYaw = -0.16;
    double _peekProgress, _targetPeek;
    double _spinRemaining, _bounceVelocity;
    int _tick;
    DateTime _lastTickStep = DateTime.MinValue;
    DateTime _activeUntil = DateTime.MinValue;
    DateTime _waveUntil = DateTime.MinValue;
    PetBubble? _bubble;
    DispatcherTimer? _motionTimer;
    bool _fastMode;

    // 拖拽与贴边偷看（仅吸附屏幕左 / 右边缘，窗口始终在屏幕内，画布内侧身探头+小手扒边缘）
    PetPeekEdge _dockEdge = PetPeekEdge.None;
    PetPeekEdge _peekEdge = PetPeekEdge.None;
    bool _pressed, _dragging, _hovered, _programmaticMove;
    PixelPoint _pressPosition, _restPosition;
    PixelPoint? _targetPosition;
    IDisposable? _saveTimer;
    IDisposable? _pendingClick;

    public const double Size = 64;
    internal const double SpriteSize = 44;

    public PetWindow(MonitorEngine engine, ConfigStore store, IslandWindow island,
                     Action? openWorkbench = null, Action? openSettings = null)
    {
        _engine = engine;
        _store = store;
        _island = island;
        _openWorkbench = openWorkbench ?? (() => _island.State.OpenWorkbench());
        _openSettings = openSettings ?? (() => _island.State.OpenSettings());

        Title = "ServerIsland";
        SystemDecorations = SystemDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        CanResize = false;
        ShowActivated = false;
        RequestedThemeVariant = ThemeVariant.Dark;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Icon = App.WindowIcon;
        Content = _root;
        Cursor = new Cursor(StandardCursorType.Hand);

        ApplySize();
        PointerEntered += (_, _) =>
        {
            _hovered = true;
            _island.SetPetHover(true);
            UpdateDocking(animate: true);
            Wake(0.9);
        };
        PointerMoved += (_, e) =>
        {
            if (_tako3d == null || _dragging) return;
            var p = e.GetPosition(this);
            _gaze = new Point((p.X / Width - 0.5) / 1.8, p.Y / Height - 0.5 + 0.13);
            Wake(0.55);
        };
        PointerExited += (_, _) =>
        {
            if (_gaze != null) { _gaze = null; Wake(0.55); }
            _hovered = false;
            _island.SetPetHover(false);
            UpdateDocking(animate: true);
        };
        PointerPressed += OnPressed;
        PointerReleased += (_, _) =>
        {
            if (!_pressed) return;
            _pressed = false;
            bool moved = _dragging || Position != _pressPosition;
            if (_dragging)
            {
                _dragging = false;
                EndDragMotion();
            }
            if (!moved) ScheduleClick();
            else
            {
                CommitDraggedPosition();
            }
        };
        PositionChanged += (_, _) =>
        {
            if (_programmaticMove) return;
            if (_pressed && Position != _pressPosition)
            {
                int dx = Position.X - _pressPosition.X;
                _dragging = true;
                _targetRoll = Math.Clamp(-dx * 0.008, -0.26, 0.26);
                Wake(0.8);
            }
            SavePositionSoon();
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty)
            {
                if (IsVisible) { StartMotion(); UpdateDocking(animate: false); }
                else StopMotion();
            }
        };
        Closed += (_, _) => StopMotion();

        ToolTip.SetTip(this, L("拖动移动 · 单击开关面板 · 双击摸一摸 · 右键菜单",
                               "Drag to move · Click to toggle the panel · Double-click to pet · Right-click for menu"));
        Refresh();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Native.SetToolWindow(this);
        Native.SetNoActivate(this, true);
        PlaceInitially();
        StartMotion();
        UpdateDocking(animate: false);
    }

    void ApplySize()
    {
        // 首次显示时 Width / Height 可能为 NaN，不能用差值判断是否需要赋值。
        Width = Height = _store.Settings.PetSize.WindowSize();
    }

    public void ApplySettings()
    {
        bool sizeChanged = _size != _store.Settings.PetSize;
        ApplySize();
        if (sizeChanged && IsVisible)
        {
            PlaceClamped(_restPosition);
            _island.Reposition();
        }
        Refresh();
        UpdateDocking(animate: true);
    }

    /// 收到服务器/Agent 事件时弹出极简像素提示气泡，并触发对应的内置道具场景或转圈庆祝。
    public void OnEvent(IslandEvent e)
    {
        if (!IsVisible) return;
        bool sceneCueHandled = false;
        if (_style == PetStyle.Voxel3d && _role == PetRole.Server && !e.IsAgent && e.JobID != null && _cueId != e.Id)
        {
            var scene = e.Kind switch
            {
                EventKind.Finished when !(e.Push?.Source == JobSource.Process && e.Push?.Note != null) => Tako3DScene.Printer,
                EventKind.Failed when e.Push?.State?.Contains("CANCEL", StringComparison.OrdinalIgnoreCase) != true => Tako3DScene.RackCrash,
                _ => Tako3DScene.Standard,
            };
            if (scene != Tako3DScene.Standard)
            {
                _cueScene = scene; _cueId = e.Id; _cueUntil = DateTime.Now.AddSeconds(4.5);
                _squash = scene == Tako3DScene.Printer ? -0.12 : 0.14;
                _bounceVelocity = scene == Tako3DScene.Printer ? 0.9 : -0.7;
                Wake(4.5);
                sceneCueHandled = true;
            }
        }
        switch (e.Kind)
        {
            case EventKind.Finished:
                ShowBubble("check", L("完成", "Done"), Hue.Mint, 5.5, celebrate: !sceneCueHandled);
                break;
            case EventKind.Failed:
                ShowBubble("exclamation", L("失败", "Fail"), Hue.Coral, 6.5);
                break;
            case EventKind.Warning:
                ShowBubble("warning", "", Hue.Amber, 5.5);
                break;
            case EventKind.Started:
                ShowBubble("play", "", Hue.Cyan, 3.5);
                break;
            case EventKind.Info:
                ShowBubble("sparkles", "", Hue.Blue, 4.5);
                break;
        }
    }

    public void Poke(bool spin = false, bool showHeart = false)
    {
        _waveUntil = DateTime.Now.AddSeconds(2.2);
        _squash = -0.14;
        _bounceVelocity = 1.2;
        if (spin) _spinRemaining += Math.PI * 2;
        if (showHeart) ShowBubble("heart", "", Color.FromRgb(255, 122, 166), 2.6);
        Wake(2.2);
        if (_pet2d != null)
        {
            _pet2d.WaveUntil = _waveUntil;
            _pet2d.InvalidateVisual();
        }
    }

    void ShowBubble(string icon, string text, Color tint, double seconds, bool celebrate = false)
    {
        _bubble = new PetBubble(icon, text, tint, DateTime.Now.AddSeconds(seconds));
        if (celebrate)
        {
            _spinRemaining += Math.PI * 2;
            _squash = -0.14;
            _bounceVelocity = 1.0;
        }
        RebuildBubble();
        UpdateDocking(animate: true);
        Wake(celebrate ? 1.8 : 0.6);
    }

    void EndDragMotion()
    {
        _targetRoll = 0;
        _squash = 0.20;
        _bounceVelocity = -0.8;
        Wake(1.0);
    }

    void StartMotion()
    {
        if (Preview.PreviewRenderer.Active) return;
        ScheduleMotion(fast: false);
    }

    void StopMotion()
    {
        _pendingClick?.Dispose();
        _pendingClick = null;
        _hovered = false;
        _island.SetPetHover(false);
        _motionTimer?.Stop();
        _motionTimer = null;
        _fastMode = false;
    }

    void Wake(double seconds)
    {
        var until = DateTime.Now.AddSeconds(seconds);
        if (until > _activeUntil) _activeUntil = until;
        if (IsVisible && !_fastMode) ScheduleMotion(fast: true);
    }

    void ScheduleMotion(bool fast)
    {
        _motionTimer?.Stop();
        _fastMode = fast;
        double interval = fast ? (1.0 / 24.0) : 0.40;
        _motionTimer = new DispatcherTimer(TimeSpan.FromSeconds(interval), DispatcherPriority.Background, (_, _) => StepMotion(interval));
        _motionTimer.Start();
    }

    void StepMotion(double dt)
    {
        if (!IsVisible) { StopMotion(); return; }
        _phase += dt;
        double targetYaw = _gaze?.X ?? _restYaw, targetPitch = _gaze?.Y ?? 0.13;
        var now = DateTime.Now;
        if (_bubble != null && now >= _bubble.ExpiresAt)
        {
            _bubble = null;
            RebuildBubble();
            UpdateDocking(animate: true);
        }

        if ((now - _lastTickStep).TotalSeconds >= 0.38)
        {
            _lastTickStep = now;
            _tick++;
        }

        // 贴边半隐藏平滑滑动
        if (_targetPosition is { } tp)
        {
            int dx = tp.X - Position.X, dy = tp.Y - Position.Y;
            if (Math.Abs(dx) <= 1 && Math.Abs(dy) <= 1)
            {
                MoveProgrammatically(tp);
                _targetPosition = null;
            }
            else
            {
                double step = Math.Min(1.0, dt * 14.0);
                var next = new PixelPoint(Position.X + (int)Math.Round(dx * step), Position.Y + (int)Math.Round(dy * step));
                if (next == Position) next = tp;
                MoveProgrammatically(next);
            }
        }

        if (!_fastMode)
        {
            _yaw = targetYaw;
            _pitch = targetPitch;
            _roll = 0;
            _squash = 0;
            Sync3DView(now);
            return;
        }

        double lerp = Math.Min(1.0, dt * 10.0);
        _peekProgress += (_targetPeek - _peekProgress) * Math.Min(1.0, dt * 11.0);
        if (Math.Abs(_peekProgress - _targetPeek) < 0.004)
        {
            _peekProgress = _targetPeek;
            if (_targetPeek == 0) _peekEdge = PetPeekEdge.None;
        }
        if (_spinRemaining > 0.01)
        {
            double delta = Math.Min(_spinRemaining, dt * 8.5);
            _spinRemaining -= delta;
            _yaw += delta;
        }
        else
        {
            while (_yaw > Math.PI) _yaw -= Math.PI * 2;
            while (_yaw < -Math.PI) _yaw += Math.PI * 2;
            _yaw += (targetYaw - _yaw) * lerp;
        }
        _pitch += (targetPitch - _pitch) * lerp;
        _roll += (_targetRoll - _roll) * lerp;

        if (Math.Abs(_squash) > 0.002 || Math.Abs(_bounceVelocity) > 0.01)
        {
            _bounceVelocity += (-_squash * 95.0 - _bounceVelocity * 11.0) * dt;
            _squash = Math.Clamp(_squash + _bounceVelocity * dt, -0.22, 0.22);
        }
        else
        {
            _squash = 0;
            _bounceVelocity = 0;
        }

        Sync3DView(now);

        bool settled = !_dragging
            && _targetPosition == null
            && _spinRemaining <= 0.01
            && Math.Abs(_peekProgress - _targetPeek) < 0.005
            && Math.Abs(_yaw - targetYaw) < 0.01
            && Math.Abs(_roll - _targetRoll) < 0.01
            && Math.Abs(_squash) < 0.004;
        if (settled && now >= _activeUntil)
            ScheduleMotion(fast: false);
    }

    PetMood ResolvePose(DateTime now)
    {
        if (_role == PetRole.Agent)
            return _mood == PetMood.Working && _tick % 64 < 12 ? PetMood.Music : _mood;
        if (now < _waveUntil && _mood is PetMood.Idle or PetMood.Working or PetMood.Training or PetMood.LongTraining or PetMood.Coffee or PetMood.Waiting)
            return PetMood.Wave;
        return _mood switch
        {
            PetMood.Idle when now.Hour >= 23 || now.Hour < 6 => _tick % 64 < 48 ? PetMood.Moon : PetMood.Idle,
            PetMood.Idle => _tick % 48 < 8 ? PetMood.Bubble : PetMood.Idle,
            PetMood.LongTraining when _tick % 96 >= 84 => PetMood.Coffee,
            PetMood.Training or PetMood.LongTraining => _tick % 32 < 10 ? PetMood.Training : PetMood.Working,
            PetMood.Coffee => _tick % 64 < 10 ? PetMood.Coffee : PetMood.Working,
            PetMood.Sparkle or PetMood.Flower => _tick % 6 < 2 ? PetMood.Happy : _mood,
            _ => _mood,
        };
    }

    Tako3DScene ResolveScene(DateTime now)
    {
        if (_role != PetRole.Server || _dragging || _peekProgress >= 0.05 || now < _waveUntil || _spinRemaining > 0.05)
            return Tako3DScene.Standard;
        if (_cueScene != Tako3DScene.Standard && now < _cueUntil) return _cueScene;
        return _mood switch
        {
            PetMood.Working or PetMood.Training => _tick % 64 >= 32 ? Tako3DScene.ServerRack : Tako3DScene.Standard,
            PetMood.LongTraining => _tick % 96 is >= 30 and < 60 ? Tako3DScene.ServerRack : Tako3DScene.Standard,
            PetMood.Coffee => _tick % 64 >= 40 ? Tako3DScene.ServerRack : Tako3DScene.Standard,
            PetMood.Sprint => _tick % 48 >= 24 ? Tako3DScene.ServerRack : Tako3DScene.Standard,
            PetMood.Waiting => _tick % 64 < 44 ? Tako3DScene.Hourglass : Tako3DScene.Standard,
            PetMood.Sparkle or PetMood.Flower or PetMood.Happy => _tick % 24 < 12 ? Tako3DScene.Printer : Tako3DScene.Standard,
            PetMood.Sad => _tick % 48 < 32 ? Tako3DScene.RackCrash : Tako3DScene.Standard,
            _ => Tako3DScene.Standard,
        };
    }

    void Sync3DView(DateTime now)
    {
        if (_tako3d != null)
        {
            _tako3d.Mood = ResolvePose(now);
            _tako3d.Scene = ResolveScene(now);
            _tako3d.Role = _role;
            _tako3d.Tick = _tick;
            _tako3d.Phase = _phase;
            _tako3d.Yaw = _yaw;
            _tako3d.Pitch = _pitch;
            _tako3d.Roll = _roll;
            _tako3d.Squash = _squash;
            _tako3d.Dragging = _dragging;
            _tako3d.PeekEdge = _peekEdge;
            _tako3d.PeekProgress = _peekProgress;
            _tako3d.InvalidateVisual();
        }
        if (_badge != null)
        {
            var align = (_peekEdge == PetPeekEdge.Right && _peekProgress > 0.4) ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            if (_badge.HorizontalAlignment != align) _badge.HorizontalAlignment = align;
        }
    }

    void MoveProgrammatically(PixelPoint pos)
    {
        _programmaticMove = true;
        Position = pos;
        _programmaticMove = false;
        _island.Reposition();
    }

    void PlaceInitially()
    {
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen == null) return;
        var scale = screen.Scaling;
        int s = (int)Math.Round(Width * scale);
        if (_store.Settings.PetX is { } x && _store.Settings.PetY is { } y
            && Screens.All.Any(sc => sc.WorkingArea.Contains(new PixelPoint(x + s / 2, y + s / 2))))
        {
            PlaceClamped(new PixelPoint(x, y));
            return;
        }
        var work = screen.WorkingArea;
        PlaceClamped(new PixelPoint(work.Right - s - (int)(36 * scale), work.Bottom - s - (int)(36 * scale)));
    }

    void PlaceClamped(PixelPoint origin)
    {
        var screen = Screens.ScreenFromPoint(origin) ?? Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen == null) return;
        var scale = screen.Scaling;
        int s = (int)Math.Round(Width * scale);
        var work = screen.WorkingArea;
        var clamped = new PixelPoint(
            Math.Clamp(origin.X, work.X, Math.Max(work.X, work.Right - s)),
            Math.Clamp(origin.Y, work.Y, Math.Max(work.Y, work.Bottom - s)));
        _restPosition = clamped;
        MoveProgrammatically(clamped);
    }

    PetPeekEdge DetectDockEdge(PixelPoint pos, int sizePx, PixelRect work, double scale)
    {
        // 仅吸附左 / 右屏幕边缘（从侧边探出半个小脑袋并扒住边缘），不再跳到底部
        int threshold = (int)Math.Round(56 * scale);
        int distLeft = pos.X - work.X;
        int distRight = work.Right - (pos.X + sizePx);
        if (distLeft <= threshold && distLeft <= distRight) return PetPeekEdge.Left;
        if (distRight <= threshold) return PetPeekEdge.Right;
        return PetPeekEdge.None;
    }

    void UpdateDocking(bool animate)
    {
        if (!IsVisible) return;
        var screen = Screens.ScreenFromPoint(_restPosition) ?? Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen == null) return;
        var scale = screen.Scaling;
        int s = (int)Math.Round(Width * scale);
        var work = screen.WorkingArea;
        var basePos = new PixelPoint(
            Math.Clamp(_restPosition.X, work.X, Math.Max(work.X, work.Right - s)),
            Math.Clamp(_restPosition.Y, work.Y, Math.Max(work.Y, work.Bottom - s)));
        _restPosition = basePos;

        _dockEdge = _store.Settings.PetEdgeDock ? DetectDockEdge(basePos, s, work, scale) : PetPeekEdge.None;
        bool reveal = !_store.Settings.PetEdgeDock || _dockEdge == PetPeekEdge.None
            || _hovered || _island.State.Hovering || _island.State.Pinned || _island.State.MenusOpen > 0
            || _dragging || _bubble != null || _engine.HasProblem;
        bool wantPeek = !reveal;

        // 窗口始终严丝合缝留在屏幕左 / 右边内侧，绝不挤出屏幕或跨进副屏
        var target = basePos;
        if (_dockEdge == PetPeekEdge.Left) target = new PixelPoint(work.X, target.Y);
        else if (_dockEdge == PetPeekEdge.Right) target = new PixelPoint(work.Right - s, target.Y);

        _restYaw = _dockEdge == PetPeekEdge.Left ? 0.16 : (_dockEdge == PetPeekEdge.Right ? -0.16 : -0.20);
        if (_dockEdge != PetPeekEdge.None) _peekEdge = _dockEdge;
        _targetPeek = wantPeek ? 1.0 : 0.0;
        if (!animate)
        {
            _peekProgress = _targetPeek;
            if (_targetPeek == 0) _peekEdge = _dockEdge;
            Sync3DView(DateTime.Now);
        }
        else if (Math.Abs(_peekProgress - _targetPeek) > 0.005)
        {
            Wake(0.7);
        }

        if (target == Position) { _targetPosition = null; return; }
        if (animate)
        {
            _targetPosition = target;
            Wake(0.5);
        }
        else
        {
            _targetPosition = null;
            MoveProgrammatically(target);
        }
    }

    void ScheduleClick()
    {
        // 双击只摸一摸，第二次按下时取消尚未执行的单击。
        var delay = PlatformSettings?.GetDoubleTapTime(PointerType.Mouse) ?? TimeSpan.FromMilliseconds(500);
        _pendingClick = DispatcherTimer.RunOnce(() =>
        {
            _pendingClick = null;
            if (!IsVisible || _store.Settings.DisplayMode != DisplayMode.Pet) return;
            Poke(spin: false, showHeart: false);
            _island.State.Pinned = false;
            _island.SetHovering(!_island.State.Hovering);
        }, delay);
    }

    void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        _pendingClick?.Dispose();
        _pendingClick = null;
        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsRightButtonPressed)
        {
            ShowContextMenu();
            e.Handled = true;
            return;
        }
        if (!props.IsLeftButtonPressed) return;
        if (e.ClickCount >= 2)
        {
            Poke(spin: true, showHeart: true);
            e.Handled = true;
            return;
        }
        _pressed = true;
        _dragging = false;
        _targetPeek = 0;
        _peekProgress = 0;
        _peekEdge = PetPeekEdge.None;
        _pressPosition = Position;
        BeginMoveDrag(e);
        // Windows 上 BeginMoveDrag 会进入系统的移动循环，结束后才返回；没有移动就当作点击。
        if (OperatingSystem.IsWindows() && _pressed)
        {
            _pressed = false;
            bool moved = _dragging || Position != _pressPosition;
            if (moved)
            {
                _dragging = false;
                EndDragMotion();
                CommitDraggedPosition();
            }
            else ScheduleClick();
        }
    }

    void CommitDraggedPosition()
    {
        _saveTimer?.Dispose();
        _saveTimer = null;
        PlaceClamped(Position);
        _store.Settings.PetX = _restPosition.X;
        _store.Settings.PetY = _restPosition.Y;
        _store.Touch();
        UpdateDocking(animate: true);
        _island.Reposition();
    }

    void SavePositionSoon()
    {
        _island.Reposition();
        _saveTimer?.Dispose();
        _saveTimer = DispatcherTimer.RunOnce(() =>
        {
            if (_dragging) return;
            PlaceClamped(Position);
            _store.Settings.PetX = _restPosition.X;
            _store.Settings.PetY = _restPosition.Y;
            _store.Touch();
            UpdateDocking(animate: true);
        }, TimeSpan.FromSeconds(0.55));
    }

    void ShowContextMenu()
    {
        var menu = new ContextMenu();
        MenuItem Item(string header, Action action, bool check = false)
        {
            var mi = new MenuItem { Header = (check ? "✓ " : "") + header };
            mi.Click += (_, _) => action();
            return mi;
        }

        menu.Items.Add(Item(L("打开工作台", "Open Workbench"), _openWorkbench));
        if (_store.Settings.AgentIslandEnabled)
        {
            bool nextAgent = !_island.State.IsAgentMode;
            menu.Items.Add(Item(nextAgent ? L("切换到 AgentIsland", "Switch to AgentIsland")
                                          : L("切换到 ServerIsland", "Switch to ServerIsland"), () =>
            {
                if (!_store.Settings.AgentIslandEnabled) return;
                if (nextAgent) _island.OpenAgentMode();
                else
                {
                    _island.State.Page = IslandPage.List;
                    _island.State.SelectAgentMode(false);
                    _island.State.Pinned = true;
                    _island.SetHovering(true);
                }
            }));
        }
        menu.Items.Add(Item(L("立即刷新", "Refresh Now"), _engine.RefreshAll));
        menu.Items.Add(Item(L("摸一摸 Tako", "Pet Tako"), () => Poke(spin: true, showHeart: true)));
        menu.Items.Add(new Separator());

        var styleMenu = new MenuItem { Header = L("桌宠风格", "Pet Style") };
        foreach (var st in Enum.GetValues<PetStyle>())
        {
            var captured = st;
            styleMenu.Items.Add(Item(st.Label(), () => { _store.Settings.PetStyle = captured; _store.Touch(); }, _store.Settings.PetStyle == st));
        }
        menu.Items.Add(styleMenu);

        var sizeMenu = new MenuItem { Header = L("桌宠大小", "Pet Size") };
        foreach (var sz in Enum.GetValues<PetSize>())
        {
            var captured = sz;
            sizeMenu.Items.Add(Item(sz.Label(), () => { _store.Settings.PetSize = captured; _store.Touch(); }, _store.Settings.PetSize == sz));
        }
        menu.Items.Add(sizeMenu);

        menu.Items.Add(Item(L("边缘贴边半隐藏", "Edge Auto-Peek"), () =>
        {
            _store.Settings.PetEdgeDock = !_store.Settings.PetEdgeDock;
            _store.Touch();
        }, _store.Settings.PetEdgeDock));
        menu.Items.Add(new Separator());

        var modeMenu = new MenuItem { Header = L("显示方式", "Display Mode") };
        foreach (var dm in Enum.GetValues<DisplayMode>())
        {
            var captured = dm;
            modeMenu.Items.Add(Item(dm.Label(), () => { _store.Settings.DisplayMode = captured; _store.Touch(); }, _store.Settings.DisplayMode == dm));
        }
        menu.Items.Add(modeMenu);
        menu.Items.Add(Item(L("设置…", "Settings…"), _openSettings));

        menu.Opened += (_, _) => _island.State.MenusOpen++;
        menu.Closed += (_, _) =>
        {
            _island.State.MenusOpen = Math.Max(0, _island.State.MenusOpen - 1);
            UpdateDocking(animate: true);
        };
        menu.Open(_root);
    }

    public PixelRect ScreenRect => new(Position, new PixelSize((int)Math.Round(Bounds.Width * RenderScaling), (int)Math.Round(Bounds.Height * RenderScaling)));

    /// 根据整体状态更新心情、样式和徽章（只有变化时才重建视觉子树）。
    public void Refresh()
    {
        bool isAgent = IslandLayout.PrefersAgentMode(_engine, _store.Settings);
        var role = isAgent ? PetRole.Agent : PetRole.Server;
        var mood = isAgent ? _engine.AgentPetMood : _engine.PetMood;
        var style = _store.Settings.PetStyle;
        var size = _store.Settings.PetSize;

        string key;
        Control? badge = null;
        if (isAgent)
        {
            var sessions = _engine.AllAgentSessions;
            int waiting = sessions.Count(s => s.State == AgentState.Attention);
            int working = sessions.Count(s => s.State == AgentState.Working);
            int errors = sessions.Count(s => s.State == AgentState.Error);
            key = $"A|{waiting}|{working}|{errors}";
            if (waiting > 0) badge = StatusPill(Hue.Amber, count: $"{waiting}");
            else if (working > 0) badge = StatusPill(Hue.Mint, count: $"{working}");
            else if (errors > 0) badge = StatusPill(Hue.Coral, symbol: "exclamation");
        }
        else
        {
            int running = _engine.TotalRunning, pending = _engine.TotalPending;
            bool problem = _engine.HasProblem, error = _engine.HasError;
            key = $"S|{running}|{pending}|{problem}|{error}";
            if (problem && running == 0)
                badge = StatusPill(error ? Hue.Coral : Hue.Amber, symbol: "exclamation");
            else if (running > 0)
                badge = StatusPill(Hue.Mint, count: $"{running}");
            else if (pending > 0)
                badge = StatusPill(Hue.Amber, count: $"{pending}");
        }

        if (mood == _mood && role == _role && style == _style && size == _size && key == _badgeKey) return;
        _mood = mood;
        _role = role;
        _style = style;
        _size = size;
        _badgeKey = key;
        _badge = badge;

        _root.Children.Clear();
        if (style == PetStyle.Voxel3d)
        {
            _pet2d = null;
            _tako3d = new Tako3DView(mood, size.WindowSize(), role, ResolveScene(DateTime.Now))
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Yaw = _yaw,
                Pitch = _pitch,
                Roll = _roll,
                Squash = _squash,
                Tick = _tick,
                Phase = _phase,
                Dragging = _dragging,
                PeekEdge = _peekEdge,
                PeekProgress = _peekProgress,
            };
            _root.Children.Add(_tako3d);
        }
        else
        {
            _tako3d = null;
            _pet2d = new PetView(mood, size.SpriteSize(), role: role, showGlow: false)
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 2),
                WaveUntil = _waveUntil,
            };
            _root.Children.Add(_pet2d);
        }
        _bubbleKey = "";
        RebuildBubble();
        if (_badge != null) _root.Children.Add(_badge);
        UpdateDocking(animate: true);
    }

    void RebuildBubble()
    {
        var b = _bubble;
        string bkey = b == null ? "" : $"{b.Icon}|{b.Text}|{b.Tint}|{Width:0}";
        if (bkey == _bubbleKey) return;
        _bubbleKey = bkey;
        if (_bubbleView != null) { _root.Children.Remove(_bubbleView); _bubbleView = null; }
        if (b == null) return;
        _bubbleView = PixelBubble(b, Width);
        _root.Children.Add(_bubbleView);
    }

    internal static Control PixelBubble(PetBubble b, double winSize)
    {
        bool showText = b.Text.Length > 0 && winSize >= 90;
        return new Border
        {
            MinWidth = 19, Height = 19, CornerRadius = new CornerRadius(10),
            Background = Color.FromArgb(224, 20, 25, 36).B(),
            BorderBrush = b.Tint.WithAlpha(0.65).B(),
            BorderThickness = new Thickness(0.9),
            Padding = new Thickness(showText ? 6.5 : 5.5, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(2, 2, 0, 0),
            Child = H(3,
                new Icon(b.Icon, 8.5, b.Tint.B(), 2.8),
                showText ? T(b.Text, 9, FontWeight.SemiBold, Colors.White.WithAlpha(0.95)) : null)
                .HA(HorizontalAlignment.Center).VA(VerticalAlignment.Center),
        };
    }

    internal static Control StatusPill(Color color, string? count = null, string? symbol = null, bool left = false)
    {
        Control inner = symbol != null
            ? new Icon(symbol, 9, color.B(), 3.2)
            : H(3.5,
                new Border { Width = 5.5, Height = 5.5, CornerRadius = new CornerRadius(3), Background = color.B(), VerticalAlignment = VerticalAlignment.Center },
                T(count ?? "", 10.5, FontWeight.SemiBold, Colors.White.WithAlpha(0.96)));
        return new Border
        {
            MinWidth = 19, Height = 19, CornerRadius = new CornerRadius(10),
            Background = Color.FromArgb(220, 20, 25, 36).B(),
            BorderBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Colors.White.WithAlpha(0.24), 0), new GradientStop(color.WithAlpha(0.45), 1) },
            },
            BorderThickness = new Thickness(0.85),
            Padding = new Thickness(count != null ? 6 : 5.5, 0),
            HorizontalAlignment = left ? HorizontalAlignment.Left : HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(2, 2, 2, 0),
            Child = inner.HA(HorizontalAlignment.Center).VA(VerticalAlignment.Center),
        };
    }

    internal static Control Badge(Control content, Color c) => StatusPill(c, (content as TextBlock)?.Text);
}
