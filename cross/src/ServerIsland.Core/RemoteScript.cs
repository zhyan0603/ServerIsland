using System.Text;
using System.Text.RegularExpressions;

namespace ServerIsland.Core;

/// 一次轮询只开一个 SSH 通道：把所有要采集的命令拼成一个脚本，
/// 每段输出用 `@@SI:` 标记分隔，并带上退出码，方便定位哪条命令有问题。
/// 这里生成的脚本与 Swift 版（Sources/ServerIsland/Monitor/RemoteScript.swift）逐字对应。
public static class RemoteScript
{
    public const string Marker = "@@SI:";

    /// 计费要查的资源：`Known` 是已经知道资源的作业（默认 squeue 时脚本自己从这一轮的列表里找新作业，跳过它们）；
    /// `Query` 是自定义了 squeue 时要查的作业（上一轮看到的运行中作业）。
    public sealed record AllocRequest(IReadOnlyList<string> Query, IReadOnlyList<string> Known)
    {
        public static readonly AllocRequest Empty = new([], []);
        public bool Same(AllocRequest o) => Query.SequenceEqual(o.Query) && Known.SequenceEqual(o.Known);
    }

    public static string ShellQuote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    static string SectionText(string name, string body) =>
        $"printf '{Marker}SEC {name}\\n'\n{{ {body}\n}} 2>&1\nprintf '{Marker}RC %s\\n' \"$?\"";

    /// 默认的 squeue 命令后面再接上状态和工作目录（用 `|@@SI:WD|` 隔开），一次查询同时给任务列表、工作目录和计算软件识别用。
    public const string SqueueWithWorkdir = """squeue -u "$(id -un)" -h -o '%i|%j|%T|%M|%l|%D|%R|%P|%F|%K|@@SI:WD|%T|%Z'""";

    /// 一个周期里的数据尽量只取一次，存在 shell 变量里给后面的段用（说明见 Swift 版 RemoteScript.build）：
    /// `SI_JW` / `SI_PQ`（调度系统只查询一次）、`SI_PT`（进程只遍历一遍）、`SI_GA`（nvidia-smi 的计算进程）。
    /// `appSignatures`：上次识别结果的文件签名（目录 → 签名），文件没变的目录不再重读。`includeDisk`：磁盘由引擎决定隔几分钟查一次。
    /// `alloc`：打开计费时不为 null。Slurm 是还不知道分到多少资源的运行中作业（每个作业只查一次 scontrol show job，
    /// 新版本的字段叫 AllocTRES，老版本叫 TRES）。输出 `作业号|分到的资源|每节点申请的资源|整个作业申请的资源|节点数`：
    /// 有的 Slurm 没把 gres/gpu 写进 AccountingStorageTRES，分到的资源里就没有卡，这时按申请的卡数算（见 JobAlloc.Parse）；PBS 直接从这一轮的 qstat -f 全文里取，不再查询。
    public static string Build(HostConfig host, IReadOnlyDictionary<string, string>? appSignatures = null, bool includeDisk = true,
                               AllocRequest? alloc = null, IReadOnlyDictionary<string, string>? agentSignatures = null)
    {
        var c = host.Commands;
        var lines = new List<string> { $"printf '{Marker}BEGIN\\n'" };
        if (c.Preamble.Trim().Length > 0) lines.Add(c.Preamble);
        lines.Add("""si_rc() { return "$1"; }""");
        void Sec(string name, string body) => lines.Add(SectionText(name, body));

        if (host.ShowCPU) Sec("cpu", "head -n 1 /proc/stat; nproc; cat /proc/loadavg");
        if (host.ShowMemory) Sec("mem", "grep -E '^(MemTotal|MemAvailable):' /proc/meminfo");
        bool listsProcesses = host.Kind == HostKind.Direct || (host.Kind.IsScheduler() && host.SlurmAlsoProcesses);
        if (host.ShowGPU || (listsProcesses && host.WatchJobs))
        {
            // 没有 nvidia-smi 的机器直接跳过，不算错误。
            Sec("gpu", $"if command -v nvidia-smi >/dev/null 2>&1; then {c.Gpu}; else echo '{Marker}NA'; fi");
            if (listsProcesses && host.WatchJobs)
                Sec("gpuapps", """if command -v nvidia-smi >/dev/null 2>&1; then SI_GA=$(""" + c.GpuApps
                    + """); SI_RC=$?; [ -z "$SI_GA" ] || printf '%s\n' "$SI_GA"; si_rc $SI_RC; else echo '""" + Marker + "NA'; fi");
        }
        if (host.WatchJobs)
        {
            if (host.Kind == HostKind.Slurm)
            {
                if (c.Squeue == CommandSet.Defaults.Squeue)
                    Sec("squeue", $$"""
                        SI_Q=$({{SqueueWithWorkdir}} 2>&1); SI_RC=$?
                        [ -z "$SI_Q" ] || printf '%s\n' "$SI_Q" | sed 's/|@@SI:WD|.*$//'
                        SI_JW=$(printf '%s\n' "$SI_Q" | sed -n 's/^\([^|]*\)|.*|@@SI:WD|/\1|/p')
                        si_rc $SI_RC
                        """);
                else Sec("squeue", c.Squeue);
            }
            else if (host.Kind == HostKind.Pbs)
                Sec("qstat", PbsFunction + $"if command -v qstat >/dev/null 2>&1; then SI_PQ=$({{ {c.Qstat}\n}}); printf '%s\\n' \"$SI_PQ\" | si_pbs q; else echo 'qstat: command not found'; false; fi");
            if (alloc != null)
            {
                const string body = """SI_S=$(scontrol show job -o "$j" 2>/dev/null | head -n 1 | tr ' ' '\n'); """
                    + """si_v() { printf '%s\n' "$SI_S" | sed -n "s/^$1=//p" | head -n 1; }; """
                    + """printf '%s|%s|%s|%s|%s\n' "$j" "$(si_v AllocTRES)$(si_v TRES)" "$(si_v TresPerNode)" "$(si_v TresPerJob)" "$(si_v NumNodes)"; done; true""";
                if (host.Kind == HostKind.Slurm && c.Squeue == CommandSet.Defaults.Squeue)
                {
                    // 默认 squeue：这一轮的运行中作业就在 SI_JW 里，跳过已经知道资源的，同一轮就能查到新作业（一轮最多 20 个）。
                    var known = string.Join(" ", alloc.Known.Select(SafeSlurmID).Where(x => x != null).Take(300));
                    Sec("alloc", "SI_K=' " + known + " '; " + """SI_N=0; for j in $(printf '%s\n' "$SI_JW" | awk -F'|' '$2 == "RUNNING" { print $1 }'); do """
                        + """case "$SI_K" in *" $j "*) continue;; esac; SI_N=$((SI_N + 1)); [ "$SI_N" -le 20 ] || break; """ + body);
                }
                else if (host.Kind == HostKind.Slurm)
                {
                    // 自定义了 squeue：查上一轮看到、还不知道资源的运行中作业。
                    var ids = alloc.Query.Select(SafeSlurmID).Where(x => x != null).Take(20).Select(x => ShellQuote(x!)).ToList();
                    if (ids.Count > 0) Sec("alloc", "for j in " + string.Join(" ", ids) + "; do " + body);
                }
                else if (host.Kind == HostKind.Pbs)
                    Sec("alloc", """printf '%s\n' "$SI_PQ" | si_pbs t""");
            }
            if (listsProcesses || (host.Kind.IsScheduler() && host.DetectApps))
                lines.Add(AppDetectors.JobIDFunction + ProcessScan(host));
            if (listsProcesses) Sec("procs", c.Processes);
            // 属于作业的进程（环境变量里有 SLURM_JOB_ID / PBS_JOBID）由作业行显示，不再重复列出。
            if (host.Kind.IsScheduler() && host.SlurmAlsoProcesses)
                Sec("slurmpids", """printf '%s\n' "$SI_PT" | awk -F'|' '$2 != "" { print $1 }'""");
            Sec("workdirs", WorkdirScript(host));
            if (host.DetectApps) Sec("apps", AppDetectors.Script(host, appSignatures));
        }
        if (host.Kind == HostKind.Direct && host.Watched.Count > 0)
        {
            var pids = string.Join(",", host.Watched.Select(w => w.Pid).Where(p => Text.Int(p) != null));
            // 不加 -u：监听的进程不受过滤规则影响。不存在的 PID 会让 ps 返回非 0，属于正常情况。
            if (pids.Length > 0) Sec("watch", $"ps -o pid=,etimes=,pcpu=,rss=,args= -p {pids}; true");
        }
        if (host.ShowDisk && includeDisk) Sec("disk", c.Disk);
        if (host.ReadProgressFiles)
        {
            Sec("progress", $$"""
                for f in {{c.ProgressGlob}}; do
                  [ -f "$f" ] || continue
                  printf '{{Marker}}FILE %s\n' "$f"; head -c 4096 "$f"; echo
                done; true
                """);
        }
        if (host.ReadRemoteAgents) Sec("agents", RemoteAgentsScript(agentSignatures));
        lines.Add($"printf '{Marker}END\\n'");
        return string.Join("\n", lines) + "\n";
    }

