using System.Net.NetworkInformation;
using Microsoft.Win32;

namespace NetSentry.Core;

/// <summary>当前网络的代理工作方式。</summary>
public enum ProxyMode
{
    /// <summary>没有检测到代理，应用直连外网。</summary>
    Direct,
    /// <summary>系统代理：应用连到本机回环端口（如 127.0.0.1:7897），由代理程序转发。</summary>
    SystemProxy,
    /// <summary>TUN 虚拟网卡：应用直连真实 IP，系统在 IP 层把包路由进虚拟网卡。</summary>
    Tun,
    /// <summary>同时开着系统代理和 TUN。</summary>
    Both,
}

/// <summary>代理状态检测结果。</summary>
public sealed record ProxyState(ProxyMode Mode, string Summary, string Detail);

/// <summary>
/// 判断当前是"系统代理"还是"TUN 虚拟网卡"模式——这决定了流量如何归属：
///
/// · 系统代理：应用 → 127.0.0.1:代理端口（回环，归属应用）→ 代理程序 → 外网（归属代理程序）
/// · TUN 网卡：应用 → 真实外网 IP（归属应用）→ 系统路由进虚拟网卡 → 代理程序 → 外网（归属代理程序）
///
/// 两种模式下应用自己的流量都能被正确归属；代理程序那一份是**转发的副本**，
/// 计入总量会导致翻倍，所以统计总流量时要把代理程序排除掉。
/// </summary>
public static class ProxyDetector
{
    /// <summary>常见 TUN / 隧道网卡的名称关键字。</summary>
    private static readonly string[] TunKeywords =
    [
        "meta tunnel", "mihomo", "clash", "wintun", "tap-windows", "tap-win32",
        "sing-box", "wireguard", "tailscale", "openvpn", "tun", "utun",
        "surge", "quantumult", "v2ray", "xray", "netch", "sstap",
    ];

    public static ProxyState Detect()
    {
        var (sysOn, sysServer) = DetectSystemProxy();
        var tun = DetectTunAdapter();

        var mode = (sysOn, tun != null) switch
        {
            (true, true) => ProxyMode.Both,
            (true, false) => ProxyMode.SystemProxy,
            (false, true) => ProxyMode.Tun,
            _ => ProxyMode.Direct,
        };

        string summary = mode switch
        {
            ProxyMode.Both => "系统代理 + TUN 虚拟网卡",
            ProxyMode.SystemProxy => "系统代理",
            ProxyMode.Tun => "TUN 虚拟网卡",
            _ => "直连",
        };

        string detail = mode switch
        {
            ProxyMode.Both =>
                $"系统代理 {sysServer}，同时虚拟网卡「{tun}」已启用。应用流量归属正常，代理程序那份是转发副本。",
            ProxyMode.SystemProxy =>
                $"应用通过 {sysServer} 转发。应用连接回环端口的流量归属应用本身，代理程序另有一份对外连接。",
            ProxyMode.Tun =>
                $"虚拟网卡「{tun}」已启用。应用直连真实 IP、归属准确，代理程序另有一份转发副本。",
            _ => "未检测到代理，各进程流量即为其真实出入网流量。",
        };

        return new ProxyState(mode, summary, detail);
    }

    /// <summary>读注册表判断系统代理是否开启。</summary>
    private static (bool Enabled, string Server) DetectSystemProxy()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
            if (key == null) return (false, "");

            bool on = key.GetValue("ProxyEnable") is int v && v != 0;
            string server = key.GetValue("ProxyServer") as string ?? "";
            return (on, server);
        }
        catch
        {
            return (false, "");
        }
    }

    /// <summary>找一个处于启用状态的 TUN / 隧道网卡，返回其名称。</summary>
    private static string? DetectTunAdapter()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                // 回环网卡不算
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                string name = ni.Name.ToLowerInvariant();
                string desc = ni.Description.ToLowerInvariant();

                if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
                    TunKeywords.Any(k => name.Contains(k) || desc.Contains(k)))
                    return ni.Name;
            }
        }
        catch { /* 拿不到网卡信息就当没有 */ }
        return null;
    }
}
