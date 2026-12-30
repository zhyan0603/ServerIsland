using ServerIsland.Core;

namespace ServerIsland.Desktop.Island;

public enum PageKind { List, Job, History, Picker, Jobs, Partitions, Costs }

/// 展开面板里的二级页面。
public sealed record IslandPage(PageKind Kind, Guid Host = default, string Job = "")
{
    public static readonly IslandPage List = new(PageKind.List);
}

/// 刘海的界面状态（悬停、当前页面、固定……），以及各页面需要跨重建保存的状态。
public sealed class IslandState
{
    public bool Hovering;
    public DateTime WaveUntil;
    public bool IsAgentMode { get; private set; }
    public bool AgentSessionsTab;
    public bool AgentModelPerf;
    public event Action? ModeChanged;
    public bool Pinned;
    /// 合并的空闲机器是否临时展开。
    public bool ShowIdle;
    public NotchGeometry Geometry = NotchGeometry.Virtual;
    /// 桌宠模式：面板浮在小章鱼旁边，不和屏幕顶边衔接。
    public bool Floating;
    /// 仅托盘模式：平时不显示刘海和桌宠，只在点击托盘或异常弹出时临时出现。
    public bool StatusBarMode;
    /// 全部任务页打开时是否默认切到历史标签（工作台点击"今日完成"时为 true）。
    public bool JobsInitialHistory;
    /// 打开详情时的任务快照（任务结束后仍能看到详情）。
    public RemoteJob? PinnedJob;
    /// 菜单 / 右键菜单打开期间鼠标会移到形状外，此时不要收起。
    public int MenusOpen;
    /// 长按危险操作按钮按住期间暂缓后台数据重建，避免打断长按手势。
    public bool HoldActive;
    /// 菜单或长按结束时的回调，用于补执行暂缓的重建。
    public Action OnInteractionIdle = () => { };
    /// 按主机 ID 查询当前刷新状态（供卡片加载圈原地切换可见性）。
    public Func<Guid, bool>? IsHostRefreshing;
    /// 卡片列表可以滚动时的位置（重建后恢复）。
    public Avalonia.Vector ListOffset;
    /// 全部任务页的筛选条件（打开详情再返回时保留）。
    public JobsFilter Jobs = new();
    /// 详情页"返回"回到哪里（从全部任务页打开时回到那里）。
    public IslandPage? ReturnPage;

    /// 打开全部任务页：从卡片进来时只看那台服务器，从头部进来时看全部。
    public void OpenAllJobs(Guid? host = null)
    {
        Jobs = new JobsFilter(Host: host);
        Page = new IslandPage(PageKind.Jobs);
    }

    /// 切换服务器监控与 AI Agent 模式。
    public void ToggleAgentMode() => SelectAgentMode(!IsAgentMode);

    public void SelectAgentMode(bool showAgents)
    {
        if (IsAgentMode == showAgents) return;
        IsAgentMode = showAgents;
        Page = IslandPage.List;
        ModeChanged?.Invoke();
    }

    IslandPage _page = IslandPage.List;
    public IslandPage Page
    {
        get => _page;
        set
        {
            if (_page == value) return;
            _page = value;
            PageState?.Dispose();
            PageState = null;
            PageChanged?.Invoke();
        }
    }

    /// 当前二级页面的状态（详情页的日志、历史列表……），换页时释放。
    public PageStateBase? PageState;

    public event Action? PageChanged;
    public Action OpenSettings = () => { };
    public Action OpenWorkbench = () => { };
    public Action<Guid>? OpenWorkbenchHost;
    public Guid? WorkbenchHost;
    public bool ScrollToHostJobs;
    public bool Workbench;
    public bool WideWorkbench;
    public bool ShortWorkbench;
    public string WorkbenchQuery = "";
    public bool? ExpandedAgentSessions;

    /// 工作台顶部是否显示返回按钮：进入单台服务器或任意二级详情页时显示，侧栏一级页面不显示。
    public bool CanWorkbenchGoBack
    {
        get
        {
            if (IsAgentMode) return false;
            return Page.Kind switch
            {
                PageKind.Job or PageKind.History or PageKind.Partitions or PageKind.Picker => true,
                PageKind.List => WorkbenchHost != null,
                PageKind.Jobs or PageKind.Costs => ReturnPage != null,
                _ => false,
            };
        }
    }