    /// 只读采集远端 AI Agent（Antigravity / Claude Code / Codex / OpenCode）近期用量与会话状态（最近 8 天）。
    public static string RemoteAgentsScript(IReadOnlyDictionary<string, string>? signatures = null)
    {
        var sigPayload = signatures == null ? "" : string.Join("\n",
            signatures.Where(kv => !kv.Key.Contains('\t') && !kv.Key.Contains('\n'))
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => $"{kv.Key}\t{kv.Value}"));
        var envPrefix = sigPayload.Length == 0 ? "" : $"SI_ASIG={ShellQuote(sigPayload)} ";
        const string pyBody = """
            import glob, json, math, os, shutil, sqlite3, subprocess, time
            from datetime import datetime, timezone
            from pathlib import Path

            now = time.time()
            cutoff = now - 8 * 86400
            cached = {}
            for row in os.environ.get("SI_ASIG", "").splitlines():
                if "\t" in row:
                    p, sig = row.split("\t", 1)
                    cached[p] = sig

            def tsv(s):
                return str(s or "").replace("\t", " ").replace("\r", " ").replace("\n", " ")

            def parse_ts(v):
                if isinstance(v, (int, float)) and not isinstance(v, bool):
                    try:
                        t = float(v)
                    except (TypeError, ValueError, OverflowError):
                        return 0.0
                    if not math.isfinite(t) or t <= 0:
                        return 0.0
                    if t > 1e17:
                        t /= 1e9
                    elif t > 1e14:
                        t /= 1e6
                    elif t > 1e11:
                        t /= 1e3
                    return t if 0 < t < 253402300800 else 0.0
                if not isinstance(v, str) or len(v) < 19:
                    return 0.0
                try:
                    dt = datetime.strptime(v[:19], "%Y-%m-%dT%H:%M:%S").replace(tzinfo=timezone.utc)
                    rest = v[19:]
                    if rest.startswith("."):
                        i = 1
                        while i < len(rest) and rest[i].isdigit():
                            i += 1
                        rest = rest[i:]
                    if rest.startswith("+") or rest.startswith("-"):
                        sgn = -1 if rest[0] == "-" else 1
                        z = rest[1:].replace(":", "")
                        if len(z) >= 4 and z[:4].isdigit():
                            t = dt.timestamp() - sgn * (int(z[:2]) * 3600 + int(z[2:4]) * 60)
                            return t if 0 < t < 253402300800 else 0.0
                    t = dt.timestamp()
                    return t if 0 < t < 253402300800 else 0.0
                except Exception:
                    return 0.0

            def hour_utc(ts):
                try:
                    return datetime.fromtimestamp(ts, timezone.utc).strftime("%Y-%m-%dT%H")
                except (OSError, OverflowError, ValueError):
                    return ""

            def clean_title(s):
                if not s:
                    return ""
                s = str(s).replace("<USER_REQUEST>", "").replace("</USER_REQUEST>", "")
                if "<ADDITIONAL_METADATA>" in s:
                    s = s.split("<ADDITIONAL_METADATA>", 1)[0]
                for ln in s.splitlines():
                    ln = " ".join(ln.split())
                    if ln:
                        return ln[:60]
                return ""

            def is_tag_block(s):
                s = str(s or "").lstrip()
                return len(s) > 1 and s[0] == "<" and (s[1].isalpha() or s[1] in "/!")

            def file_sig(p, wal=False):
                try:
                    st = os.stat(p)
                except OSError:
                    return None
                mtime = st.st_mtime
                sig = f"{getattr(st, 'st_mtime_ns', int(mtime * 1e9))}:{st.st_size}"
                if wal:
                    try:
                        ws = os.stat(p + "-wal")
                        mtime = max(mtime, ws.st_mtime)
                        sig += f":{getattr(ws, 'st_mtime_ns', int(ws.st_mtime * 1e9))}:{ws.st_size}"
                    except OSError:
                        pass
                return sig if mtime >= cutoff else None

            def add_bucket(fb, hour, model, in_t, out_t, cr_t, cw_t=0):
                if not hour:
                    return
                k = (hour, model)
                b = fb.get(k)
                if b is None:
                    fb[k] = [1, in_t, out_t, cr_t, cw_t]
                else:
                    b[0] += 1
                    b[1] += in_t
                    b[2] += out_t
                    b[3] += cr_t
                    b[4] += cw_t

            def emit_file(p, sig, tool, fbuckets, slist):
                print(f"F\t{tsv(p)}\t{sig}")
                for (hour, model), b in sorted(fbuckets.items()):
                    print(f"U\t{tool}\t{hour}\t{tsv(model)}\t{b[0]}\t{b[1]}\t{b[2]}\t{b[3]}\t{b[4]}")
                for st_ts, sid, st, cwd, model, tok, title in slist:
                    print(f"S\t{tool}\t{tsv(sid)}\t{st}\t{int(st_ts)}\t{tsv(cwd)}\t{tsv(model)}\t{int(tok)}\t{tsv(title)}")

            def scan_antigravity(p, sig):
                sid = os.path.basename(os.path.dirname(os.path.dirname(os.path.dirname(p))))
                title = ""
                cwd = ""
                steps = {}
                last_type = ""
                last_status = ""
                last_ts = 0.0
                last_tools = []
                last_model = ""
                try:
                    with open(p, "r", encoding="utf-8", errors="ignore") as f:
                        for idx_no, raw in enumerate(f):
                            if not raw.strip():
                                continue
                            try:
                                d = json.loads(raw)
                            except Exception:
                                continue
                            if not isinstance(d, dict):
                                continue
                            if not cwd and isinstance(d.get("cwd"), str):
                                cwd = d["cwd"]
                            t = d.get("type") or ""
                            ts_s = d.get("created_at") or ""
                            ts = parse_ts(ts_s)
                            if t == "USER_INPUT" and not title:
                                title = clean_title(d.get("content") or "")
                            if t != "SYSTEM_MESSAGE" and ts >= last_ts:
                                last_type = t
                                last_status = d.get("status") or ""
                                last_ts = ts
                                tcs = d.get("tool_calls") or []
                                last_tools = [tc.get("name") or "" for tc in tcs if isinstance(tc, dict)]
                                m = (d.get("model") or "").strip()
                                if m:
                                    last_model = m
                            if t == "PLANNER_RESPONSE" and ts > 0:
                                idx = d.get("step_index")
                                key = idx if idx is not None else f"{ts_s}#{idx_no}"
                                steps[key] = (
                                    ts,
                                    (d.get("model") or "").strip(),
                                    int(d.get("input_tokens") or 0),
                                    int(d.get("output_tokens") or 0),
                                    int(d.get("cache_read_tokens") or 0),
                                    int(d.get("cache_write_tokens") or d.get("cache_creation_tokens") or 0),
                                )
                except OSError:
                    return
                fb = {}
                sess_tok = 0
                for st_ts, model, in_t, out_t, cr_t, cw_t in steps.values():
                    sess_tok += in_t + out_t + cr_t + cw_t
                    if st_ts >= cutoff:
                        add_bucket(fb, hour_utc(st_ts), model, in_t, out_t, cr_t, cw_t)
                slist = []
                if last_ts > 0 and (now - last_ts) < 7200:
                    age = now - last_ts
                    if last_type == "PLANNER_RESPONSE" and "ask_question" in last_tools and age < 1800:
                        st = "attention"
                    elif last_status == "ERROR":
                        st = "error"
                    elif (last_type in ("USER_INPUT", "GENERIC") or (last_type == "PLANNER_RESPONSE" and last_tools)) and age < 300:
                        st = "working"
                    else:
                        st = "done"
                    slist.append((last_ts, sid, st, cwd, last_model, sess_tok, title))
                emit_file(p, sig, "antigravity", fb, slist)

            def claude_text(content):
                if isinstance(content, str):
                    s = content.strip()
                    if s.startswith("[Request interrupted by user"):
                        return "", "interrupted"
                    if s.startswith("<command-") or s.startswith("<local-command") or s.startswith("<system-reminder"):
                        return "", "user"
                    return clean_title(s), "user"
                if isinstance(content, list):
                    texts = [b.get("text") or "" for b in content if isinstance(b, dict) and b.get("type") == "text"]
                    has_tr = any(isinstance(b, dict) and b.get("type") == "tool_result" for b in content)
                    has_user_tx = False
                    for tx in texts:
                        s = tx.strip()
                        if s.startswith("[Request interrupted by user"):
                            return "", "interrupted"
                        if s and not s.startswith("<system-reminder") and not s.startswith("<command-") and not s.startswith("<local-command"):
                            has_user_tx = True
                            ct = clean_title(s)
                            if ct:
                                return ct, "user"
                    return "", "tool_result" if (has_tr and not has_user_tx) else "user"
                return "", "user"

            def scan_claude(p, sig):
                sid = os.path.basename(p)[:-6]
                title = ""
                cwd = ""
                msgs = {}
                last_ts = 0.0
                last_type = ""
                last_tools = []
                last_stop = None
                last_model = ""
                last_err = False
                try:
                    with open(p, "r", encoding="utf-8", errors="ignore") as f:
                        for line_no, raw in enumerate(f):
                            if not raw.strip():
                                continue
                            try:
                                d = json.loads(raw)
                            except Exception:
                                continue
                            if not isinstance(d, dict):
                                continue
                            if d.get("isSidechain"):
                                continue
                            t = d.get("type") or ""
                            ts = parse_ts(d.get("timestamp"))
                            if d.get("sessionId"):
                                sid = str(d["sessionId"])
                            if not cwd and isinstance(d.get("cwd"), str):
                                cwd = d["cwd"]
                            if t == "user" and not d.get("isMeta"):
                                msg = d.get("message") or {}
                                txt, ukind = claude_text(msg.get("content") if isinstance(msg, dict) else d.get("content"))
                                if txt and not title:
                                    title = txt
                                if ts >= last_ts:
                                    last_ts = ts
                                    last_type = ukind
                                    last_tools = []
                                    last_stop = None
                                    last_err = False
                            elif t == "assistant" and isinstance(d.get("message"), dict):
                                msg = d["message"]
                                model = str(msg.get("model") or "").strip()
                                mid = str(msg.get("id") or f"__line_{line_no}")
                                stop = msg.get("stop_reason")
                                u = msg.get("usage") or {}
                                in_t = int(u.get("input_tokens") or 0)
                                out_t = int(u.get("output_tokens") or 0)
                                cr_t = int(u.get("cache_read_input_tokens") or 0)
                                cw_t = int(u.get("cache_creation_input_tokens") or 0)
                                if model != "<synthetic>":
                                    msgs[mid] = (ts, model, in_t, out_t, cr_t, cw_t)
                                if ts >= last_ts:
                                    last_ts = ts
                                    last_type = "assistant"
                                    if model and model != "<synthetic>":
                                        last_model = model
                                    cnt = msg.get("content") or []
                                    last_tools = [b.get("name") or "" for b in cnt if isinstance(b, dict) and b.get("type") == "tool_use"] if isinstance(cnt, list) else []
                                    last_stop = stop
                                    last_err = bool(d.get("isApiErrorMessage") or msg.get("error"))
                except OSError:
                    return
                fb = {}
                sess_tok = 0
                for m_ts, model, in_t, out_t, cr_t, cw_t in msgs.values():
                    tok = in_t + out_t + cr_t + cw_t
                    sess_tok += tok
                    if m_ts >= cutoff and tok > 0:
                        add_bucket(fb, hour_utc(m_ts), model, in_t, out_t, cr_t, cw_t)
                slist = []
                if last_ts > 0 and (now - last_ts) < 7200:
                    age = now - last_ts
                    if last_err:
                        st = "error"
                    elif last_type == "assistant" and ("AskUserQuestion" in last_tools or "ExitPlanMode" in last_tools) and age < 1800:
                        st = "attention"
                    elif (last_type in ("user", "tool_result") or (last_type == "assistant" and (last_stop is None or last_stop == "tool_use"))) and age < 300:
                        st = "working"
                    else:
                        st = "done"
                    slist.append((last_ts, sid, st, cwd, last_model, sess_tok, title))
                emit_file(p, sig, "claude", fb, slist)

            def scan_codex(p, sig):
                sid = os.path.basename(p)[:-6]
                title = ""
                cwd = ""
                cur_model = ""
                is_user = True
                in_turn = False
                open_reqs = {}
                last_ts = 0.0
                prev_tot = (0, 0, 0)
                sess_tok = 0
                fb = {}
                try:
                    with open(p, "r", encoding="utf-8", errors="ignore") as f:
                        for raw in f:
                            if not raw.strip():
                                continue
                            try:
                                o = json.loads(raw)
                            except Exception:
                                continue
                            if not isinstance(o, dict):
                                continue
                            t = o.get("type") or ""
                            pl = o.get("payload")
                            if not isinstance(pl, dict):
                                pl = {}
                            pt = pl.get("type") or ""
                            ts = parse_ts(o.get("timestamp"))
                            if t == "session_meta":
                                if pl.get("id"):
                                    sid = str(pl["id"])
                                if not cwd and isinstance(pl.get("cwd"), str):
                                    cwd = pl["cwd"]
                                if pl.get("parent_thread_id") or pl.get("source") == "subagent":
                                    is_user = False
                            elif t == "turn_context":
                                m = str(pl.get("model") or "").strip()
                                if m:
                                    cur_model = m
                            elif t == "event_msg":
                                if pt == "user_message":
                                    umsg = str(pl.get("message") or "").strip()
                                    if umsg and not is_tag_block(umsg):
                                        open_reqs.clear()
                                        if not title:
                                            title = clean_title(umsg)
                                    last_ts = max(last_ts, ts)
                                elif pt == "task_started":
                                    in_turn = True
                                    last_ts = max(last_ts, ts)
                                elif pt == "task_complete":
                                    in_turn = False
                                    for rcid in [k for k, v in open_reqs.items() if not v[0]]:
                                        del open_reqs[rcid]
                                    last_ts = max(last_ts, ts)
                                elif pt == "turn_aborted":
                                    in_turn = False
                                    open_reqs.clear()
                                    last_ts = max(last_ts, ts)
                                elif pt == "token_count":
                                    last_ts = max(last_ts, ts)
                                    tot = (pl.get("info") or {}).get("total_token_usage")
                                    if isinstance(tot, dict):
                                        ci = int(tot.get("input_tokens") or 0)
                                        cc = int(tot.get("cached_input_tokens") or 0)
                                        co = int(tot.get("output_tokens") or 0)
                                        if (ci, cc, co) != prev_tot:
                                            if ci < prev_tot[0] or cc < prev_tot[1] or co < prev_tot[2]:
                                                di, dc, do = ci, cc, co
                                            else:
                                                di, dc, do = ci - prev_tot[0], cc - prev_tot[1], co - prev_tot[2]
                                            prev_tot = (ci, cc, co)
                                            cr_t = min(di, dc)
                                            fresh_in = max(0, di - cr_t)
                                            tok = fresh_in + do + cr_t
                                            sess_tok += tok
                                            if ts >= cutoff and tok > 0:
                                                add_bucket(fb, hour_utc(ts), cur_model, fresh_in, do, cr_t)
                            elif t == "response_item":
                                last_ts = max(last_ts, ts)
                                if pt == "function_call":
                                    name = str(pl.get("name") or "").split(".")[-1]
                                    cid = pl.get("call_id") or ""
                                    if name in ("request_user_input", "request_user_input_async") and cid:
                                        args_raw = pl.get("arguments")
                                        args = args_raw if isinstance(args_raw, dict) else None
                                        if args is None and isinstance(args_raw, str):
                                            try:
                                                args = json.loads(args_raw)
                                            except Exception:
                                                args = None
                                        qs = args.get("questions") if isinstance(args, dict) else None
                                        if isinstance(qs, list) and qs:
                                            qlist = [str((q.get("title") or q.get("question") or "") if isinstance(q, dict) else "").strip() for q in qs]
                                            open_reqs[cid] = [name.endswith("_async"), set(range(len(qs))), qlist]
                                elif pt == "function_call_output":
                                    cid = pl.get("call_id") or ""
                                    if cid in open_reqs and not open_reqs[cid][0]:
                                        del open_reqs[cid]
                                elif pt == "message" and pl.get("role") == "user":
                                    cnt = pl.get("content") or []
                                    texts = [b.get("text") or "" for b in cnt if isinstance(b, dict)]
                                    body = "\n".join(texts)
                                    otag = "<send_user_message_question_reply>"
                                    ctag = "</send_user_message_question_reply>"
                                    b0 = body.find(otag)
                                    b1 = body.find(ctag)
                                    if b0 >= 0 and b1 >= b0 + len(otag):
                                        try:
                                            replies = json.loads(body[b0 + len(otag):b1].strip())
                                        except Exception:
                                            replies = None
                                        if isinstance(replies, list):
                                            matched_any = False
                                            for rep in replies:
                                                if not isinstance(rep, dict):
                                                    continue
                                                qid_raw = rep.get("questionItemId")
                                                qid = qid_raw if isinstance(qid_raw, list) else None
                                                if qid is None and isinstance(qid_raw, str):
                                                    try:
                                                        qid = json.loads(qid_raw)
                                                    except Exception:
                                                        qid = None
                                                if isinstance(qid, list) and len(qid) >= 3 and isinstance(qid[1], str) and isinstance(qid[2], int):
                                                    rcid, ridx = qid[1], qid[2]
                                                    if rcid in open_reqs:
                                                        open_reqs[rcid][1].discard(ridx)
                                                        if not open_reqs[rcid][1]:
                                                            del open_reqs[rcid]
                                                    matched_any = True
                                                elif isinstance(rep.get("call_id"), str) and rep["call_id"] in open_reqs:
                                                    rcid = rep["call_id"]
                                                    ridx = rep.get("index")
                                                    if isinstance(ridx, int):
                                                        open_reqs[rcid][1].discard(ridx)
                                                    else:
                                                        open_reqs[rcid][1].clear()
                                                    if not open_reqs[rcid][1]:
                                                        del open_reqs[rcid]
                                                    matched_any = True
                                            if not matched_any and replies:
                                                qtexts = {str(rep.get("question") or "").strip() for rep in replies if isinstance(rep, dict)} - {""}
                                                if qtexts:
                                                    for rcid in list(open_reqs):
                                                        idxs, qlist = open_reqs[rcid][1], open_reqs[rcid][2]
                                                        for qi in list(idxs):
                                                            if qi < len(qlist) and qlist[qi] in qtexts:
                                                                idxs.discard(qi)
                                                        if not idxs:
                                                            del open_reqs[rcid]
                                    else:
                                        user_parts = [tx.strip() for tx in texts if tx.strip() and not is_tag_block(tx)]
                                        if user_parts:
                                            open_reqs.clear()
                                            if not title:
                                                title = clean_title("\n".join(user_parts))
                except OSError:
                    return
                slist = []
                if is_user and last_ts > 0 and (now - last_ts) < 7200:
                    age = now - last_ts
                    if open_reqs and age < 1800:
                        st = "attention"
                    elif in_turn and age < 300:
                        st = "working"
                    else:
                        st = "done"
                    slist.append((last_ts, sid, st, cwd, cur_model, sess_tok, title))
                emit_file(p, sig, "codex", fb, slist)

            def scan_opencode(p, sig):
                fb = {}
                sinfo = {}
                mstate = {}
                stoks = {}
                try:
                    conn = sqlite3.connect(Path(os.path.abspath(p)).as_uri() + "?mode=ro", uri=True, timeout=0.5)
                except Exception:
                    return
                try:
                    tables = {r[0] for r in conn.execute("SELECT name FROM sqlite_master WHERE type='table'")}
                    sm_cols = {r[1] for r in conn.execute("PRAGMA table_info(session_message)")} if "session_message" in tables else set()
                    m_cols = {r[1] for r in conn.execute("PRAGMA table_info(message)")} if "message" in tables else set()
                    sm_ok = {"session_id", "time_created", "data"}.issubset(sm_cols)
                    m_ok = {"session_id", "time_created", "data"}.issubset(m_cols)
                    if not sm_ok and not m_ok:
                        return
                    if sm_ok and m_ok:
                        sm_mx = float((conn.execute("SELECT MAX(time_created) FROM session_message").fetchone() or [0])[0] or 0)
                        m_mx = float((conn.execute("SELECT MAX(time_created) FROM message").fetchone() or [0])[0] or 0)
                        use_sm = sm_mx >= m_mx
                    else:
                        use_sm = sm_ok
                    msg_table = "session_message" if use_sm else "message"
                    cols = sm_cols if use_sm else m_cols
                    mx_row = conn.execute(f"SELECT MAX(time_created) FROM {msg_table}").fetchone()
                    mx = float(mx_row[0] or 0) if mx_row else 0.0
                    cut_arg = int(cutoff * 1000) if mx > 1e12 else int(cutoff)
                    for stbl in ("session", "session_v2"):
                        if stbl not in tables:
                            continue
                        scols = {r[1] for r in conn.execute(f"PRAGMA table_info({stbl})")}
                        if "id" in scols:
                            sel = ["id", "title" if "title" in scols else "''", "directory" if "directory" in scols else "''",
                                   "parent_id" if "parent_id" in scols else "''"]
                            for sid, stitle, sdir, sparent in conn.execute(f"SELECT {', '.join(sel)} FROM {stbl}"):
                                sinfo[str(sid)] = (str(stitle or ""), str(sdir or ""), str(sparent or ""))
                    has_type = "type" in cols
                    order_col = ", seq ASC" if "seq" in cols else ""
                    sel_cols = "session_id, " + ("type, " if has_type else "'', ") + "time_created, data"
                    for sid, mtype, tc, raw in conn.execute(f"SELECT {sel_cols} FROM {msg_table} WHERE time_created >= ? ORDER BY time_created ASC{order_col}", (cut_arg,)):
                        ts = parse_ts(tc)
                        if ts < cutoff or not raw:
                            continue
                        try:
                            d = json.loads(raw)
                        except Exception:
                            continue
                        if not isinstance(d, dict):
                            continue
                        sid = str(sid)
                        role = str(mtype or d.get("role") or "").strip()
                        mobj = d.get("model")
                        if isinstance(mobj, dict):
                            model = str(d.get("modelID") or mobj.get("modelID") or mobj.get("id") or "").strip()
                        else:
                            model = str(d.get("modelID") or mobj or "").strip()
                        prev = mstate.get(sid) or (0, "", "", False, False)
                        if role == "idle":
                            err = str(d.get("outcome") or "").lower() == "failed" or bool(d.get("error"))
                            mstate[sid] = (ts, role, model or prev[2], err, True)
                            continue
                        if role in ("synthetic", "system", "model-switched", "compaction"):
                            if sid not in mstate or d.get("error"):
                                mstate[sid] = (ts, role, model or prev[2], bool(d.get("error")), not bool(d.get("error")))
                            continue
                        fin = str(d.get("finish") or "")
                        err = bool(d.get("error")) or fin == "error"
                        completed = bool((d.get("time") or {}).get("completed")) or err
                        if role == "assistant" and fin == "tool-calls" and not err:
                            completed = False
                        mstate[sid] = (ts, role, model or prev[2], err, completed)
                        if role == "assistant":
                            tok = d.get("tokens") or {}
                            in_t = int(tok.get("input") or 0)
                            out_t = int(tok.get("output") or 0) + int(tok.get("reasoning") or 0)
                            cache = tok.get("cache") or {}
                            cr_t = int(cache.get("read") or 0)
                            cw_t = int(cache.get("write") or 0)
                            tot = in_t + out_t + cr_t + cw_t
                            if tot > 0:
                                stoks[sid] = stoks.get(sid, 0) + tot
                                add_bucket(fb, hour_utc(ts), model, in_t, out_t, cr_t, cw_t)
                except Exception:
                    conn.close()
                    return
                conn.close()
                slist = []
                for sid, (ts, role, model, err, completed) in mstate.items():
                    if (now - ts) >= 7200:
                        continue
                    stitle, sdir, sparent = sinfo.get(sid, ("", "", ""))
                    if sparent:
                        continue
                    age = now - ts
                    if err:
                        st = "error"
                    elif (role == "user" or not completed) and age < 300:
                        st = "working"
                    else:
                        st = "done"
                    slist.append((ts, sid, st, sdir, model, stoks.get(sid, 0), clean_title(stitle)))
                slist.sort(reverse=True)
                emit_file(p, sig, "opencode", fb, slist[:12])

            _zstd_exe = shutil.which("zstd")
            if not _zstd_exe:
                for _zp in ("/opt/homebrew/bin/zstd", "/usr/local/bin/zstd", "/usr/bin/zstd", "/opt/local/bin/zstd"):
                    if os.path.isfile(_zp) and os.access(_zp, os.X_OK):
                        _zstd_exe = _zp
                        break

            def read_dsh_bytes(p):
                if p.endswith((".zstd", ".zst")):
                    try:
                        from compression import zstd as _pyzstd
                        with open(p, "rb") as f:
                            return _pyzstd.decompress(f.read())
                    except Exception:
                        pass
                    try:
                        import zstandard as _zstd
                        with open(p, "rb") as f:
                            with _zstd.ZstdDecompressor().stream_reader(f) as r:
                                return r.read()
                    except Exception:
                        pass
                    if _zstd_exe:
                        try:
                            res = subprocess.run([_zstd_exe, "-dc", "--", p], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=15)
                            if res.returncode == 0:
                                return res.stdout
                        except Exception:
                            pass
                    return None
                try:
                    with open(p, "rb") as f:
                        return f.read()
                except OSError:
                    return None

            def int_any(d, *keys):
                if not isinstance(d, dict):
                    return 0
                for k in keys:
                    v = d.get(k)
                    if v is not None and not isinstance(v, bool):
                        try:
                            return int(v)
                        except Exception:
                            pass
                return 0

            def dsh_dict(v):
                return v if isinstance(v, dict) else {}

            def dsh_row(rows, key):
                return dsh_dict(rows.get(key)).get("val")

            def dsh_ts(v):
                try:
                    ts = parse_ts(v)
                    # Reject non-finite and out-of-range times before bucketing or emitting sessions.
                    if 0 < ts < 253402300800:
                        return ts
                except (TypeError, ValueError, OverflowError):
                    pass
                return 0.0

            def scan_dsh_jsonl(p, sig):
                raw = read_dsh_bytes(p)
                if raw is None:
                    return False
                sid = os.path.basename(os.path.dirname(p))
                cwd = ""
                title = ""
                cur_model = ""
                last_ts = 0.0
                in_turn = False
                sess_tok = 0
                fb = {}
                for line in raw.splitlines():
                    if not line:
                        continue
                    try:
                        o = json.loads(line.decode("utf-8", "replace"))
                    except Exception:
                        continue
                    if not isinstance(o, dict):
                        continue
                    t = o.get("type") or ""
                    d = dsh_dict(o.get("data"))
                    ts = dsh_ts(o.get("time")) or dsh_ts(o.get("timestamp"))
                    if ts > last_ts:
                        last_ts = ts
                    if t == "session":
                        if o.get("cwd"):
                            cwd = str(o.get("cwd"))
                    elif t == "session/title":
                        if d.get("title"):
                            title = clean_title(d.get("title"))
                    elif t == "request/header":
                        cfg = (d.get("header") or {}).get("config") if isinstance(d.get("header"), dict) else None
                        if isinstance(cfg, dict) and cfg.get("model"):
                            cur_model = str(cfg.get("model")).strip()
                    elif t == "request/context":
                        if d.get("model"):
                            cur_model = str(d.get("model")).strip()
                    elif t == "turn/start":
                        in_turn = True
                    elif t == "turn/end":
                        in_turn = False
                    elif t == "assistant/message":
                        u = d.get("usage")
                        if not isinstance(u, dict):
                            continue
                        in_t = int_any(u, "inputTokens", "uncachedInputTokens", "input_tokens")
                        out_t = int_any(u, "outputTokens", "output_tokens")
                        cr_t = int_any(u, "cacheReadTokens", "cache_read_tokens", "cache_read_input_tokens")
                        cw_t = int_any(u, "cacheWriteTokens", "cache_write_tokens", "cache_creation_tokens", "cache_creation_input_tokens")
                        tot = in_t + out_t + cr_t + cw_t
                        if tot <= 0:
                            continue
                        msg = d.get("message") if isinstance(d.get("message"), dict) else {}
                        src = msg.get("source") if isinstance(msg.get("source"), dict) else {}
                        model = str(src.get("model") or d.get("model") or cur_model or "").strip()
                        if model:
                            cur_model = model
                        sess_tok += tot
                        if ts >= cutoff:
                            add_bucket(fb, hour_utc(ts), model, in_t, out_t, cr_t, cw_t)
                slist = []
                if last_ts > 0 and (now - last_ts) < 7200:
                    st = "working" if (in_turn and (now - last_ts) < 300) else "done"
                    slist.append((last_ts, sid, st, cwd, cur_model, sess_tok, title))
                emit_file(p, sig, "dsh", fb, slist)
                return True

            def scan_dsh_projcache(p, sig):
                try:
                    with open(p, "r", encoding="utf-8", errors="replace") as f:
                        o = json.load(f)
                except Exception:
                    return
                rec = dsh_dict(dsh_dict(o).get("record"))
                rows = dsh_dict(rec.get("rows"))
                tu = dsh_dict(dsh_row(rows, "tokenUsage"))
                totals = dsh_dict(tu.get("totals"))
                in_t = int_any(totals, "uncachedInputTokens", "inputTokens", "input_tokens")
                out_t = int_any(totals, "outputTokens", "output_tokens")
                cr_t = int_any(totals, "cacheReadTokens", "cache_read_tokens", "cache_read_input_tokens")
                cw_t = int_any(totals, "cacheWriteTokens", "cache_write_tokens", "cache_creation_tokens", "cache_creation_input_tokens")
                tot = in_t + out_t + cr_t + cw_t
                if tot <= 0:
                    return
                meta = dsh_dict(dsh_row(rows, "sessionListMetadata"))
                ident = dsh_dict(rec.get("identity"))
                try:
                    mtime = os.stat(p).st_mtime
                except OSError:
                    mtime = 0.0
                ts = dsh_ts(meta.get("lastPromptAt")) or dsh_ts(ident.get("createdAt")) or mtime
                if ts < cutoff:
                    return
                stats = dsh_dict(dsh_row(rows, "sessionStats"))
                steps = int_any(stats, "steps")
                turns = int_any(stats, "turns")
                calls = max(1, steps if steps > 0 else turns)
                ms = dsh_dict(dsh_row(rows, "modelSelection"))
                lu = dsh_dict(ms.get("lastUsed"))
                model = str(lu.get("model") or "").strip()
                fb = {(hour_utc(ts), model): [calls, in_t, out_t, cr_t, cw_t]}
                slist = []
                if (now - ts) < 7200:
                    sid = os.path.splitext(os.path.basename(p))[0]
                    wd = dsh_row(rows, "workingDirectory")
                    cwd = str(wd or ident.get("cwd") or "")
                    tval = dsh_row(rows, "title")
                    tb = dsh_dict(dsh_row(rows, "turnBoundary"))
                    in_turn = tb.get("openTurnStartSeq") is not None
                    st = "working" if (in_turn and (now - ts) < 300) else "done"
                    slist.append((ts, sid, st, cwd, model, tot, clean_title(tval)))
                emit_file(p, sig, "dsh", fb, slist)

            for root in ("antigravity-cli", "antigravity", "antigravity-ide"):
                for p in sorted(glob.glob(os.path.expanduser(f"~/.gemini/{root}/brain/*/.system_generated/logs/transcript.jsonl"))):
                    sig = file_sig(p)
                    if sig is None:
                        continue
                    if cached.get(p) == sig:
                        print(f"K\t{tsv(p)}")
                    else:
                        try:
                            scan_antigravity(p, sig)
                        except Exception:
                            continue

            for p in sorted(glob.glob(os.path.expanduser("~/.claude/projects/*/*.jsonl"))):
                if os.path.basename(p).startswith("agent-"):
                    continue
                sig = file_sig(p)
                if sig is None:
                    continue
                if cached.get(p) == sig:
                    print(f"K\t{tsv(p)}")
                else:
                    try:
                        scan_claude(p, sig)
                    except Exception:
                        continue

            codex_root = os.path.expanduser("~/.codex/sessions")
            if os.path.isdir(codex_root):
                codex_seen = set()
                for back in range(-1, 9):
                    dt = datetime.fromtimestamp(now - back * 86400)
                    for p in sorted(glob.glob(os.path.join(codex_root, dt.strftime("%Y"), dt.strftime("%m"), dt.strftime("%d"), "*.jsonl"))):
                        if p in codex_seen:
                            continue
                        codex_seen.add(p)
                        sig = file_sig(p)
                        if sig is None:
                            continue
                        if cached.get(p) == sig:
                            print(f"K\t{tsv(p)}")
                        else:
                            try:
                                scan_codex(p, sig)
                            except Exception:
                                continue

            oc_candidates = []
            xdg_data = os.environ.get("XDG_DATA_HOME")
            if xdg_data:
                oc_candidates.append(os.path.join(xdg_data, "opencode", "opencode.db"))
            oc_candidates.append(os.path.expanduser("~/.local/share/opencode/opencode.db"))
            oc_candidates.append(os.path.expanduser("~/.opencode/opencode.db"))
            seen_oc = set()
            for oc_db in oc_candidates:
                oc_real = os.path.realpath(oc_db)
                if oc_real in seen_oc or not os.path.isfile(oc_db):
                    continue
                seen_oc.add(oc_real)
                sig = file_sig(oc_db, wal=True)
                if sig is not None:
                    if cached.get(oc_db) == sig:
                        print(f"K\t{tsv(oc_db)}")
                    else:
                        try:
                            scan_opencode(oc_db, sig)
                        except Exception:
                            continue

            dsh_candidates = []
            dsh_env = os.environ.get("DSH_HOME")
            if dsh_env:
                dsh_candidates.append(dsh_env)
            dsh_candidates.append(os.path.expanduser("~/.dsh"))
            seen_dsh = set()
            for dsh_root in dsh_candidates:
                dsh_real = os.path.realpath(dsh_root)
                if dsh_real in seen_dsh or not os.path.isdir(dsh_root):
                    continue
                seen_dsh.add(dsh_real)
                parsed_dsh = set()
                dsh_by_sid = {}
                for p in glob.glob(os.path.join(dsh_root, "sessions", "*", "*", "session*.jsonl*")):
                    if not (p.endswith(".jsonl") or p.endswith(".jsonl.zstd") or p.endswith(".jsonl.zst")):
                        continue
                    sid = os.path.basename(os.path.dirname(p))
                    dsh_by_sid.setdefault(sid, []).append(p)
                for sid, paths in sorted(dsh_by_sid.items()):
                    def _mtime(fp):
                        try:
                            return os.stat(fp).st_mtime
                        except OSError:
                            return 0.0
                    paths.sort(key=lambda fp: (_mtime(fp), os.path.basename(fp)), reverse=True)
                    saw_old = False
                    for p in paths:
                        sig = file_sig(p)
                        if sig is None:
                            saw_old = True
                            continue
                        if cached.get(p) == sig:
                            print(f"K\t{tsv(p)}")
                            parsed_dsh.add(sid)
                            break
                        try:
                            if scan_dsh_jsonl(p, sig):
                                parsed_dsh.add(sid)
                                break
                        except (AttributeError, TypeError, ValueError, OverflowError, RecursionError):
                            # A malformed DSH file must not discard other tools' results.
                            continue
                    if sid not in parsed_dsh and saw_old:
                        parsed_dsh.add(sid)
                for p in sorted(glob.glob(os.path.join(dsh_root, "storages", "session_projcache", "sessions", "*.json"))):
                    sid = os.path.splitext(os.path.basename(p))[0]
                    if sid in parsed_dsh:
                        continue
                    sig = file_sig(p)
                    if sig is None:
                        continue
                    if cached.get(p) == sig:
                        print(f"K\t{tsv(p)}")
                    else:
                        try:
                            scan_dsh_projcache(p, sig)
                        except (AttributeError, TypeError, ValueError, OverflowError, RecursionError):
                            continue
            SI_AGENTS_PY
            fi
            """;
        return "if command -v python3 >/dev/null 2>&1 && { [ -d \"$HOME/.gemini\" ] || [ -d \"$HOME/.claude/projects\" ] || [ -d \"$HOME/.codex/sessions\" ] || [ -f \"${XDG_DATA_HOME:-$HOME/.local/share}/opencode/opencode.db\" ] || [ -f \"$HOME/.local/share/opencode/opencode.db\" ] || [ -f \"$HOME/.opencode/opencode.db\" ] || [ -d \"${DSH_HOME:-$HOME/.dsh}/sessions\" ] || [ -d \"${DSH_HOME:-$HOME/.dsh}/storages/session_projcache/sessions\" ] || [ -d \"$HOME/.dsh/sessions\" ] || [ -d \"$HOME/.dsh/storages/session_projcache/sessions\" ]; }; then\n"
               + envPrefix + "python3 - <<'SI_AGENTS_PY'\n" + pyBody.Replace("\r\n", "\n");
    }

    public static string SacctScript(HostConfig host, IEnumerable<string> jobIDs)
    {
        if (host.Kind == HostKind.Pbs)
        {
            var ids = string.Join(" ", jobIDs.Select(SafeSlurmID).Where(x => x != null).Select(x => ShellQuote(PbsID(x!))));
            if (ids.Length == 0) return Wrap(host, [("sacct", "true")]);
            return Wrap(host, [("sacct", PbsQuery + PbsFunction + $"si_qstat -t {ids} 2>/dev/null | si_pbs a")]);
        }
        var cmd = host.Commands.Sacct.Replace("{jobs}", string.Join(",", jobIDs));
        var s = "";
        if (host.Commands.Preamble.Length > 0) s += host.Commands.Preamble + "\n";
        s += SectionText("sacct", cmd) + "\n";
        return s;
    }

    static string Wrap(HostConfig host, IEnumerable<(string Name, string Body)> sections)
    {
        var sb = new StringBuilder();
        if (host.Commands.Preamble.Length > 0) sb.Append(host.Commands.Preamble).Append('\n');
        foreach (var (name, body) in sections) sb.Append(SectionText(name, body)).Append('\n');
        return sb.ToString();
    }

    /// 只读 log 文件末尾；路径来自远端（scontrol / /proc），在远端 shell 变量里传递，不做本地拼接。
    static string TailVar(string v, int lines) =>
        $"if [ -n \"${v}\" ] && [ -f \"${v}\" ] && [ -r \"${v}\" ]; then printf '{Marker}PATH %s\\n' \"${v}\"; tail -n {lines} \"${v}\" | cut -c1-400; " +
        $"elif [ -n \"${v}\" ]; then printf '{Marker}PATH %s\\n' \"${v}\"; echo '{Marker}UNREADABLE'; fi";

    static readonly Regex SlurmIdRe = new(@"^\d+(_\d+)?$");

    /// Slurm 作业号：123 或数组元素 123_5（只允许数字和下划线，防止注入）。
    public static string? SafeSlurmID(string s) => SlurmIdRe.IsMatch(s) && !s.Contains('\n') ? s : null;

    static string? SafeID(RemoteJob job) =>
        job.Source == JobSource.Slurm ? SafeSlurmID(job.Id) : Text.Int(job.Id)?.ToString();

    /// "123_5" -> "123[5]"（PBS 数组子作业的写法）；普通作业不变。
    public static string PbsID(string id)
    {
        int us = id.IndexOf('_');
        return us < 0 ? id : id[..us] + "[" + id[(us + 1)..] + "]";
    }

    /// 任务详情 + 日志末尾（只在用户打开详情时调用）。
    public static string DetailScript(HostConfig host, RemoteJob job, int logLines = 40)
    {
        if (SafeID(job) is not { } id) return Wrap(host, []);
        if (job.Source == JobSource.Slurm && host.Kind == HostKind.Pbs)
        {
            var q = ShellQuote(PbsID(id));
            var full = "printf '%s\\n' \"$SI_FULL\"";
            // Output_Path / Error_Path 形如 主机名:/路径；作业运行时 PBS 常把输出先放在计算节点的 spool 里，结束后才拷回来。
            return Wrap(host, [
                ("qstat", PbsQuery + $"SI_FULL=$(si_qstat {q}) && " + full),
                ("stdout", PbsFunction + $"SI_P=$({full} | si_pbsval Output_Path); SI_P=${{SI_P#*:}}\n" + TailVar("SI_P", logLines)),
                ("stderr", $"SI_O=$({full} | si_pbsval Output_Path); SI_O=${{SI_O#*:}}\nSI_E=$({full} | si_pbsval Error_Path); SI_E=${{SI_E#*:}}\n[ \"$SI_E\" = \"$SI_O\" ] && SI_E=''\n" + TailVar("SI_E", logLines)),
            ]);
        }
        string scStdOut = $"scontrol show job -o {id} 2>/dev/null | tr ' ' '\\n' | sed -n 's/^StdOut=//p' | head -n 1";
        string scStdErr = $"scontrol show job -o {id} 2>/dev/null | tr ' ' '\\n' | sed -n 's/^StdErr=//p' | head -n 1";
        return job.Source switch
        {
            JobSource.Slurm => Wrap(host, [
                ("scontrol", $"scontrol show job -o {id}"),
                ("sacct", $"sacct -n -X -P -j {id} -o JobID,JobName,Partition,State,ExitCode,Elapsed,Start,End,NodeList,AllocTRES,MaxRSS 2>/dev/null; true"),
                ("stdout", $"SI_P=$({scStdOut})\n" + TailVar("SI_P", logLines)),
                ("stderr", $"SI_O=$({scStdOut})\nSI_E=$({scStdErr})\n[ \"$SI_E\" = \"$SI_O\" ] && SI_E=''\n" + TailVar("SI_E", logLines)),
            ]),
            JobSource.Process => Wrap(host, [
                ("ps", $"ps -o pid=,ppid=,user=,etimes=,pcpu=,pmem=,rss=,stat= -p {id}"),
                ("args", $"tr '\\0' ' ' < /proc/{id}/cmdline; echo"),
                ("cwd", $"readlink /proc/{id}/cwd"),
                ("gpu", $"command -v nvidia-smi >/dev/null 2>&1 && nvidia-smi --query-compute-apps=pid,used_memory --format=csv,noheader,nounits | grep '^{id},'; true"),
                // 进程的标准输出 / 错误如果被重定向到了文件，就能直接读到日志。
                ("stdout", $"SI_P=$(readlink /proc/{id}/fd/1 2>/dev/null); case \"$SI_P\" in /dev/*|socket:*|pipe:*) echo \"{Marker}NOFILE $SI_P\"; SI_P='';; /*) ;; *) echo \"{Marker}NOFILE $SI_P\"; SI_P='';; esac\n" + TailVar("SI_P", logLines)),
                ("stderr", $"SI_O=$(readlink /proc/{id}/fd/1 2>/dev/null); SI_E=$(readlink /proc/{id}/fd/2 2>/dev/null); case \"$SI_E\" in /dev/*) SI_E='';; /*) ;; *) SI_E='';; esac; [ \"$SI_E\" = \"$SI_O\" ] && SI_E=''\n" + TailVar("SI_E", logLines)),
            ]),
            _ => Wrap(host, []),
        };
    }

    /// 失败/超时的作业在确认离开队列后按需拉取末尾几行错误输出（绝不轮询，只在确认失败后调一次）。
    public static string? FailureLogScript(HostConfig host, string jobId, string? dir, int lines = 20)
    {
        var cleanDir = (dir ?? "").Trim();
        var qDir = cleanDir.Length == 0 ? null : ShellQuote(cleanDir);
        var sid = host.Kind is HostKind.Slurm or HostKind.Pbs ? SafeSlurmID(jobId) : null;
        if (sid == null && qDir == null) return null;

        var body = new StringBuilder();
        if (host.Kind == HostKind.Pbs && sid != null)
        {
            var q = ShellQuote(PbsID(sid));
            var full = "printf '%s\\n' \"$SI_FULL\"";
            body.Append(PbsQuery + $"SI_FULL=$(si_qstat {q} 2>/dev/null)\n");
            body.Append(PbsFunction);
            body.Append($"SI_E=$({full} | si_pbsval Error_Path); SI_E=${{SI_E#*:}}\n");
            body.Append($"SI_O=$({full} | si_pbsval Output_Path); SI_O=${{SI_O#*:}}\n");
        }
        else if (host.Kind == HostKind.Slurm && sid != null)
        {
            body.Append($"SI_F=$(scontrol show job -o {sid} 2>/dev/null | tr ' ' '\\n')\n");
            body.Append("SI_E=$(printf '%s\\n' \"$SI_F\" | sed -n 's/^StdErr=//p' | head -n 1)\n");
            body.Append("SI_O=$(printf '%s\\n' \"$SI_F\" | sed -n 's/^StdOut=//p' | head -n 1)\n");
        }
        else
        {
            body.Append("SI_E=''; SI_O=''\n");
        }

        body.Append("""
            SI_P=''
            for SI_C in "$SI_E" "$SI_O"; do
              if [ -n "$SI_C" ] && [ -f "$SI_C" ] && [ -r "$SI_C" ] && grep -q '[^[:space:]]' "$SI_C" 2>/dev/null; then SI_P="$SI_C"; break; fi
            done
            """);
        if (qDir != null)
        {
            var candidates = new List<string>();
            if (host.Kind == HostKind.Slurm && sid != null)
            {
                candidates.Add($"{qDir}/slurm-{sid}.err");
                candidates.Add($"{qDir}/slurm-{sid}.out");
            }
            candidates.Add($"{qDir}/stderr");
            candidates.Add($"{qDir}/log");
            candidates.Add($"{qDir}/nohup.out");
            body.Append($"\nif [ -z \"$SI_P\" ] && [ -d {qDir} ]; then\n");
            body.Append($"  for SI_C in {string.Join(" ", candidates)}; do\n");
            body.Append("    if [ -f \"$SI_C\" ] && [ -r \"$SI_C\" ] && grep -q '[^[:space:]]' \"$SI_C\" 2>/dev/null; then SI_P=\"$SI_C\"; break; fi\n");
            body.Append("  done\n");
            body.Append("  if [ -z \"$SI_P\" ]; then\n");
            body.Append($"    SI_C=$(find {qDir} -maxdepth 1 -type f -mmin -20 \\( -name '*.err' -o -name '*.out' -o -name '*.log' -o -name 'log.*' \\) -size +0c 2>/dev/null | head -n 1)\n");
            body.Append("    if [ -n \"$SI_C\" ] && [ -f \"$SI_C\" ] && [ -r \"$SI_C\" ]; then SI_P=\"$SI_C\"; fi\n");
            body.Append("  fi\n");
            body.Append("fi");
        }
        body.Append($"\nif [ -n \"$SI_P\" ] && [ -f \"$SI_P\" ] && [ -r \"$SI_P\" ]; then tail -n {lines} \"$SI_P\" | cut -c1-400; fi");
        return Wrap(host, [("errlog", body.ToString())]);
    }

    /// 取消前再核对一次（名称一致、属于自己），通过后才执行。
    public static string? CancelScript(HostConfig host, RemoteJob job, double? expectedElapsed, bool force)
    {
        if (SafeID(job) is not { } id) return null;
        const string me = "\"$(id -un)\"";
        switch (job.Source)
        {
            case JobSource.Slurm when host.Kind == HostKind.Pbs:
                var q = ShellQuote(PbsID(id));
                var pname = ShellQuote(job.Name);
                return Wrap(host, [("cancel", PbsFunction + $$"""
                    SI_F=$(qstat -f {{q}} 2>/dev/null)
                    SI_N=$(printf '%s\n' "$SI_F" | si_pbsval Job_Name)
                    SI_W=$(printf '%s\n' "$SI_F" | si_pbsval Job_Owner); SI_W=${SI_W%%@*}
                    SI_S=$(printf '%s\n' "$SI_F" | si_pbsval job_state)
                    if [ -z "$SI_F" ] || [ "$SI_N" != {{pname}} ] || [ "$SI_W" != {{me}} ]; then echo '{{Marker}}ABORT 作业已不在队列中，或不属于你'; exit 3; fi
                    case "$SI_S" in F|X|C) echo '{{Marker}}ABORT 作业已经结束'; exit 3;; esac
                    qdel {{q}} && echo '{{Marker}}DONE'
                    """)]);
            case JobSource.Slurm:
                var name = ShellQuote(job.Name);
                return Wrap(host, [("cancel", $"""
                    SI_N=$(squeue -h -j {id} -u {me} -o '%j' 2>/dev/null | head -n 1)
                    if [ "$SI_N" != {name} ]; then echo '{Marker}ABORT 作业已不在队列中，或不属于你'; exit 3; fi
                    scancel {id} && echo '{Marker}DONE'
                    """)]);
            case JobSource.Process:
                const int tol = 20;
                var check = expectedElapsed is { } e
                    ? $"SI_T=$(ps -o etimes= -p {id} | tr -d ' '); SI_D=$(( SI_T - {(long)e} )); [ ${{SI_D#-}} -le {tol} ] || {{ echo '{Marker}ABORT 进程已变化（PID 可能被复用）'; exit 3; }}"
                    : "";
                return Wrap(host, [("cancel", $"""
                    SI_U=$(ps -o user= -p {id} 2>/dev/null | tr -d ' ')
                    if [ -z "$SI_U" ]; then echo '{Marker}ABORT 进程已经结束'; exit 3; fi
                    if [ "$SI_U" != {me} ]; then echo '{Marker}ABORT 进程不属于你'; exit 3; fi
                    {check}
                    kill -{(force ? "KILL" : "TERM")} {id} && echo '{Marker}DONE'
                    """)]);
            default:
                return null;
        }
    }

    /// 最近 24 小时的作业（需要集群开启 accounting；不支持时返回非 0）。
    public static string HistoryScript(HostConfig host) =>
        // WorkDir 列是后来才有的，老版本 sacct 不认识这一列时去掉它再查一次
        Wrap(host, [("history", """sacct -n -X -P -S now-24hours -u "$(id -un)" -o JobID,JobName,State,Elapsed,End,ExitCode,WorkDir 2>/dev/null || sacct -n -X -P -S now-24hours -u "$(id -un)" -o JobID,JobName,State,Elapsed,End,ExitCode""")]);

    /// PBS 的队列列表（设置页填单价用）。
    public static string PbsQueuesScript(HostConfig host) => Wrap(host, [("queues", "qstat -Q")]);

    /// 高负载进程（给用户挑选要监听的 PID）。
    public static string TopProcessesScript(HostConfig host) => Wrap(host, [
        ("procs", """ps -u "$(id -un)" -o pid=,etimes=,pcpu=,rss=,args= --sort=-pcpu | head -n 40"""),
        ("gpuapps", $"command -v nvidia-smi >/dev/null 2>&1 && {host.Commands.GpuApps}; true"),
    ]);

    /// 用于"自动检测类型"。
    public const string DetectScript = """
        for c in squeue sbatch sinfo qstat qsub qselect nvidia-smi; do
          if command -v "$c" >/dev/null 2>&1; then echo "$c=yes"; else echo "$c=no"; fi
        done
        if pgrep -x slurmd >/dev/null 2>&1; then echo "slurmd=yes"; else echo "slurmd=no"; fi
        uname -sr
        """;

    /// 每个任务的工作目录（写进历史记录，也用于目录过滤）：作业用调度系统记录的工作目录，进程用当前目录。输出 `id|目录`，另有一行 `@@SI:HOME 家目录`。
    /// 用的是前面的段留下的 `SI_JW` / `SI_PQ` / `SI_PT`（见 Build）；自定义了 squeue 命令时单独查一次工作目录。
    public static string WorkdirScript(HostConfig host)
    {
        const string me = "\"$(id -un)\"";
        var s = $"printf '{Marker}HOME %s\\n' \"$HOME\"\n";
        if (host.Kind == HostKind.Slurm)
        {
            if (host.Commands.Squeue != CommandSet.Defaults.Squeue) s += $"SI_JW=$(squeue -u {me} -h -o '%i|%T|%Z' 2>/dev/null)\n";
            s += """printf '%s\n' "$SI_JW" | sed -n 's/^\([^|]*\)|[^|]*|/\1|/p'""" + "\n";
        }
        else if (host.Kind == HostKind.Pbs) s += """printf '%s\n' "$SI_PQ" | si_pbs d""" + "\n";
        if (host.Kind == HostKind.Direct || host.SlurmAlsoProcesses)
            s += """printf '%s\n' "$SI_PT" | sed -n 's/^\([0-9]*\)|[^|]*|\(..*\)$/\1|\2/p'""" + "\n";
        return s + "true";
    }

    /// 自己的进程只遍历一遍：`SI_PT` 每行 `PID|所属作业号|当前目录`（说明见 Swift 版 processScan）。
    public static string ProcessScan(HostConfig host)
    {
        const string me = "\"$(id -un)\"";
        bool lists = host.Kind == HostKind.Direct || host.SlurmAlsoProcesses;
        var body = (host.Kind.IsScheduler(), lists) switch
        {
            (true, true) => "j=$(si_jobid $p); d=$(readlink /proc/$p/cwd 2>/dev/null)",
            (true, false) => "j=$(si_jobid $p); [ -n \"$j\" ] || continue; d=$(readlink /proc/$p/cwd 2>/dev/null)",
            _ => "j=; d=$(readlink /proc/$p/cwd 2>/dev/null) || continue",
        };
        var scan = $"SI_PT=$(for p in $(pgrep -u {me}); do {body}; printf '%s|%s|%s\\n' \"$p\" \"$j\" \"$d\"; done 2>/dev/null)";
        // 调度器主机在不列出直连进程时，SI_PT 仅用于补充运行中作业的工作目录；当前无作业时直接跳过 /proc 遍历。
        if (!lists)
        {
            if (host.Kind == HostKind.Slurm && host.Commands.Squeue == CommandSet.Defaults.Squeue)
                return $"if [ -n \"$SI_JW\" ]; then {scan}; else SI_PT=\"\"; fi\n";
            if (host.Kind == HostKind.Pbs)
                return $"if [ -n \"$SI_PQ\" ]; then {scan}; else SI_PT=\"\"; fi\n";
        }
        return scan + "\n";
    }

    /// PBS（PBS Pro / OpenPBS / Torque）：把 `qstat -f` 的全文转换成和 squeue / sacct 一样的行（说明见 Swift 版 RemoteScript.pbsFunction）。
    /// 文本和 Swift 版逐字一致。
    public const string PbsFunction = """
        si_pbs() { awk -v mode="$1" '
        function clear() { id = ""; k = ""; delete v }
        function out(   jid, arr, task, st, ex, S, name, n, r, h, nh, parts, i, x, seen, wd, c, g, tc, tg, m, p, q, tr) {
          if (id == "") return
          jid = id; sub(/\..*$/, "", jid)
          if (jid ~ /\[\]$/) { clear(); return }
          arr = jid; task = "N/A"
          if (match(jid, /\[[0-9]+\]$/)) { task = substr(jid, RSTART + 1, RLENGTH - 2); arr = substr(jid, 1, RSTART - 1); jid = arr "_" task }
          st = v["job_state"]; ex = v["Exit_status"]; if (ex == "") ex = v["exit_status"]
          if (st == "R" || st == "B") S = "RUNNING"
          else if (st == "E") S = "COMPLETING"
          else if (st == "S" || st == "U") S = "SUSPENDED"
          else if (st == "F" || st == "X" || st == "C") {
            if (ex == "") S = (v["stime"] == "" && v["start_time"] == "" && v["resources_used.walltime"] == "") ? "CANCELLED" : "COMPLETED"
            else if (ex + 0 == 0) S = "COMPLETED"
            else if (ex + 0 == -29 || ex + 0 == -11) S = "TIMEOUT"
            else if (ex + 0 >= 256) S = "CANCELLED"
            else S = "FAILED"
          } else S = "PENDING"
          name = v["Job_Name"]; gsub(/\|/, "/", name)
          n = v["Resource_List.nodect"]; if (n == "") { n = v["Resource_List.nodes"]; sub(/[^0-9].*$/, "", n) }; if (n == "") n = 1
          if (S == "PENDING") {
            r = v["comment"]; gsub(/\|/, "/", r)
            if (st == "H") r = "JobHeldUser" (r == "" ? "" : ": " r)
            else if (st == "W") r = "BeginTime"
            else if (r == "") r = "Priority"
            r = "(" r ")"
          } else {
            h = v["exec_host"]; r = ""; nh = split(h, parts, "+")
            for (i = 1; i <= nh; i++) { x = parts[i]; sub(/\/.*$/, "", x); if (x != "" && !(x in seen)) { seen[x] = 1; r = r (r == "" ? "" : ",") x } }
          }
          c = v["Resource_List.ncpus"]; g = v["Resource_List.ngpus"]
          if (c == "" || g == "") {
            nh = split(v["Resource_List.nodes"], parts, "+"); tc = 0; tg = 0
            for (i = 1; i <= nh; i++) {
              x = parts[i]; m = (x ~ /^[0-9]+(:|$)/) ? x + 0 : 1; p = 1; q = 0
              if (match(x, /ppn=[0-9]+/)) p = substr(x, RSTART + 4, RLENGTH - 4) + 0
              if (match(x, /gpus=[0-9]+/)) q = substr(x, RSTART + 5, RLENGTH - 5) + 0
              tc += m * p; tg += m * q
            }
            if (c == "" && nh > 0) c = tc
            if (g == "" && nh > 0) g = tg
          }
          tr = (c == "" ? "" : "cpu=" c ",") "node=" n (g == "" ? "" : ",gres/gpu=" g)
          wd = v["Variable_List"]
          if (match(wd, /PBS_O_WORKDIR=[^,]*/)) wd = substr(wd, RSTART + 14, RLENGTH - 14); else wd = ""
          if (mode == "q") { if (st != "F" && st != "X" && st != "C") print jid "|" name "|" S "|" v["resources_used.walltime"] "|" v["Resource_List.walltime"] "|" n "|" r "|" v["queue"] "|" arr "|" task }
          else if (mode == "a") print jid "|" name "|" S "|" v["resources_used.walltime"] "|" (ex == "" ? "" : ex ":0") "|" tr
          else if (mode == "t") { if (S == "RUNNING" || S == "COMPLETING") print jid "|" tr }
          else if (mode == "w") { if (S == "RUNNING" && wd != "") print jid "|" wd }
          else if (mode == "d") { if (wd != "") print jid "|" wd }
          clear()
        }
        /^Job Id: / { out(); id = substr($0, 9); gsub(/[ \t\r]/, "", id); next }
        /^\t/ { if (k != "") { t = $0; sub(/^\t+/, "", t); sub(/\r$/, "", t); v[k] = v[k] t }; next }
        /^ +[A-Za-z_][A-Za-z0-9_.]* = / { t = $0; sub(/^ +/, "", t); sub(/\r$/, "", t); i = index(t, " = "); k = substr(t, 1, i - 1); v[k] = substr(t, i + 3); next }
        { k = "" }
        END { out() }'; }
        si_pbsval() { awk -v key="$1" '/^\t/ { if (on) { t = $0; sub(/^\t+/, "", t); val = val t }; next } { on = 0 } $0 ~ ("^ +" key " = ") { on = 1; val = substr($0, index($0, " = ") + 3) } END { print val }'; }

        """;

    // PBS Pro / OpenPBS 用 -x 查历史，Torque 的 -x 可能成功返回 XML。多作业查询即使报错也可能有有效记录。
    private const string PbsQuery = """
        si_qstat() {
            local result
            result=$(qstat -x -f "$@" 2>/dev/null) || :
            if grep -q '^Job Id: ' <<< "$result"; then
                printf '%s\n' "$result"
            else
                qstat -f "$@"
            fi
        }

        """;

    public sealed class Section
    {
        public List<string> Lines = [];
        public int? ExitCode;
        public bool NotAvailable => Lines.Count > 0 && Lines[0] == Marker + "NA";
        public string Text => string.Join("\n", Lines);
    }

    public sealed class Parsed
    {
        public Dictionary<string, Section> Sections = [];
        public bool SawBegin;
        public bool SawEnd;
        public Section? Get(string name) => Sections.GetValueOrDefault(name);
    }

    public static Parsed Parse(string output)
    {
        var parsed = new Parsed();
        string? current = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.EndsWith('\r') ? raw[..^1] : raw;
            if (line.StartsWith(Marker, StringComparison.Ordinal))
            {
                var rest = line[Marker.Length..];
                if (rest == "BEGIN") { parsed.SawBegin = true; continue; }
                if (rest == "END") { parsed.SawEnd = true; current = null; continue; }
                if (rest.StartsWith("SEC ", StringComparison.Ordinal))
                {
                    var name = rest[4..];
                    parsed.Sections[name] = new Section();
                    current = name;
                    continue;
                }
                if (rest.StartsWith("RC ", StringComparison.Ordinal) && current != null)
                {
                    parsed.Sections[current].ExitCode = Text.Int(rest[3..]);
                    current = null;
                    continue;
                }
            }
            // BEGIN 之前的内容（如 .bashrc 的输出）直接忽略。
            if (current != null) parsed.Sections[current].Lines.Add(line);
        }
        return parsed;
    }
}
