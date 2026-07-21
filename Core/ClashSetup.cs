using System.IO;
using System.Text;
using System.Text.Json;

namespace NetSentry.Core;

/// <summary>
/// 让 mihomo 报告"这条连接属于哪个进程"。
///
/// TUN 模式下 mihomo 默认的 find-process-mode=strict 不做进程识别，
/// 导致连接记录里没有进程名，也就无法按软件拆分"走节点/直连"。
/// 这里做两件事：
///   1) 通过接口热切换成 always —— 立即生效，不用重启 Clash；
///   2) 写进 Clash Verge 的全局扩展配置 Merge.yaml —— 重启后依然生效。
/// 两步都是幂等的，重复执行没有副作用。
/// </summary>
public static class ClashSetup
{
    private const string Key = "find-process-mode";
    private const string Want = "always";

    /// <summary>最近一次执行的结果，显示在界面上。</summary>
    public static string Status { get; private set; } = "未检测到 Clash";

    /// <summary>Clash 是否可用（接口能通）。</summary>
    public static bool Detected { get; private set; }

    public static void Ensure()
    {
        var cfg = ClashApi.Request("GET", "/configs");
        if (cfg == null)
        {
            Detected = false;
            Status = "未检测到 Clash（走节点/直连拆分不可用）";
            return;
        }
        Detected = true;

        string current = ReadMode(cfg);
        bool hot = current == Want;

        // 1) 热切换（立即生效）
        if (!hot)
            hot = ClashApi.Request("PATCH", "/configs", $"{{\"{Key}\":\"{Want}\"}}") != null;

        // 2) 落盘（重启后仍生效）
        var (persisted, where) = PersistToMergeProfile();

        Status = (hot, persisted) switch
        {
            (true, true) => $"已开启进程识别（已生效，并写入 {where}，重启后保持）",
            (true, false) => "已开启进程识别（当前生效；未找到 Clash Verge 配置，重启后需重新开启）",
            (false, true) => $"已写入 {where}，重启 Clash 后生效",
            _ => "无法开启进程识别，走节点/直连按进程拆分不可用",
        };
    }

    private static string ReadMode(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty(Key, out var v) ? v.GetString() ?? "" : "";
        }
        catch { return ""; }
    }

    /// <summary>
    /// 把设置写进 Clash Verge 的「全局扩展配置」Merge.yaml。
    /// 选这里是因为它对所有订阅生效，且订阅更新不会覆盖。
    /// </summary>
    private static (bool Ok, string Where) PersistToMergeProfile()
    {
        foreach (var dir in CandidateDirs())
        {
            var merge = Path.Combine(dir, "profiles", "Merge.yaml");
            if (!Directory.Exists(Path.GetDirectoryName(merge)!)) continue;

            try
            {
                string text = File.Exists(merge) ? File.ReadAllText(merge) : "";

                if (AlreadySet(text)) return (true, "Merge.yaml");

                // 首次修改前留个备份，出问题可还原
                var backup = merge + ".netsentry-backup";
                if (File.Exists(merge) && !File.Exists(backup))
                    File.Copy(merge, backup);

                string updated = Upsert(text);
                File.WriteAllText(merge, updated, new UTF8Encoding(false));
                return (true, "Merge.yaml");
            }
            catch { /* 权限或占用问题，换下一个候选目录 */ }
        }
        return (false, "");
    }

    private static IEnumerable<string> CandidateDirs()
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        yield return Path.Combine(roaming, "io.github.clash-verge-rev.clash-verge-rev");
        yield return Path.Combine(roaming, "clash-verge");
        yield return Path.Combine(roaming, "clash-nyanpasu");
    }

    /// <summary>顶层已存在 find-process-mode: always 就不用改了。</summary>
    private static bool AlreadySet(string text) =>
        text.Split('\n').Any(l =>
        {
            var t = l.TrimEnd();
            return t.StartsWith(Key, StringComparison.OrdinalIgnoreCase) &&
                   t.Contains(Want, StringComparison.OrdinalIgnoreCase);
        });

    /// <summary>替换已有的同名顶层键，没有就在末尾追加（必须顶格，否则会被并进上一个小节）。</summary>
    private static string Upsert(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();

        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].StartsWith(Key, StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = $"{Key}: {Want}";
                return string.Join(Environment.NewLine, lines);
            }
        }

        if (lines.Count > 0 && lines[^1].Trim().Length > 0) lines.Add("");
        // 注释保持纯 ASCII：这个文件会被各种编辑器打开，避免非 UTF-8 环境显示乱码
        lines.Add("# Added by LENAKIDS-NetSentry: let Clash report the owning process of each");
        lines.Add("# connection, so proxied vs direct traffic can be split per application.");
        lines.Add($"{Key}: {Want}");
        lines.Add("");
        return string.Join(Environment.NewLine, lines);
    }
}
