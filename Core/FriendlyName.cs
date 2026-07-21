using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NetSentry.Core;

/// <summary>
/// 把进程名翻译成办公人员看得懂的"所属软件"备注。解析优先级：
/// 1) 用户在 config.json 里的手动备注（ProcessNotes）
/// 2) 内置常见软件字典（中文名）
/// 3) exe 文件自带的版本信息（FileDescription / ProductName / CompanyName）
/// 4) 沿父进程链向上查（很多助手进程本身没意义，但父进程是真正的软件）
/// 结果按进程名缓存。
/// </summary>
public static class FriendlyName
{
    private static AppConfig? _cfg;
    private static readonly Dictionary<string, string?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static void Init(AppConfig cfg) => _cfg = cfg;

    /// <summary>清掉缓存（用户改了手动备注后调用）。</summary>
    public static void ClearCache()
    {
        lock (Cache) Cache.Clear();
    }

    public static string? Resolve(string processName, int pid, string? exePath)
    {
        string key = Strip(processName);
        lock (Cache)
            if (Cache.TryGetValue(key, out var hit)) return hit;

        string? result = ResolveCore(key, pid, exePath, depth: 0);

        lock (Cache) Cache[key] = result;
        return result;
    }

    private static string? ResolveCore(string name, int pid, string? exePath, int depth)
    {
        // 1) 用户手动备注
        if (_cfg != null)
        {
            foreach (var (k, v) in _cfg.ProcessNotes)
                if (Strip(k).Equals(name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(v))
                    return v;
        }

        // 2) 内置字典
        if (Builtin.TryGetValue(name, out var friendly))
            return friendly;

        // 3) exe 版本信息
        var meta = FromVersionInfo(exePath, name);
        if (meta != null) return meta;

        // 4) 父进程链（最多向上 4 层，规避助手进程/loop/pid 复用）
        if (depth < 4 && pid > 4)
        {
            var (ppid, pname) = ProcessTree.GetParent(pid);
            if (ppid > 4 && !string.IsNullOrEmpty(pname) &&
                !Strip(pname).Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                string? parentPath = SafePath(ppid);
                var up = ResolveCore(Strip(pname), ppid, parentPath, depth + 1);
                if (up != null) return up;
            }
        }

        return null;
    }

    private static string? FromVersionInfo(string? exePath, string name)
    {
        if (string.IsNullOrEmpty(exePath)) return null;
        try
        {
            var vi = FileVersionInfo.GetVersionInfo(exePath);
            foreach (var cand in new[] { vi.FileDescription, vi.ProductName, vi.CompanyName })
            {
                var c = Clean(cand);
                // 排除与进程名雷同、或明显是占位的英文
                if (c != null &&
                    !c.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                    !c.Equals(name + ".exe", StringComparison.OrdinalIgnoreCase))
                    return c;
            }
        }
        catch { /* 受保护进程或无版本信息 */ }
        return null;
    }

    private static string? Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        // 去掉常见冗余后缀，缩短显示
        foreach (var suffix in new[] { " Corporation", " Co., Ltd.", " Co.,Ltd.", ", Inc.", " Inc.", " Ltd." })
            if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                s = s[..^suffix.Length];
        return s.Length > 24 ? s[..24] + "…" : s;
    }

    private static string? SafePath(int pid)
    {
        try { return Process.GetProcessById(pid).MainModule?.FileName; }
        catch { return null; }
    }

