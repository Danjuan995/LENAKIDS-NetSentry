using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace NetSentry.Core;

/// <summary>
/// 历史数据落盘：%APPDATA%\NetSentry\history\
///   yyyy-MM-dd.json         进程名 -> [当日累计上行, 下行]
///   hourly-yyyy-MM-dd.json  进程名 -> long[48]（24 小时 × 上行/下行交错）
/// </summary>
public static class HistoryStore
{
    private static string HistoryDir => Path.Combine(AppConfig.DataDir, "history");

    /// <summary>日统计文件人会手动看，保持缩进。</summary>
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>小时文件是每进程 48 个数字的密集数组，缩进会让体积涨 3 倍多，这里压紧写。</summary>
    private static readonly JsonSerializerOptions CompactOpts = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string PathFor(DateTime date) =>
        Path.Combine(HistoryDir, $"{date:yyyy-MM-dd}.json");

    private static string HourlyPathFor(DateTime date) =>
        Path.Combine(HistoryDir, $"hourly-{date:yyyy-MM-dd}.json");

    public static Dictionary<string, long[]> Load(DateTime date) => LoadFile(PathFor(date));

    public static Dictionary<string, long[]> LoadHourly(DateTime date) => LoadFile(HourlyPathFor(date));

    public static void Save(DateTime date, Dictionary<string, long[]> data) =>
        SaveFile(PathFor(date), data, JsonOpts);

    public static void SaveHourly(DateTime date, Dictionary<string, long[]> data) =>
        SaveFile(HourlyPathFor(date), data, CompactOpts);

    /// <summary>有日统计文件的日期，新→旧。</summary>
    public static List<DateTime> ListDays()
    {
        var days = new List<DateTime>();
        try
        {
            if (Directory.Exists(HistoryDir))
            {
                foreach (var f in Directory.GetFiles(HistoryDir, "????-??-??.json"))
                {
                    if (DateTime.TryParse(Path.GetFileNameWithoutExtension(f), out var d))
                        days.Add(d);
                }
            }
        }
        catch { /* 目录读取失败则视为无历史 */ }
        days.Sort((a, b) => b.CompareTo(a));
        return days;
    }

    private static Dictionary<string, long[]> LoadFile(string file)
    {
        try
        {
            if (File.Exists(file))
            {
                var data = JsonSerializer.Deserialize<Dictionary<string, long[]>>(File.ReadAllText(file));
                if (data != null)
                    return new Dictionary<string, long[]>(data, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch { /* 文件损坏则从零开始 */ }
        return new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase);
    }

    private static void SaveFile(string file, Dictionary<string, long[]> data, JsonSerializerOptions opts)
    {
        try
        {
            Directory.CreateDirectory(HistoryDir);
            File.WriteAllText(file, JsonSerializer.Serialize(data, opts));
        }
        catch { /* 落盘失败不影响监控 */ }
    }
}
