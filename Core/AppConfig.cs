using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace NetSentry.Core;

/// <summary>用户配置。首次运行时生成默认 config.json，可手动编辑，重启生效。</summary>
public sealed class AppConfig
{
    /// <summary>规则一：单进程上行速率阈值（Mbps），持续超过即预警。</summary>
    public double UploadRateThresholdMbps { get; set; } = 2.0;

    /// <summary>规则一：超阈值需持续的秒数。</summary>
    public int UploadSustainSeconds { get; set; } = 10;

    /// <summary>规则二：黑名单进程上行速率超过该值（KB/s）即点名预警。</summary>
    public double BlacklistMinUploadKBps { get; set; } = 100;

    /// <summary>规则三：非白名单进程当日累计上行超过该值（GB）即预警。</summary>
    public double DailyUploadQuotaGB { get; set; } = 1.0;

    /// <summary>同一进程同一规则的预警冷却时间（分钟），避免刷屏。</summary>
    public int AlertCooldownMinutes { get; set; } = 10;

    /// <summary>已知会偷跑 P2P 上传的进程名（不含 .exe，不区分大小写）。</summary>
    public List<string> BlacklistProcesses { get; set; } =
    [
        // 腾讯视频
        "QQLive", "QQLiveBrowser", "QQLiveService", "TXPlatform",
        // 爱奇艺
        "QyClient", "QyPlayer", "QyFragment", "QyKernel", "GeePlayer",
        // 迅雷
        "Thunder", "ThunderService", "XLLiveUD", "XLServicePlatform",
        "DownloadSDKServer", "MiniThunderPlatform",
        // 百度网盘
        "BaiduNetdisk", "BaiduNetdiskHost",
        // 夸克 / 优酷
        "QuarkCloudDrive", "YoukuDesktop",
        // WPS 云服务
        "wpscloudsvr"
    ];

    /// <summary>白名单进程：规则三（累计配额）对其不生效。请把自己的 PCDN 业务进程加进来。</summary>
    public List<string> WhitelistProcesses { get; set; } = ["System", "Idle"];

    /// <summary>用户手动备注：进程名 -> 软件说明，覆盖自动识别结果。</summary>
    public Dictionary<string, string> ProcessNotes { get; set; } = new();

    /// <summary>
    /// 是否对接 Clash，统计每个软件"走节点（外网）"与"直连"的流量。
    /// 开启后会自动把 Clash 的 find-process-mode 设为 always（否则拿不到进程名）。
    /// 不用 Clash 的机器可以关掉。
    /// </summary>
    public bool EnableClashSplit { get; set; } = true;

    /// <summary>
    /// 代理 / 转发类进程：它们的流量是**其它应用流量的转发副本**，
    /// 计入总量会翻倍，因此统计总流量时排除（列表里仍单独显示）。
    /// 如果你用的代理工具不在下面，把进程名加进来即可。
    /// </summary>
    public List<string> RelayProcesses { get; set; } =
    [
        // Clash 系
        "verge-mihomo", "mihomo", "clash", "clash-verge", "clash-win64", "cfw",
        // v2ray / xray / sing-box 系
        "v2ray", "xray", "sing-box", "v2rayN", "v2rayA",
        // 其它常见代理
        "ss-local", "shadowsocks", "trojan", "hysteria", "naive", "tun2socks",
        "surge", "quantumult", "netch", "sstap",
    ];

    /// <summary>
    /// 分钟级历史数据保留天数。这是唯一占地方的一级：实测约 140 KB/天，
    /// 保留一年约 50 MB。小时级和天级数据极小（每年合计约 7 MB），一直保留。
    /// </summary>
    public int MinuteRetentionDays { get; set; } = 365;

    // ---------------------------------------------------------------

    public static string DataDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NetSentry");

    public static string ConfigPath { get; } = Path.Combine(DataDir, "config.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static AppConfig Load()
    {
        Directory.CreateDirectory(DataDir);
        if (File.Exists(ConfigPath))
        {
            try
            {
                var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath), JsonOpts);
                if (cfg != null) return cfg;
            }
            catch
            {
                // 配置损坏则退回默认值，不覆盖用户文件，方便手工修复
                return new AppConfig();
            }
        }
        var def = new AppConfig();
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(def, JsonOpts));
        return def;
    }

    /// <summary>保存回 config.json，并刷新内存中的名单缓存。</summary>
    public void Save()
    {
        _blackSet = null;
        _whiteSet = null;
        _relaySet = null;
        try
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch { /* 落盘失败不影响运行 */ }
    }

    private HashSet<string>? _blackSet;
    private HashSet<string>? _whiteSet;
    private HashSet<string>? _relaySet;

    public bool IsBlacklisted(string processName) =>
        (_blackSet ??= Normalize(BlacklistProcesses)).Contains(Strip(processName));

    public bool IsWhitelisted(string processName) =>
        (_whiteSet ??= Normalize(WhitelistProcesses)).Contains(Strip(processName));

    /// <summary>是否是代理/转发类进程（其流量为其它应用的副本）。</summary>
    public bool IsRelay(string processName) =>
        (_relaySet ??= Normalize(RelayProcesses)).Contains(Strip(processName));

    /// <summary>加入黑名单（已存在则忽略），立即持久化。</summary>
    public void AddBlacklist(string processName)
    {
        string s = Strip(processName);
        if (!BlacklistProcesses.Any(p => Strip(p).Equals(s, StringComparison.OrdinalIgnoreCase)))
        {
            BlacklistProcesses.Add(s);
            Save();
        }
    }

    /// <summary>移出黑名单，立即持久化。</summary>
    public void RemoveBlacklist(string processName)
    {
        string s = Strip(processName);
        int removed = BlacklistProcesses.RemoveAll(p => Strip(p).Equals(s, StringComparison.OrdinalIgnoreCase));
        if (removed > 0) Save();
    }

    /// <summary>加入白名单（该进程完全不再预警），立即持久化。</summary>
    public void AddWhitelist(string processName)
    {
        string s = Strip(processName);
        if (!WhitelistProcesses.Any(p => Strip(p).Equals(s, StringComparison.OrdinalIgnoreCase)))
        {
            WhitelistProcesses.Add(s);
            Save();
        }
    }

    /// <summary>移出白名单，立即持久化。</summary>
    public void RemoveWhitelist(string processName)
    {
        string s = Strip(processName);
        int removed = WhitelistProcesses.RemoveAll(p => Strip(p).Equals(s, StringComparison.OrdinalIgnoreCase));
        if (removed > 0) Save();
    }

    private static HashSet<string> Normalize(IEnumerable<string> names) =>
        new(names.Select(Strip), StringComparer.OrdinalIgnoreCase);

    private static string Strip(string name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
}
