using System.Diagnostics;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace NetSentry.Core;

/// <summary>
/// 按进程（exe 路径）的联网封禁：通过 Windows 防火墙规则实现（出站+入站各一条，同名）。
/// 封禁状态记录在 %APPDATA%\NetSentry\blocked.json，重启后仍生效（规则本身持久存在）。
/// </summary>
public sealed class FirewallManager
{
    private static string StatePath => Path.Combine(AppConfig.DataDir, "blocked.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>进程名 -> exe 路径。</summary>
    private readonly Dictionary<string, string> _blocked;

    public FirewallManager()
    {
        _blocked = LoadState();
    }

    public bool IsBlocked(string name) => _blocked.ContainsKey(name);

    public IReadOnlyDictionary<string, string> Blocked => _blocked;

    /// <summary>封禁失败返回错误信息，成功返回 null。</summary>
    public string? Block(string name, string exePath)
    {
        string rule = RuleName(name);
        // 出站是偷跑上传的方向；入站一并封掉，彻底断网
        if (!Netsh($"advfirewall firewall add rule name=\"{rule}\" dir=out action=block program=\"{exePath}\" enable=yes"))
            return "添加出站封禁规则失败";
        if (!Netsh($"advfirewall firewall add rule name=\"{rule}\" dir=in action=block program=\"{exePath}\" enable=yes"))
            return "添加入站封禁规则失败";
        _blocked[name] = exePath;
        SaveState();
        return null;
    }

    public string? Unblock(string name)
    {
        // 同名规则（出站+入站）一次全部删除
        if (!Netsh($"advfirewall firewall delete rule name=\"{RuleName(name)}\""))
            return "删除防火墙规则失败（规则可能已被手动删除）";
        _blocked.Remove(name);
        SaveState();
        return null;
    }

    private static string RuleName(string name) => $"NetSentry-Block-{name}";

    private static bool Netsh(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("netsh", args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            });
            if (p == null) return false;
            p.WaitForExit(10000);
            return p.HasExited && p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static Dictionary<string, string> LoadState()
    {
        try
        {
            if (File.Exists(StatePath))
            {
                var data = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(StatePath));
                if (data != null)
                    return new Dictionary<string, string>(data, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch { /* 状态文件损坏则视为无封禁 */ }
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private void SaveState()
    {
        try
        {
            Directory.CreateDirectory(AppConfig.DataDir);
            File.WriteAllText(StatePath, JsonSerializer.Serialize(_blocked, JsonOpts));
        }
        catch { /* 忽略 */ }
    }
}
