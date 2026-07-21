using System.IO;

namespace NetSentry.Core;

/// <summary>
/// 每分钟粒度的历史流量：%APPDATA%\NetSentry\history\min-yyyy-MM-dd.bin
///
/// 用稀疏二进制存（只写有流量的"进程×分钟"格子），配 7 位变长整数编码，
/// 典型一天约 100~200 KB，30 天不到 6 MB。格式：
///   "NSM1" | 进程数 | 各进程名 | 记录数 | 每条(进程序号, 分钟0-1439, 上行, 下行)
/// </summary>
public static class MinuteStore
{
    private const string Magic = "NSM1";

    private static string HistoryDir => Path.Combine(AppConfig.DataDir, "history");

    /// <summary>全部流量用 "min"，只走代理节点（外网）的那部分用 "proxymin"。</summary>
    public const string AllPrefix = "min";
    public const string ProxyPrefix = "proxymin";

    private static string PathFor(DateTime date, string prefix = AllPrefix) =>
        Path.Combine(HistoryDir, $"{prefix}-{date:yyyy-MM-dd}.bin");

    /// <summary>进程名 -> (分钟索引 -> [上行, 下行])</summary>
    public static Dictionary<string, Dictionary<int, long[]>> Load(DateTime date, string prefix = AllPrefix)
    {
        var result = new Dictionary<string, Dictionary<int, long[]>>(StringComparer.OrdinalIgnoreCase);
        var file = PathFor(date, prefix);
        try
        {
            if (!File.Exists(file)) return result;

            using var fs = File.OpenRead(file);
            using var br = new BinaryReader(fs);

            if (new string(br.ReadChars(4)) != Magic) return result;

            int nameCount = br.Read7BitEncodedInt();
            var names = new string[nameCount];
            for (int i = 0; i < nameCount; i++) names[i] = br.ReadString();

            int recordCount = br.Read7BitEncodedInt();
            for (int i = 0; i < recordCount; i++)
            {
                int idx = br.Read7BitEncodedInt();
                int minute = br.Read7BitEncodedInt();
                long up = br.Read7BitEncodedInt64();
                long down = br.Read7BitEncodedInt64();
                if (idx < 0 || idx >= nameCount) continue;

                string name = names[idx];
                if (!result.TryGetValue(name, out var byMinute))
                    result[name] = byMinute = new Dictionary<int, long[]>();
                byMinute[minute] = [up, down];
            }
        }
        catch { /* 文件损坏则按无数据处理，不影响监控 */ }
        return result;
    }

    public static void Save(DateTime date, Dictionary<string, Dictionary<int, long[]>> data,
        string prefix = AllPrefix)
    {
        try
        {
            Directory.CreateDirectory(HistoryDir);
            var names = data.Keys.ToList();

            // 先写临时文件再替换，避免写一半崩溃损坏历史
            var file = PathFor(date, prefix);
            var tmp = file + ".tmp";
            using (var fs = File.Create(tmp))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(Magic.ToCharArray());
                bw.Write7BitEncodedInt(names.Count);
                foreach (var n in names) bw.Write(n);

                int total = data.Sum(kv => kv.Value.Count);
                bw.Write7BitEncodedInt(total);
                for (int i = 0; i < names.Count; i++)
                {
                    foreach (var (minute, v) in data[names[i]])
                    {
                        bw.Write7BitEncodedInt(i);
                        bw.Write7BitEncodedInt(minute);
                        bw.Write7BitEncodedInt64(v[0]);
                        bw.Write7BitEncodedInt64(v[1]);
                    }
                }
            }
            File.Move(tmp, file, overwrite: true);
        }
        catch { /* 落盘失败不影响监控 */ }
    }

    /// <summary>删除超出保留期的分钟级文件（日/小时级数据不受影响）。</summary>
    public static int Cleanup(int retentionDays)
    {
        int deleted = 0;
        try
        {
            if (!Directory.Exists(HistoryDir)) return 0;
            var cutoff = DateTime.Today.AddDays(-Math.Max(1, retentionDays));
            foreach (var prefix in new[] { AllPrefix, ProxyPrefix })
            {
                foreach (var f in Directory.GetFiles(HistoryDir, $"{prefix}-????-??-??.bin"))
                {
                    var stamp = Path.GetFileNameWithoutExtension(f)[(prefix.Length + 1)..];
                    if (DateTime.TryParse(stamp, out var d) && d < cutoff)
                    {
                        File.Delete(f);
                        deleted++;
                    }
                }
            }
        }
        catch { /* 清理失败无所谓，下次再试 */ }
        return deleted;
    }

    /// <summary>分钟级数据占用的磁盘空间（字节），用于设置页提示。</summary>
    public static long DiskUsage()
    {
        try
        {
            if (!Directory.Exists(HistoryDir)) return 0;
            return Directory.GetFiles(HistoryDir, "min-????-??-??.bin")
                .Sum(f => new FileInfo(f).Length);
        }
        catch { return 0; }
    }
}
