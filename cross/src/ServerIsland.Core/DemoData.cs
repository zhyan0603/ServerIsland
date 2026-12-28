using System.Globalization;
using System.Text.Json.Nodes;
using static ServerIsland.Core.Lang;

namespace ServerIsland.Core;

/// `--demo` 模式和预览图用的假数据，不会连接任何服务器。与 Swift 版 DemoData.swift 一致。
/// 注意：这里的用户名、路径、主机名都是虚构的（用户名 demo），不要写进真实环境的信息。
public static class DemoData
{
    public static AppSettings Settings()
    {
        var s = new AppSettings { AgentIslandEnabled = true };
        var a = new HostConfig("hpc-login", L("HPC 集群", "HPC Cluster"), HostKind.Slurm)
        {
            Auth = AuthMode.Interactive,
            ReadRemoteAgents = true,
            Prices = [new PartitionPrice("", PriceUnit.Cpu, 0.03),
                      new PartitionPrice("cpu", PriceUnit.Cpu, 0.04, L("64 节点 · 共 4096 核", "64 nodes · 4096 cores")),
                      new PartitionPrice("gpu-v100", PriceUnit.Gpu, 2.5, L("16 节点 · V100 共 64 张GPU", "16 nodes · V100 64 GPUs"))],
        };
        var b = new HostConfig("gpu-box", L("4090 工作站", "4090 Workstation"), HostKind.Direct);
        s.Hosts = [a, b];
        return s;
    }

    /// 费用页的演示账本：本月和上月在 HPC 集群上结束的作业（虚构）。
    public static List<CostEntry> CostEntries(Guid host, DateTime? at = null)
    {
        var now = at ?? DateTime.Now;
        var monthStart = new DateTime(now.Year, now.Month, 1);
        var today = now.Day;
        var list = new List<CostEntry>();
        // (名称, 分区, 计价, 资源量, 小时, 单价, 几天前)
        (string, string, PriceUnit, double, double, double, int)[] rows =
        [
            ("aimd_LGPS_1200K", "cpu", PriceUnit.Cpu, 128, 48, 0.04, 1),
            ("relax_Li3PS4_pbe", "cpu", PriceUnit.Cpu, 64, 2.1, 0.04, 0),
            ("phonon_LiCoO2_222", "cpu", PriceUnit.Cpu, 64, 0.7, 0.04, 0),
            ("nep_train_LiF", "gpu-v100", PriceUnit.Gpu, 4, 24, 2.5, 3),
            ("gpumd_kappa_250K", "gpu-v100", PriceUnit.Gpu, 1, 11.5, 2.5, 2),
            ("scf_LiCoO2_kmesh", "cpu", PriceUnit.Cpu, 32, 0.9, 0.04, 4),
            ("neb_Li_vacancy", "cpu", PriceUnit.Cpu, 128, 6, 0.04, 6),
            ("gpumd_kappa_300K_old", "gpu-v100", PriceUnit.Gpu, 1, 9, 2.5, 8),
            ("md_HEA_npt", "gpu-v100", PriceUnit.Gpu, 2, 14, 2.5, 11),
            ("relax_LiCoO2_pbe", "cpu", PriceUnit.Cpu, 64, 5, 0.04, 13),
        ];
        for (int i = 0; i < rows.Length; i++)
        {
            var r = rows[i];
            if (r.Item7 >= today) continue;
            var end = now.Date.AddDays(-r.Item7).AddSeconds(3600 + i * 600);
            if (end > now.AddMinutes(-10)) end = now.AddMinutes(-10);
            list.Add(new CostEntry { Host = host, Id = $"88119{10 + i}", Name = r.Item1, Partition = r.Item2, Unit = r.Item3, Amount = r.Item4,
                                     Seconds = r.Item5 * 3600, Price = r.Item6, EndedAt = end });
        }
        // 数组的 14 个元素
        for (int k = 0; k < 14 && today > 1; k++)
            list.Add(new CostEntry { Host = host, Id = $"8812300_{k}", ArrayBase = "8812300", Name = "eos_scan", Partition = "cpu", Unit = PriceUnit.Cpu,
                                     Amount = 32, Seconds = 2400, Price = 0.04, EndedAt = now.Date.AddSeconds(1800 + k * 300) });
        // 上月
        for (int k = 0; k < 8; k++)
            list.Add(new CostEntry { Host = host, Id = $"8800{100 + k}", Name = $"train_run_{k}", Partition = "gpu-v100", Unit = PriceUnit.Gpu,
                                     Amount = 2, Seconds = 20 * 3600, Price = 2.5, EndedAt = monthStart.AddDays(-(k + 1) * 3) });
        return list;
    }