    private static string Strip(string name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    // ============ 内置常见软件字典（进程名小写、无 .exe） ============
    private static readonly Dictionary<string, string> Builtin = new(StringComparer.OrdinalIgnoreCase)
    {
        // —— 群聊点名的偷跑大户 ——
        ["qqlive"] = "腾讯视频", ["qqlivebrowser"] = "腾讯视频", ["qqliveservice"] = "腾讯视频", ["txplatform"] = "腾讯视频",
        ["qyclient"] = "爱奇艺", ["qyplayer"] = "爱奇艺", ["qyfragment"] = "爱奇艺", ["qykernel"] = "爱奇艺", ["geeplayer"] = "爱奇艺",
        ["thunder"] = "迅雷", ["thunderservice"] = "迅雷", ["xlliveud"] = "迅雷", ["xlserviceplatform"] = "迅雷",
        ["downloadsdkserver"] = "迅雷", ["minithunderplatform"] = "迅雷", ["xunlei"] = "迅雷",
        ["baidunetdisk"] = "百度网盘", ["baidunetdiskhost"] = "百度网盘",
        ["quarkclouddrive"] = "夸克网盘", ["youkudesktop"] = "优酷",
        // —— 办公 ——
        ["wps"] = "WPS Office", ["et"] = "WPS 表格", ["wpp"] = "WPS 演示", ["wpscloudsvr"] = "WPS 云服务",
        ["wpscenter"] = "WPS", ["ksolaunch"] = "WPS", ["wpsupdate"] = "WPS 更新",
        ["winword"] = "Word", ["excel"] = "Excel", ["powerpnt"] = "PowerPoint", ["outlook"] = "Outlook",
        ["onenote"] = "OneNote", ["msaccess"] = "Access", ["onedrive"] = "OneDrive",
        ["dingtalk"] = "钉钉", ["feishu"] = "飞书", ["lark"] = "飞书",
        ["wxwork"] = "企业微信", ["wxworkweb"] = "企业微信", ["dwrcs"] = "企业微信",
        // —— 即时通讯 ——
        ["qq"] = "QQ", ["tim"] = "TIM", ["wechat"] = "微信", ["weixin"] = "微信",
        ["wechatappex"] = "微信（小程序）", ["wechatweb"] = "微信（内置浏览器）", ["wechatocr"] = "微信（文字识别）",
        // —— 浏览器 ——
        ["chrome"] = "Google Chrome", ["msedge"] = "Microsoft Edge", ["firefox"] = "Firefox",
        ["360se"] = "360安全浏览器", ["360chrome"] = "360极速浏览器", ["sogouexplorer"] = "搜狗浏览器",
        ["qqbrowser"] = "QQ浏览器", ["2345explorer"] = "2345浏览器", ["liebao"] = "猎豹浏览器", ["theworld"] = "世界之窗浏览器",
        // —— 音乐/视频 ——
        ["cloudmusic"] = "网易云音乐", ["qqmusic"] = "QQ音乐", ["kugou"] = "酷狗音乐",
        ["kwmusic"] = "酷我音乐", ["kuwo"] = "酷我音乐", ["potplayer64"] = "PotPlayer", ["potplayermini64"] = "PotPlayer",
        ["potplayer"] = "PotPlayer", ["vlc"] = "VLC 播放器", ["bilibili"] = "哔哩哔哩",
        // —— 下载/网盘 ——
        ["idman"] = "IDM 下载器", ["dropbox"] = "Dropbox", ["clouddrive"] = "网盘",
        // —— 安全/系统工具 ——
        ["360tray"] = "360安全卫士", ["360safe"] = "360安全卫士", ["qqpcmgr"] = "腾讯电脑管家",
        ["qqpctray"] = "腾讯电脑管家", ["hipstray"] = "火绒安全", ["huorong"] = "火绒安全", ["wsctrl"] = "火绒安全",
        // —— 远程控制 ——
        ["todesk"] = "ToDesk 远程", ["sunloginclient"] = "向日葵远程", ["teamviewer"] = "TeamViewer 远程",
        ["rustdesk"] = "RustDesk 远程",
        // —— 开发/其它 ——
        ["code"] = "VS Code", ["devenv"] = "Visual Studio", ["steam"] = "Steam", ["steamwebhelper"] = "Steam",
        ["adobe"] = "Adobe", ["acrobat"] = "Adobe Acrobat", ["photoshop"] = "Photoshop",
        // —— Windows 系统进程（帮小白理解） ——
        ["svchost"] = "Windows 系统服务（可能含系统更新下载）",
        ["system"] = "Windows 内核", ["idle"] = "系统空闲",
        ["explorer"] = "Windows 资源管理器", ["searchapp"] = "Windows 搜索", ["searchhost"] = "Windows 搜索",
        ["wuauclt"] = "Windows 更新", ["usoclient"] = "Windows 更新", ["mousocoreworker"] = "Windows 更新",
        ["msmpeng"] = "Windows Defender 杀毒", ["nissrv"] = "Windows Defender 杀毒",
        ["taskhostw"] = "Windows 任务宿主", ["runtimebroker"] = "Windows 运行时代理",
        ["dllhost"] = "Windows COM 代理", ["backgroundtaskhost"] = "Windows 后台任务",
        ["ctfmon"] = "Windows 输入法", ["smartscreen"] = "Windows SmartScreen",
        ["startmenuexperiencehost"] = "Windows 开始菜单", ["shellexperiencehost"] = "Windows 界面",
        ["systemsettings"] = "Windows 设置", ["dwm"] = "Windows 桌面窗口管理",
    };
}

/// <summary>用 Toolhelp 快照拿 pid→父pid、pid→进程名，缓存数秒。无第三方依赖。</summary>
internal static class ProcessTree
{
    private const uint TH32CS_SNAPPROCESS = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static readonly object Lock = new();
    private static Dictionary<int, (int Parent, string Name)> _map = new();
    private static DateTime _stamp = DateTime.MinValue;

    public static (int Parent, string Name) GetParent(int pid)
    {
        lock (Lock)
        {
            if (DateTime.Now - _stamp > TimeSpan.FromSeconds(5))
                Refresh();
            if (_map.TryGetValue(pid, out var v))
            {
                string name = v.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? v.Name[..^4] : v.Name;
                // 返回父进程的名字
                if (_map.TryGetValue(v.Parent, out var pv))
                {
                    string pn = pv.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? pv.Name[..^4] : pv.Name;
                    return (v.Parent, pn);
                }
                return (v.Parent, "");
            }
        }
        return (0, "");
    }

    private static void Refresh()
    {
        var map = new Dictionary<int, (int, string)>();
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap != IntPtr.Zero && snap.ToInt64() != -1)
        {
            try
            {
                var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
                if (Process32FirstW(snap, ref e))
                {
                    do { map[(int)e.th32ProcessID] = ((int)e.th32ParentProcessID, e.szExeFile); }
                    while (Process32NextW(snap, ref e));
                }
            }
            finally { CloseHandle(snap); }
        }
        _map = map;
        _stamp = DateTime.Now;
    }
}
