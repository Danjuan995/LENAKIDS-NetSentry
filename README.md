# LENAKIDS-NetSentry

> 常驻任务栏的 Windows 网络流量监控工具：**按进程**统计上下行流量，揪出在后台偷偷上传、
> 拖慢网速的软件，并可一键禁止其联网。纯本地运行，不联网上传任何数据。

**📖 [图文使用说明（推荐先看这个）](https://danjuan995.github.io/LENAKIDS-NetSentry/)** ·
**⬇️ [前往下载](https://github.com/Danjuan995/LENAKIDS-NetSentry/releases/latest)**

---

## 下载

到 [Releases](https://github.com/Danjuan995/LENAKIDS-NetSentry/releases/latest) 下载，两种任选：

| 版本 | 文件 | 大小 | 适用 |
|---|---|---|---|
| **独立版**（推荐） | `LENAKIDS-NetSentry-standalone.zip` | 约 70 MB | 解压双击即用，**无需安装任何运行时** |
| 精简版 | `LENAKIDS-NetSentry-framework.zip` | 约 16 MB | 体积小，但需先装 [.NET 8 桌面运行时](https://dotnet.microsoft.com/download/dotnet/8.0) |

> 运行时会弹出管理员授权，点「是」即可。**必须管理员权限**：按进程统计流量依赖 ETW 内核会话，
> 这是 Windows 的硬性要求（任务管理器的网络统计也是同一机制）。

## 它解决什么问题

网速莫名变慢，但任务管理器只告诉你"网络繁忙"，看不出是哪个软件在吃带宽——尤其是那些
在后台占用**上传**带宽做 P2P 分发的客户端。本工具精确到每个进程统计收发字节，
并把进程名翻译成认得出的软件名（如 `QQLiveService（腾讯视频）`），谁在偷跑一眼可见。

## 功能

- **常驻托盘**，平时无感（图标：灰=空闲，绿蓝=有流量，红=预警中），后台内存约 8 MB
- **实时监控**：速率曲线，周期可切 10分钟 / 30分钟 / 1小时 / 6小时 / 24小时 / 7天；
  单击某进程只看它自己的曲线
- **历史统计**：范围（今天/2天/7天/30天/90天 或**自定义起止日期**）×
  颗粒度（按分钟/按小时/按天）自由组合；**单击图表可逐级下钻**
  （按天→那天各小时→那小时每分钟），用于定位"每天固定时段上传"这类规律
- **区分「外网」与「直连」**（对接 Clash / mihomo）：自动识别当前是**系统代理**还是
  **TUN 虚拟网卡**模式，并按软件拆分"走代理节点（消耗机场流量）"与"直连"两部分。
  列表含外网的累计量与实时速率，两个页面的图表都可一键切换「全部 / 仅外网」。
  代理进程本身的转发流量会从总量中排除，避免与被转发的应用重复计算
- **进程自动备注**：显示为「进程名（所属软件）」，识别顺序为
  内置常见软件字典 → exe 版本信息 → 沿父进程链向上追溯
- **一键禁止联网**：基于 Windows 防火墙规则，重启仍有效，带勾选式二级确认防误触；
  关键系统进程受保护不可禁
- **三份名单**：已禁网 / 黑名单（重点盯防）/ 白名单（正常业务，完全不再预警）
- **三条预警规则**，触发时弹系统通知并记录日志
- **列表操作**：列宽可拖、表头可排序（▲▼）、按状态多选筛选
- **开机静默自启**：托盘右键勾选即可，之后开机自动运行且不再弹 UAC

## 外网流量统计（配合 Clash 使用）

用了代理后，所有软件的流量都要经过代理程序转发，会带来两个问题——本工具都做了处理：

**问题一：重复计算。** 应用自己算一次、代理程序转发时又算一次，总量接近翻倍。
本工具会识别代理进程（`RelayProcesses`，已内置 clash / mihomo / v2ray / xray / sing-box 等），
把它的转发流量**从总量中排除**，列表里仍单独显示，标记为 🔀「转发」。

**问题二：分不清哪些流量真正消耗了机场流量。** 本工具通过 Clash 的本地接口，
按软件拆分出「走代理节点（外网）」与「直连」两部分，前者才是计费流量。

| 显示位置 | 内容 |
|---|---|
| 实时监控 · 列表 | 外网上行/下行的**累计量**与**实时速率**，可排序 |
| 实时监控 · 图表 | 右上角切换「全部 / 仅外网」，配合周期看外网流量的时间分布 |
| 历史统计 · 图表 | 同样可切换「全部 / 仅外网」，支持范围 × 颗粒度 × 下钻 |
| 历史统计 · 排行 | 各软件在所选区间的外网上行/下行 |

**两种代理模式都支持**：

- **系统代理**：应用连本机回环端口（如 `127.0.0.1:7897`），源端口未被改写，进程定位最直接
- **TUN 虚拟网卡**：应用直连真实 IP，由系统在 IP 层路由进虚拟网卡

> **自动配置**：TUN 模式下 mihomo 默认不报告连接所属进程（`find-process-mode: strict`），
> 拆分就无从谈起。本工具启动时会自动把它设为 `always`——既通过接口热生效（不用重启 Clash），
> 也写入 Clash Verge 的全局扩展配置 `Merge.yaml`（重启后依然有效，订阅更新不会覆盖）。
> 首次修改前会自动备份为 `Merge.yaml.netsentry-backup`。不想要这个行为，
> 把 config.json 里的 `EnableClashSplit` 设为 `false` 即可。

**已知限制**：

- 接口只能读到"当前活动连接"，两次轮询（2 秒）之间开完就关的短连接会漏掉，
  外网统计会略低于真实值。视频、下载这类长连接不受影响
- 刚开启时，**已经建立的老连接不会追溯**，需等连接自然轮换后才逐步覆盖
- 外网拆分依赖 Clash 系客户端；用其它代理工具的机器会自动退回到"总量去重"模式

## 预警规则

| 规则 | 默认触发条件 | 配置项 |
|---|---|---|
| 上传速率过高 | 任一进程上行 > 2 Mbps 且持续 10 秒 | `UploadRateThresholdMbps` / `UploadSustainSeconds` |
| 黑名单点名 | 名单内进程上行 > 100 KB/s | `BlacklistProcesses` / `BlacklistMinUploadKBps` |
| 当日上传超量 | 某进程当天累计上行 > 1 GB | `DailyUploadQuotaGB` |

同一进程同一规则有 10 分钟冷却（`AlertCooldownMinutes`）防刷屏；
**白名单内进程豁免全部规则**。配置文件在 `%APPDATA%\NetSentry\config.json`
（托盘右键可直接打开），改完重启生效。

## 数据存放

全部在本机 `%APPDATA%\NetSentry\`，不上传、不联网：

- `config.json` — 阈值与黑白名单
- `alerts.log` — 预警历史
- `blocked.json` — 禁网名单（对应防火墙规则 `NetSentry-Block-进程名`）
- `history\` — 流量历史，分三级存放：

| 级别 | 文件 | 实测体积 | 保留 |
|---|---|---|---|
| 分钟级 | `min-yyyy-MM-dd.bin` | 约 140 KB/天（稀疏二进制 + 变长整数，约 10.5 字节/格） | 默认 **365 天**，自动清理 |
| 外网分钟级 | `proxymin-yyyy-MM-dd.bin` | 同上量级（只含走代理节点的部分） | 同分钟级 |
| 小时级 | `hourly-yyyy-MM-dd.json` | 约 14 KB/天 | 长期保留（约 5 MB/年） |
| 天级 | `yyyy-MM-dd.json` | 约 5 KB/天 | 长期保留（约 1.8 MB/年） |

保留一年总占用约 **58 MB**。保留期由 `MinuteRetentionDays` 控制，过期数据自动删除。

## 资源占用（实测）

| 状态 | 内存 |
|---|---|
| 静默后台（窗口关闭，常态） | **8.2 MB** |
| 打开窗口查看数据时 | 64.4 MB |

CPU 长期在 0% 附近。后台空闲时会把工作集交还系统，窗口重新打开时自动恢复。

## 从源码构建

需要 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)：

```powershell
# 精简版（需目标机器装有 .NET 8 桌面运行时）
dotnet publish NetSentry.csproj -c Release -o publish --self-contained false

# 独立版（单文件，免运行时）
dotnet publish NetSentry.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -o publish-standalone
```

## 技术说明与已知限制

- 数据来源：ETW `Microsoft-Windows-Kernel-Network` 内核事件（TraceEvent 库），
  每个 TCP/UDP 收发事件自带进程 ID 与字节数，精确且无需安装驱动或抓包组件
- 统计的是**传输层载荷字节**，与网卡计数器相比略小（不含以太网/IP 头），
  用于判断"谁在占用带宽"完全够用
- Windows 更新的 P2P 上传（传递优化）运行在 `svchost` 内，无法按进程名区分。
  如需关闭：设置 → Windows 更新 → 传递优化 → 关闭"允许从其他电脑下载"
- 进程退出后 PID 被短时间复用时，极小概率把流量记到旧进程名下（10 分钟内自动清理）
- 分钟级历史从**首次运行本程序**起才开始积累，之前的时段只能按小时/按天查看
- 仅支持 Windows 10 / 11 x64

## 许可证

[MIT](LICENSE)