    public static readonly HashSet<string> Aliases = ["hpc-login", "gpu-box"];
    public static bool IsDemoHost(HostConfig h) => Aliases.Contains(h.Alias);

    /// 演示用的工作目录前缀。
    public static IReadOnlyList<AgentSession> AgentSessions =>
    [
        new("codex", "build", Home + "/ServerIsland", L("验证刘海布局", "Verify island layout"), AgentState.Working, "", DateTime.Now)
        {
            Model = "gpt-5.4", Tokens = 284_000,
            Plan = new AgentPlan([
                new(L("构建应用", "Build app"), "completed"),
                new(L("渲染中英文预览", "Render Chinese and English previews"), "in_progress"),
                new(L("检查收起状态", "Check collapsed state"), "pending"),
            ]),
        },
        new("claude", "phonon", Home + "/LiCoO2", L("验证声子谱", "Validate phonon spectrum"), AgentState.Attention,
            L("等待确认运行结构优化脚本", "Approve running the relaxation script"), DateTime.Now.AddMinutes(-3))
        { Model = "claude-sonnet-4-6", Tokens = 192_000 },
        new("opencode", "nep", Home + "/nep-training", L("训练 NEP 势函数", "Train NEP potential"), AgentState.Done,
            L("已保存训练结果", "Training results saved"), DateTime.Now.AddMinutes(-12))
        { Model = "gemini-3-flash", Tokens = 96_000 },
    ];

    public static RemoteAgentData DemoRemoteAgents()
    {
        var now = DateTime.UtcNow;
        var localNow = DateTime.Now;
        static string HourKey(DateTime t, int daysAgo) => t.AddDays(-daysAgo).ToString("yyyy-MM-dd'T'HH", CultureInfo.InvariantCulture);
        return new RemoteAgentData
        {
            Buckets =
            [
                new("claude", HourKey(now, 0), "claude-sonnet-4-6", 31, 165_000, 68_000, 1_540_000, 120_000),
                new("claude", HourKey(now, 1), "claude-sonnet-4-6", 24, 120_000, 48_000, 1_080_000, 85_000),
                new("antigravity", HourKey(now, 0), "gemini-3-flash", 18, 90_000, 32_000, 640_000),
                new("codex", HourKey(now, 2), "gpt-5.4", 22, 140_000, 54_000, 920_000),
                new("antigravity", HourKey(now, 4), "gemini-3-flash", 15, 75_000, 28_000, 540_000),
            ],
            Sessions =
            [
                new("demo-claude-1", "claude", "working", localNow.AddSeconds(-45), Home + "/Li3PS4/aimd-analysis",
                    "claude-sonnet-4-6", 382_000, L("分析 AIMD 轨迹与离子电导率", "Analyze AIMD trajectory and conductivity")),
                new("demo-codex-2", "codex", "done", localNow.AddMinutes(-15), Home + "/nep-train",
                    "gpt-5.4", 194_000, L("整理 DFT 训练集与剔除离群点", "Curate DFT dataset and filter outliers")),
            ],
        };
    }

    public static JsonObject AgentUsage => BuildDemoAgentUsage();

