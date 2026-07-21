using System.Diagnostics;

namespace NetSentry.Core;

/// <summary>
/// 用 Windows 计划任务实现"开机静默自启"：登录时以最高权限自动运行，
/// 不弹 UAC（本程序需要管理员权限，普通启动方式每次开机都会弹授权，计划任务能免掉）。
/// </summary>
public static class StartupManager
{
    private const string TaskName = "LENAKIDS-NetSentry";

    /// <summary>当前 exe 的完整路径（计划任务要指向它）。</summary>
    private static string? ExePath => Environment.ProcessPath;

    /// <summary>是否已设置开机自启。</summary>
    public static bool IsEnabled() => Run("/Query", "/TN", TaskName) == 0;

    /// <summary>设置开机自启；成功返回 null，失败返回错误说明。</summary>
    public static string? Enable()
    {
        var exe = ExePath;
        if (string.IsNullOrEmpty(exe)) return "无法获取程序路径。";

        // /SC ONLOGON 登录时触发，/RL HIGHEST 以最高权限运行（免 UAC），/F 覆盖同名任务
        int code = Run("/Create", "/TN", TaskName, "/TR", $"\"{exe}\"",
                       "/SC", "ONLOGON", "/RL", "HIGHEST", "/F");
        return code == 0 ? null : $"创建计划任务失败（错误码 {code}）。";
    }

    /// <summary>取消开机自启；成功返回 null，失败返回错误说明。</summary>
    public static string? Disable()
    {
        int code = Run("/Delete", "/TN", TaskName, "/F");
        return code == 0 ? null : $"删除计划任务失败（错误码 {code}）。";
    }

    private static int Run(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var p = Process.Start(psi);
            if (p == null) return -1;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            return p.WaitForExit(10000) ? p.ExitCode : -1;
        }
        catch
        {
            return -1;
        }
    }
}