    public bool WorkbenchGoBack()
    {
        if (!CanWorkbenchGoBack) return false;
        if (ReturnPage is { } ret)
        {
            ReturnPage = null;
            Page = ret;
            return true;
        }
        if (Page.Kind != PageKind.List)
        {
            Page = IslandPage.List;
            return true;
        }
        if (WorkbenchHost != null)
        {
            WorkbenchHost = null;
            RequestRebuild();
            return true;
        }
        return false;
    }
    /// 打开设置并切到某一页（如费用页的"设置单价"："billing"）。
    public Action<string> OpenSettingsPage = _ => { };
    public Action Unpinned = () => { };
    public Action RequestRebuild = () => { };

    public double ContentHeight(List<(HostConfig Host, HostSnapshot Snap)> hosts, bool fold, bool agentEnabled = true) =>
        agentEnabled && IsAgentMode ? IslandLayout.AgentHeight :
        Page.Kind == PageKind.List ? IslandLayout.ContentHeight(hosts, fold, ShowIdle) : IslandLayout.PageHeight;

    public T StateFor<T>(Func<T> create) where T : PageStateBase
    {
        if (PageState is T t) return t;
        PageState?.Dispose();
        var s = create();
        PageState = s;
        return s;
    }
}

public abstract class PageStateBase : IDisposable
{
    readonly CancellationTokenSource _cts = new();
    public CancellationToken Token => _cts.Token;
    public bool Disposed => _cts.IsCancellationRequested;
    public virtual void Dispose() => _cts.Cancel();
}

public enum CancelStageKind { Idle, Confirm, Running, Result }

public sealed class JobDetailState : PageStateBase
{
    public JobDetail? Detail;
    public bool Loading;
    public int LoadingCount;
    public bool ShowStderr;
    /// 详情页的小曲线（VASP 结构优化有能量和最大力两张，并排显示）。
    public List<AppCurve> Curves = [];
    public int? ExpandedChart;
    public Dictionary<int, CurveChart.Selection> ChartSelections = [];
    public CancelStageKind Stage = CancelStageKind.Idle;
    public bool Force;
    public CancelOutcome? Outcome;
    public bool WasTerm;
    public bool Started;
    public int LastLogCount = -1;
    public Avalonia.Vector LogOffset;
}

public sealed class HistoryState : PageStateBase
{
    public List<HistoryEntry>? Entries;
    public bool FromServer;
    public bool Started;
    public HashSet<string> ExpandedErrors = new(StringComparer.Ordinal);
}

public sealed class PickerState : PageStateBase
{
    public List<RemoteJob>? Procs;
    public bool Started;
}

public sealed class PartitionsState : PageStateBase
{
    public List<PartitionStat>? Stats;
    public DateTime At = DateTime.Now;
    public string? Error;
    public bool Loading;
    public bool Started;
    public bool SortByCpu;
    public bool FreeOnly;
}

public enum JobsStatus { All, Running, Pending, Array }

/// 全部任务页的筛选条件。放在 IslandState 里：从这里打开详情再返回时保持不变。
public sealed record JobsFilter(string Query = "", Guid? Host = null, JobsStatus Status = JobsStatus.All, bool StarredOnly = false, bool SolverOnly = false, bool OverrunOnly = false, bool Focus = false, bool Timeline = false, bool CalendarView = true, int Horizon = 7, DateTime? SelectedDay = null)
{
    public bool Matches(RemoteJob j, bool starred, string hostName)
    {
        if (StarredOnly && !starred) return false;
        if (SolverOnly && j.App == null) return false;
        if (OverrunOnly && j.OverrunSamples < 3) return false;
        switch (Status)
        {
            case JobsStatus.Running when j.RunningUnits == 0: return false;
            case JobsStatus.Pending when j.PendingUnits == 0: return false;
            case JobsStatus.Array when j.Array == null: return false;
        }
        var q = Query.Trim().ToLowerInvariant();
        if (q.Length == 0) return true;
        return j.Name.ToLowerInvariant().Contains(q) || j.Id.ToLowerInvariant().Contains(q) || j.Detail.ToLowerInvariant().Contains(q)
            || hostName.ToLowerInvariant().Contains(q) || (j.Workdir?.ToLowerInvariant().Contains(q) ?? false);
    }
}

public sealed class AllJobsState : PageStateBase
{
    public Avalonia.Controls.TextBox? SearchBox;
    public Avalonia.Controls.Control? SearchClearButton;
    public Avalonia.Controls.Border? SearchCapsule;
    public Avalonia.Vector ScrollOffset;
    public bool ShowHistory;
    public List<(Guid Host, string Id)> Compare = [];
    public int HistoryOutcome;   // 0=全部 1=已完成 2=失败/超时
    public HashSet<string> ExpandedErrors = new(StringComparer.Ordinal);
}