    static JsonObject BuildDemoAgentUsage()
    {
        static JsonObject Mod(string name, long tokens, int calls, double cost, int cache, int ttft, int tps,
                              long[] mix, long[] days, long[] hours, int err = 0)
        {
            var o = new JsonObject
            {
                ["model"] = name, ["tokens"] = tokens, ["calls"] = calls, ["cost"] = cost,
                ["cache"] = cache, ["ttft"] = ttft, ["tps"] = tps,
                ["mix"] = new JsonArray(mix.Select(x => (JsonNode)x).ToArray()),
                ["days"] = new JsonArray(days.Select(x => (JsonNode)x).ToArray()),
                ["hours"] = new JsonArray(hours.Select(x => (JsonNode)x).ToArray()),
            };
            if (err > 0) o["err"] = err;
            return o;
        }
        long[] hGPT = [0, 0, 0, 0, 0, 0, 0, 0, 120_000, 420_000, 780_000, 620_000, 260_000, 540_000, 880_000, 790_000, 510_000, 280_000, 100_000, 0, 0, 0, 0, 0];
        long[] hClaude = [0, 0, 0, 0, 0, 0, 0, 0, 60_000, 180_000, 320_000, 260_000, 180_000, 220_000, 400_000, 360_000, 310_000, 230_000, 80_000, 0, 0, 0, 0, 0];
        long[] hFlash = [0, 0, 0, 0, 0, 0, 0, 0, 0, 20_000, 50_000, 60_000, 40_000, 60_000, 100_000, 90_000, 70_000, 10_000, 0, 0, 0, 0, 0, 0];
        long[] hMini = [0, 0, 0, 0, 0, 0, 0, 0, 0, 10_000, 20_000, 10_000, 0, 10_000, 20_000, 10_000, 0, 0, 0, 0, 0, 0, 0, 0];
        long[] dGPT = [1_200_000, 3_050_000, 2_550_000, 4_400_000, 3_500_000, 2_000_000, 5_200_000];
        long[] dClaude = [900_000, 1_600_000, 1_400_000, 2_800_000, 1_800_000, 1_000_000, 2_600_000];
        long[] dFlash = [200_000, 400_000, 400_000, 600_000, 600_000, 400_000, 500_000];
        long[] dMini = [0, 50_000, 50_000, 100_000, 100_000, 100_000, 100_000];
        long resetAt = DateTimeOffset.UtcNow.AddSeconds(5400).ToUnixTimeSeconds();
        return new JsonObject
        {
            ["hasCost"] = true,
            ["today"] = new JsonObject { ["tokens"] = 8_400_000L, ["calls"] = 136, ["err"] = 2, ["cost"] = 4.72, ["cache"] = 788, ["ttft"] = 420 },
            ["week"] = new JsonObject
            {
                ["tokens"] = 37_600_000L, ["calls"] = 592, ["err"] = 5, ["cost"] = 21.15, ["cache"] = 764, ["ttft"] = 450, ["tps"] = 89,
                ["mix"] = new JsonArray(7_100_000L, 1_850_000L, 27_700_000L, 950_000L),
                ["models"] = new JsonArray(
                    Mod("gpt-5.4", 21_900_000, 309, 11.75, 804, 405, 98, [3_660_000, 1_060_000, 16_700_000, 480_000], dGPT, hGPT, err: 2),
                    Mod("claude-sonnet-4-6", 12_100_000, 195, 7.65, 745, 510, 80, [2_500_000, 560_000, 8_640_000, 400_000], dClaude, hClaude, err: 2),
                    Mod("gemini-3-flash", 3_100_000, 73, 1.40, 665, 370, 88, [800_000, 190_000, 2_060_000, 50_000], dFlash, hFlash, err: 1),
                    Mod("o4-mini", 500_000, 15, 0.35, 638, 290, 132, [140_000, 40_000, 300_000, 20_000], dMini, hMini)),
            },
            ["month"] = new JsonObject
            {
                ["tokens"] = 142_000_000L, ["calls"] = 2180, ["err"] = 18, ["cost"] = 79.40, ["cache"] = 752, ["ttft"] = 465, ["tps"] = 86,
                ["mix"] = new JsonArray(27_000_000L, 7_200_000L, 104_200_000L, 3_600_000L),
                ["models"] = new JsonArray(
                    Mod("gpt-5.4", 79_500_000, 1140, 42.90, 792, 425, 94, [13_600_000, 3_950_000, 60_250_000, 1_700_000], dGPT, hGPT, err: 7),
                    Mod("claude-sonnet-4-6", 46_500_000, 730, 29.50, 732, 520, 78, [9_600_000, 2_200_000, 33_100_000, 1_600_000], dClaude, hClaude, err: 7),
                    Mod("gemini-3-flash", 13_500_000, 260, 5.70, 650, 385, 85, [3_200_000, 900_000, 9_200_000, 200_000], dFlash, hFlash, err: 3),
                    Mod("o4-mini", 2_500_000, 50, 1.30, 615, 300, 128, [600_000, 150_000, 1_650_000, 100_000], dMini, hMini, err: 1)),
            },
            ["hours"] = new JsonArray(0L, 0L, 0L, 0L, 0L, 0L, 0L, 0L, 180_000L, 620_000L, 1_150_000L, 940_000L, 480_000L, 820_000L, 1_380_000L, 1_240_000L, 890_000L, 520_000L, 180_000L, 0L, 0L, 0L, 0L, 0L),
            ["days"] = new JsonArray(2_300_000L, 5_100_000L, 4_400_000L, 7_900_000L, 6_000_000L, 3_500_000L, 8_400_000L),
            ["dashboard"] = new JsonObject
            {
                ["mix"] = new JsonArray(1_500_000L, 400_000L, 6_300_000L, 200_000L),
                ["tps"] = 94,
                ["models"] = new JsonArray(
                    Mod("gpt-5.4", 5_220_000, 74, 2.78, 817, 392, 102, [825_000, 240_000, 4_060_000, 95_000], dGPT, hGPT, err: 1),
                    Mod("claude-sonnet-4-6", 2_600_000, 43, 1.62, 764, 480, 84, [520_000, 120_000, 1_860_000, 100_000], dClaude, hClaude, err: 1),
                    Mod("gemini-3-flash", 500_000, 16, 0.25, 680, 350, 91, [130_000, 30_000, 340_000, 0], dFlash, hFlash),
                    Mod("o4-mini", 80_000, 3, 0.07, 571, 270, 138, [25_000, 10_000, 40_000, 5_000], dMini, hMini)),
            },
            ["tools"] = new JsonArray(
                new JsonObject
                {
                    ["app"] = "codex",
                    ["today"] = new JsonObject
                    {
                        ["calls"] = 77, ["err"] = 1, ["tokens"] = 5_300_000L, ["cost"] = 2.85, ["cache"] = 812, ["ttft"] = 390, ["tps"] = 102,
                        ["mix"] = new JsonArray(850_000L, 250_000L, 4_100_000L, 100_000L),
                    },
                    ["week"] = new JsonObject
                    {
                        ["calls"] = 324, ["err"] = 2, ["tokens"] = 22_400_000L, ["cost"] = 12.10, ["cache"] = 798, ["ttft"] = 410, ["tps"] = 98,
                        ["mix"] = new JsonArray(3_800_000L, 1_100_000L, 17_000_000L, 500_000L),
                        ["models"] = new JsonArray(
                            Mod("gpt-5.4", 21_900_000, 309, 11.75, 804, 405, 98, [3_660_000, 1_060_000, 16_700_000, 480_000], dGPT, hGPT, err: 2),
                            Mod("o4-mini", 500_000, 15, 0.35, 638, 290, 132, [140_000, 40_000, 300_000, 20_000], dMini, hMini)),
                    },
                    ["month"] = new JsonObject
                    {
                        ["calls"] = 1190, ["err"] = 8, ["tokens"] = 82_000_000L, ["cost"] = 44.20, ["cache"] = 785, ["ttft"] = 430, ["tps"] = 94,
                        ["mix"] = new JsonArray(14_200_000L, 4_100_000L, 61_900_000L, 1_800_000L),
                        ["models"] = new JsonArray(
                            Mod("gpt-5.4", 79_500_000, 1140, 42.90, 792, 425, 94, [13_600_000, 3_950_000, 60_250_000, 1_700_000], dGPT, hGPT, err: 7),
                            Mod("o4-mini", 2_500_000, 50, 1.30, 615, 300, 128, [600_000, 150_000, 1_650_000, 100_000], dMini, hMini, err: 1)),
                    },
                    ["hours"] = new JsonArray(0L, 0L, 0L, 0L, 0L, 0L, 0L, 0L, 120_000L, 420_000L, 780_000L, 620_000L, 260_000L, 540_000L, 880_000L, 790_000L, 510_000L, 280_000L, 100_000L, 0L, 0L, 0L, 0L, 0L),
                    ["days"] = new JsonArray(1_200_000L, 3_100_000L, 2_600_000L, 4_500_000L, 3_600_000L, 2_100_000L, 5_300_000L),
                    ["models"] = new JsonArray(
                        Mod("gpt-5.4", 5_220_000, 74, 2.78, 817, 392, 102, [825_000, 240_000, 4_060_000, 95_000], dGPT, hGPT, err: 1),
                        Mod("o4-mini", 80_000, 3, 0.07, 571, 270, 138, [25_000, 10_000, 40_000, 5_000], dMini, hMini)),
                },
                new JsonObject
                {
                    ["app"] = "claude",
                    ["today"] = new JsonObject
                    {
                        ["calls"] = 43, ["err"] = 1, ["tokens"] = 2_600_000L, ["cost"] = 1.62, ["cache"] = 764, ["ttft"] = 480, ["tps"] = 84,
                        ["mix"] = new JsonArray(520_000L, 120_000L, 1_860_000L, 100_000L),
                    },
                    ["week"] = new JsonObject
                    {
                        ["calls"] = 195, ["err"] = 2, ["tokens"] = 12_100_000L, ["cost"] = 7.65, ["cache"] = 745, ["ttft"] = 510, ["tps"] = 80,
                        ["mix"] = new JsonArray(2_500_000L, 560_000L, 8_640_000L, 400_000L),
                        ["models"] = new JsonArray(Mod("claude-sonnet-4-6", 12_100_000, 195, 7.65, 745, 510, 80, [2_500_000, 560_000, 8_640_000, 400_000], dClaude, hClaude, err: 2)),
                    },
                    ["month"] = new JsonObject
                    {
                        ["calls"] = 730, ["err"] = 7, ["tokens"] = 46_500_000L, ["cost"] = 29.50, ["cache"] = 732, ["ttft"] = 520, ["tps"] = 78,
                        ["mix"] = new JsonArray(9_600_000L, 2_200_000L, 33_100_000L, 1_600_000L),
                        ["models"] = new JsonArray(Mod("claude-sonnet-4-6", 46_500_000, 730, 29.50, 732, 520, 78, [9_600_000, 2_200_000, 33_100_000, 1_600_000], dClaude, hClaude, err: 7)),
                    },
                    ["hours"] = new JsonArray(hClaude.Select(x => (JsonNode)x).ToArray()),
                    ["days"] = new JsonArray(dClaude.Select(x => (JsonNode)x).ToArray()),
                    ["models"] = new JsonArray(Mod("claude-sonnet-4-6", 2_600_000, 43, 1.62, 764, 480, 84, [520_000, 120_000, 1_860_000, 100_000], dClaude, hClaude, err: 1)),
                    ["window"] = new JsonObject { ["tokens"] = 1_420_000L, ["reset"] = resetAt },
                },
                new JsonObject
                {
                    ["app"] = "opencode",
                    ["today"] = new JsonObject
                    {
                        ["calls"] = 16, ["err"] = 0, ["tokens"] = 500_000L, ["cost"] = 0.25, ["cache"] = 680, ["ttft"] = 350, ["tps"] = 91,
                        ["mix"] = new JsonArray(130_000L, 30_000L, 340_000L, 0L),
                    },
                    ["week"] = new JsonObject
                    {
                        ["calls"] = 73, ["err"] = 1, ["tokens"] = 3_100_000L, ["cost"] = 1.40, ["cache"] = 665, ["ttft"] = 370, ["tps"] = 88,
                        ["mix"] = new JsonArray(800_000L, 190_000L, 2_060_000L, 50_000L),
                        ["models"] = new JsonArray(Mod("gemini-3-flash", 3_100_000, 73, 1.40, 665, 370, 88, [800_000, 190_000, 2_060_000, 50_000], dFlash, hFlash, err: 1)),
                    },
                    ["month"] = new JsonObject
                    {
                        ["calls"] = 260, ["err"] = 3, ["tokens"] = 13_500_000L, ["cost"] = 5.70, ["cache"] = 650, ["ttft"] = 385, ["tps"] = 85,
                        ["mix"] = new JsonArray(3_200_000L, 900_000L, 9_200_000L, 200_000L),
                        ["models"] = new JsonArray(Mod("gemini-3-flash", 13_500_000, 260, 5.70, 650, 385, 85, [3_200_000, 900_000, 9_200_000, 200_000], dFlash, hFlash, err: 3)),
                    },
                    ["hours"] = new JsonArray(hFlash.Select(x => (JsonNode)x).ToArray()),
                    ["days"] = new JsonArray(dFlash.Select(x => (JsonNode)x).ToArray()),
                    ["models"] = new JsonArray(Mod("gemini-3-flash", 500_000, 16, 0.25, 680, 350, 91, [130_000, 30_000, 340_000, 0], dFlash, hFlash)),
                }),
        };
    }

