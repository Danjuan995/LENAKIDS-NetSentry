using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace NetSentry.Core;

/// <summary>
/// 订阅 ETW 内核网络事件（Microsoft-Windows-Kernel-Network），
/// 把每个 TCP/UDP 收发事件的字节数按进程 ID 记入聚合器。
/// 需要管理员权限；无驱动、无抓包，开销极低。
/// </summary>
public sealed class EtwMonitor : IDisposable
{
    private const string SessionName = "NetSentry-Kernel-Network";

    private readonly TrafficAggregator _agg;
    private TraceEventSession? _session;

    /// <summary>后台线程若启动失败（典型原因：无管理员权限），异常放在这里。</summary>
    public volatile Exception? FatalError;

    public EtwMonitor(TrafficAggregator agg) => _agg = agg;

    public void Start()
    {
        var thread = new Thread(Run) { IsBackground = true, Name = "EtwMonitor" };
        thread.Start();
    }

    private void Run()
    {
        try
        {
            // 同名旧会话（上次崩溃残留）会被自动接管并重置
            _session = new TraceEventSession(SessionName);
            _session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP);

            // 回环流量（应用 ↔ 本机代理端口）单独标记：系统代理模式下这才是应用的真实用量，
            // 而代理程序对外那一份是转发副本。
            var k = _session.Source.Kernel;
            k.TcpIpSend += d => _agg.Record(d.ProcessID, d.size, 0, Loop(d.saddr, d.daddr));
            k.TcpIpRecv += d => _agg.Record(d.ProcessID, 0, d.size, Loop(d.saddr, d.daddr));
            k.TcpIpSendIPV6 += d => _agg.Record(d.ProcessID, d.size, 0, Loop(d.saddr, d.daddr));
            k.TcpIpRecvIPV6 += d => _agg.Record(d.ProcessID, 0, d.size, Loop(d.saddr, d.daddr));
            k.UdpIpSend += d => _agg.Record(d.ProcessID, d.size, 0, Loop(d.saddr, d.daddr));
            k.UdpIpRecv += d => _agg.Record(d.ProcessID, 0, d.size, Loop(d.saddr, d.daddr));
            k.UdpIpSendIPV6 += d => _agg.Record(d.ProcessID, d.size, 0, Loop(d.saddr, d.daddr));
            k.UdpIpRecvIPV6 += d => _agg.Record(d.ProcessID, 0, d.size, Loop(d.saddr, d.daddr));

            _session.Source.Process();   // 阻塞直到 Dispose
        }
        catch (Exception ex)
        {
            FatalError = ex;
        }
    }

    /// <summary>两端只要有一端是回环地址，就是本机内部通信（典型是应用连本地代理端口）。</summary>
    private static bool Loop(System.Net.IPAddress? src, System.Net.IPAddress? dst)
    {
        try
        {
            return (src != null && System.Net.IPAddress.IsLoopback(src))
                || (dst != null && System.Net.IPAddress.IsLoopback(dst));
        }
        catch { return false; }
    }

    public void Dispose()
    {
        try { _session?.Dispose(); } catch { /* 退出时忽略 */ }
    }
}
