using System.IO;
using System.IO.Pipes;
using System.Text;

namespace NetSentry.Core;

/// <summary>
/// mihomo(Clash) 外部控制接口的极简客户端。
/// 新版 Clash Verge 把接口挪到了命名管道 \\.\pipe\verge-mihomo（免密钥），
/// 老版本/其它客户端可能仍开在 127.0.0.1 的 TCP 端口上，这里都试一遍。
/// 用 HTTP/1.0 请求以避开分块传输编码，响应体一次读完即可。
/// </summary>
public static class ClashApi
{
    private static readonly string[] PipeNames = ["verge-mihomo", "mihomo", "clash"];
    private static readonly int[] TcpPorts = [9090, 9097, 9091];

    /// <summary>上次成功的通道，命中后优先复用，避免每次重试。</summary>
    private static string? _goodPipe;
    private static int _goodPort;

    public static bool Available => _goodPipe != null || _goodPort != 0;

    /// <summary>发一个请求，返回响应体；失败返回 null。</summary>
    public static string? Request(string method, string path, string? body = null)
    {
        // 先用上次成功的通道
        if (_goodPipe != null)
        {
            var r = ViaPipe(_goodPipe, method, path, body);
            if (r != null) return r;
            _goodPipe = null;
        }
        if (_goodPort != 0)
        {
            var r = ViaTcp(_goodPort, method, path, body);
            if (r != null) return r;
            _goodPort = 0;
        }

        foreach (var p in PipeNames)
        {
            var r = ViaPipe(p, method, path, body);
            if (r != null) { _goodPipe = p; return r; }
        }
        foreach (var port in TcpPorts)
        {
            var r = ViaTcp(port, method, path, body);
            if (r != null) { _goodPort = port; return r; }
        }
        return null;
    }

    private static string? ViaPipe(string pipe, string method, string path, string? body)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut);
            client.Connect(800);
            return Exchange(client, method, path, body);
        }
        catch { return null; }
    }

    private static string? ViaTcp(int port, string method, string path, string? body)
    {
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            if (!tcp.ConnectAsync("127.0.0.1", port).Wait(800)) return null;
            return Exchange(tcp.GetStream(), method, path, body);
        }
        catch { return null; }
    }

    /// <summary>在已连接的流上收发一次 HTTP/1.0 请求。</summary>
    private static string? Exchange(Stream stream, string method, string path, string? body)
    {
        var bodyBytes = body != null ? Encoding.UTF8.GetBytes(body) : [];
        var head = new StringBuilder()
            .Append($"{method} {path} HTTP/1.0\r\n")
            .Append("Host: localhost\r\n")
            .Append("Accept: application/json\r\n");
        if (body != null)
            head.Append("Content-Type: application/json\r\n")
                .Append($"Content-Length: {bodyBytes.Length}\r\n");
        head.Append("\r\n");

        var headBytes = Encoding.ASCII.GetBytes(head.ToString());
        stream.Write(headBytes, 0, headBytes.Length);
        if (bodyBytes.Length > 0) stream.Write(bodyBytes, 0, bodyBytes.Length);
        stream.Flush();

        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        int n;
        while ((n = stream.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);

        var text = Encoding.UTF8.GetString(ms.ToArray());
        int split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (split < 0) return null;

        // 只认 2xx
        var statusLine = text.AsSpan(0, text.IndexOf('\r'));
        if (!statusLine.Contains(" 2", StringComparison.Ordinal)) return null;

        return text[(split + 4)..];
    }
}