    public const string Home = "/home/demo/projects";

    public static HostSnapshot Snapshot(HostConfig host, int tick)
    {
        var s = new HostSnapshot { Health = HostHealth.Ok, LastUpdate = DateTime.Now, Latency = 0.08 + tick % 5 * 0.01 };
        double t = tick;
        double Wave(double phase) => (Math.Sin(t / 3 + phase) + 1) / 2;

        RemoteJob AppJob(string id, string name, JobSource source, AppProgress app) => new(id, name, JobState.Running, source)
        {
            App = app, Progress = app.Fraction, Eta = app.Eta, Message = app.Title + " · " + app.Summary,
        };

        if (host.Kind == HostKind.Slurm)
        {
            if (host.ReadRemoteAgents) s.RemoteAgents = DemoRemoteAgents();
            s.Metrics = new HostMetrics { CpuPercent = 18 + Wave(0) * 12, Load1 = 6.2, Cores = 64, MemoryUsed = 92e9 + Wave(1) * 8e9, MemoryTotal = 256e9 };

            // VASP 从头算分子动力学：NSW 已知，显示百分比
            var aimd = new AppProgress(AppKind.Vasp, Home + "/Li3PS4/aimd-900K")
            { Vasp = VaspMode.Md, Current = 1_240 + t, Total = 5_000, HasTarget = true, Rate = 0.034, UpdatedAt = DateTime.Now, EndMarker = false };
            var md = AppJob("8812044", "aimd_Li3PS4_900K", JobSource.Slurm, aimd);
            md.Elapsed = 36_420 + t * 2; md.Limit = 48 * 3600; md.Detail = "cn[012-013] · cpu";
            md.Partition = "cpu"; md.Nodes = 2; md.Alloc = new JobAlloc(128, 0, 2);

            // VASP 结构优化：不知道总步数，只显示离子步
            var relaxApp = new AppProgress(AppKind.Vasp, Home + "/LiCoO2/relax-hse")
            { Vasp = VaspMode.Relax, Current = 17, HasTarget = false, UpdatedAt = DateTime.Now, EndMarker = false };
            var relax = AppJob("8812101", "relax_LiCoO2_hse", JobSource.Slurm, relaxApp);
            relax.Elapsed = 11_530 + t * 2; relax.Limit = 24 * 3600; relax.Detail = "cn027 · cpu";
            relax.Partition = "cpu"; relax.Nodes = 1; relax.Alloc = new JobAlloc(64, 0, 1);

            // GPUMD 热导率
            var kappa = new AppProgress(AppKind.Gpumd, Home + "/graphene/kappa-300K")
            {
                Current = 1_240_000 + t * 3_000, Total = 2_000_000, Rate = 1_520, UpdatedAt = DateTime.Now,
                Neigh = new AppProgress.Neighbor(48, 120, 21, 60),
            };
            var gpumd = AppJob("8812230", "gpumd_kappa_300K", JobSource.Slurm, kappa);
            gpumd.Elapsed = 2_710 + t * 2; gpumd.Limit = 12 * 3600; gpumd.Detail = "gpu07 · gpu-v100";
            gpumd.Partition = "gpu-v100"; gpumd.Nodes = 1; gpumd.Alloc = new JobAlloc(8, 1, 1);

            // 数组作业：40 个应变点的状态方程扫描
            var eos = new RemoteJob("8812300", "eos_scan", JobState.Running, JobSource.Slurm) { ArrayJobID = "8812300" };
            var running = new List<RemoteJob>();
            for (int k = 0; k < 6; k++)
            {
                running.Add(new RemoteJob($"8812300_{16 + k}", "eos_scan", JobState.Running, JobSource.Slurm)
                {
                    ArrayJobID = "8812300", ArrayTask = $"{16 + k}", Elapsed = 300 + k * 170 + t * 2, Limit = 4 * 3600, Detail = $"cn0{40 + k} · cpu",
                    Partition = "cpu", Nodes = 1, Alloc = new JobAlloc(32, 0, 1),
                });
            }
            eos.Array = new ArrayInfo { BaseID = "8812300", Running = running, Pending = 18, Done = 14, Failed = 2, Total = 40, Accurate = true };
            eos.Elapsed = running.Max(r => r.Elapsed);
            eos.Limit = 4 * 3600;
            eos.Partition = "cpu";
            eos.Detail = L("运行 6 · 排队 18 · 失败 2", "6 running · 18 pending · 2 failed");

            var phonon = new RemoteJob("8812355", "phonon_Si_444", JobState.Pending, JobSource.Slurm) { Limit = 12 * 3600, Detail = "(Priority) · cpu", Reason = "Priority" };
            var band = new RemoteJob("8812356", "band_LiCoO2", JobState.Pending, JobSource.Slurm) { Limit = 6 * 3600, Detail = "(Dependency) · cpu", Reason = "Dependency" };

            s.Jobs = [md, relax, eos, gpumd, phonon, band];
        }
        else
        {
            s.Metrics = new HostMetrics { CpuPercent = 41 + Wave(2) * 30, Load1 = 9.8, Cores = 32, MemoryUsed = 71e9 + Wave(3) * 6e9, MemoryTotal = 128e9 };
            for (int i = 0; i < 4; i++)
            {
                bool idle = i == 3;
                s.Gpus.Add(new GPUStat
                {
                    Index = i, Name = "RTX 4090", Utilization = idle ? 0 : 70 + Wave(i) * 29,
                    MemoryUsedMB = idle ? 312 : 6_000 + Wave(i) * 9_000, MemoryTotalMB = 24_564, Temperature = 64,
                });
            }

            // NEP 训练（GPUMD 套件）
            var nepApp = new AppProgress(AppKind.Nep, Home + "/Li3PS4/nep-train")
            {
                Current = 7_800 + t * 20, Total = 20_000, Rate = 26.4, UpdatedAt = DateTime.Now,
                Losses = [new("Total", 0.1815), new("L1", 0.045), new("L2", 0.064), new("Energy", 0.00074), new("Force", 0.07098), new("Virial", 0.01131)],
            };
            var nep = AppJob("41022", "nep", JobSource.Process, nepApp);
            nep.Elapsed = 5_420 + t * 2; nep.GpuMemoryMB = 2_600;

            // LAMMPS 高熵合金 NPT
            var lmpApp = new AppProgress(AppKind.Lammps, Home + "/HEA/npt-1200K")
            { Current = 380_000 + t * 2_000, Total = 1_000_000, Rate = 830, UpdatedAt = DateTime.Now, EndMarker = false };
            var lmp = AppJob("41377", "lmp", JobSource.Process, lmpApp);
            lmp.Elapsed = 2_300 + t * 2; lmp.CpuPercent = 1_580;

            // MACE 机器学习势训练
            var mace = new AppProgress(AppKind.Mace, Home + "/MACE/run-02")
            {
                Current = 37, Total = 200, UpdatedAt = DateTime.Now, DataFile = "logs/MACE_run-123.log",
                Losses = [new("Loss", 0.0213), new("RMSE E (meV)", 0.41), new("RMSE F (meV/Å)", 14.6)],
            };
            var train = AppJob("41856", "python train_mace.py", JobSource.Process, mace);
            train.Elapsed = 9_250 + t * 2; train.CpuPercent = 104; train.GpuMemoryMB = 14_800;

            s.Jobs = [nep, lmp, train];
        }
        return s;
    }

    // MARK: - 按需查询的演示数据（演示模式下打开详情、历史、分区等页面时用，不连接服务器）

    public static JobDetail Detail(RemoteJob job)
    {
        var d = new JobDetail();
        if (job.Source == JobSource.Slurm)
        {
            d.Fields = [(L("状态", "State"), job.RawState.Length > 0 ? job.RawState : job.State == JobState.Pending ? "PENDING" : "RUNNING"),
                        (L("已运行", "Elapsed"), job.Elapsed is { } e ? Format.Duration(e) : "0:00"), (L("时间上限", "Time limit"), job.Limit is { } l ? Format.Duration(l) : "UNLIMITED"),
                        (L("分区", "Partition"), job.Detail.Split(" · ").LastOrDefault() ?? "cpu"), (L("节点", "Nodes"), job.Detail.Split(" · ").FirstOrDefault() ?? "cn001"),
                        (L("工作目录", "Directory"), job.App?.Dir ?? Home + "/" + job.Name)];
            d.Stdout = new JobDetail.LogTail
            {
                Path = (job.App?.Dir ?? Home + "/" + job.Name) + $"/slurm-{job.Id}.out",
                Lines = job.App?.Kind == AppKind.Vasp
                    ? ["       N       E                     dE             d eps       ncg     rms          rms(c)",
                       "RMM:   5    -0.43125E+03   -0.21E-04   -0.18E-04  2240   0.67E-02",
                       "  17 F= -.43125E+03 E0= -.43125E+03  d E =-.24E-02  mag=     2.0003",
                       "DAV:   1    -0.43126E+03   -0.11E-02   -0.27E-02  2216   0.11E+00"]
                    : ["step 1241000  T = 300.4 K  E = -3.512 eV/atom", "step 1242000  T = 299.8 K  E = -3.512 eV/atom", "step 1243000  T = 300.1 K  E = -3.512 eV/atom"],
            };
        }
        else
        {
            d.Fields = [(L("PID / 父进程", "PID / parent"), $"{job.Id} / 40990"), (L("用户", "User"), "demo"),
                        (L("已运行", "Elapsed"), job.Elapsed is { } e ? Format.Duration(e) : "0:00"),
                        (L("CPU / 内存", "CPU / MEM"), $"{(job.CpuPercent ?? 99):0.0}% / 1.4%"), (L("常驻内存", "RSS"), "1.8G"), (L("状态", "State"), "Rl"),
                        (L("工作目录", "Directory"), job.App?.Dir ?? Home), (L("命令", "Command"), job.Detail.Length > 0 ? job.Detail : job.Name)];
            d.Stdout = new JobDetail.LogTail
            {
                Path = (job.App?.Dir ?? Home) + "/train.log",
                Lines = ["Generation = 8000, Total = 0.1815, L1 = 0.0450, L2 = 0.0640", "  RMSE-E-train = 0.74 meV/atom", "  RMSE-F-train = 70.98 meV/A",
                         "  RMSE-V-train = 11.31 meV/atom", "Generation = 8020, Total = 0.1812", "WARNING: learning rate decayed", "Generation = 8040, Total = 0.1809"],
            };
        }
        return d;
    }

    public static List<AppCurve> Curves(AppProgress app)
    {
        var out_ = new List<AppCurve>();
        foreach (var src in AppCurves.SourcesFor(app))
        {
            var rows = src.Kind switch
            {
                AppCurves.CurveKind.Loss when src.App == AppKind.Mace => Enumerable.Range(0, 8).Select(i => new[] { i * 5.0, 0.4 / (i + 1) + 0.02, 3.0 / (i + 1) + 0.4, 120.0 / (i + 1) + 14 }).ToList(),
                AppCurves.CurveKind.Loss =>Enumerable.Range(1, 80).Select(i => new[] { i * 100.0, 2.0 / Math.Sqrt(i) + 0.15, 0.04, 0.06, 0.05 / i + 0.0007, 0.6 / Math.Sqrt(i) + 0.07, 0.2 / Math.Sqrt(i) + 0.011 }).ToList(),
                AppCurves.CurveKind.VaspEnergy => Enumerable.Range(1, 17).Select(i => new[] { (double)i, -432.1 - 3.2 * (1 - Math.Exp(-i / 5.0)) }).ToList(),
                _ => Enumerable.Range(1, 17).Select(i => new[] { 0, 1.8 * Math.Exp(-i / 4.0) + 0.012 + 0.004 * Math.Sin(i) }).ToList(),
            };
            if (AppCurves.Curve(src, rows, new() { ["ediffg"] = "-0.02", ["keys"] = "loss,RMSE_E_per_atom,RMSE_F" }) is { } c) out_.Add(c);
        }
        return out_;
    }

    public static List<HistoryEntry> History() =>
    [
        new() { Id = "8811920", Name = "relax_Li3PS4_pbe", State = "COMPLETED", Elapsed = 4_210, EndedAt = DateTime.Now.AddMinutes(-35), ExitCode = "0:0", Dir = "/home/demo/projects/Li3PS4/relax" },
        new() { Id = "8811877", Name = "aimd_LGPS_600K", State = "TIMEOUT", Elapsed = 172_800, EndedAt = DateTime.Now.AddHours(-3), ExitCode = "0:15" },
        new() { Id = "8811702", Name = "eos_scan", State = "COMPLETED", Elapsed = 1_800, EndedAt = DateTime.Now.AddHours(-6), Note = L("数组 38✓ 2✗", "array 38✓ 2✗") },
        new() { Id = "8811650", Name = "phonon_Si_333", State = "FAILED", Elapsed = 210, EndedAt = DateTime.Now.AddHours(-9), ExitCode = "1:0", Dir = "/home/demo/projects/Si/phonon_333" },
        new() { Id = "8810412", Name = "nep_train_LiF", State = HistoryEntry.EndedUnknown, Elapsed = 86_400, EndedAt = DateTime.Now.AddDays(-3),
                Note = L("ServerIsland 未运行时结束", "ended while ServerIsland wasn't running"), Dir = "/home/demo/nep/LiF" },
    ];

    public static List<PartitionStat> Partitions() =>
    [
        new() { Name = "gpu-a100", TimeLimit = "2-00:00:00", Nodes = 8, IdleNodes = 1, MixNodes = 3, AllocNodes = 4, CpuIdle = 112, CpuTotal = 512, GpuIdle = 7, GpuTotal = 32, GpuModels = ["a100"] },
        new() { Name = "cpu", IsDefault = true, TimeLimit = "7-00:00:00", Nodes = 64, IdleNodes = 9, MixNodes = 20, AllocNodes = 33, DownNodes = 2, CpuIdle = 1_480, CpuTotal = 4_096 },
        new() { Name = "gpu-v100", TimeLimit = "1-00:00:00", Nodes = 6, AllocNodes = 6, CpuTotal = 240, GpuTotal = 24, GpuModels = ["v100"] },
        new() { Name = "debug", Available = false, TimeLimit = "30:00", Nodes = 2, DownNodes = 2, CpuTotal = 64 },
    ];
}
