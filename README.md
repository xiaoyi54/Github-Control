# GitHub-Control（GitHub 连接助手）

> 让 GitHub 在国内网络环境下也能稳定打开的 Windows 小工具。

## 项目背景

GitHub-Control 由 [xiaoyi54](https://github.com/xiaoyi54) 创建。v1.0.0 收到的主要反馈是：打开 GitHub 较慢、偶尔加载失败、其他网页也会受影响，以及看门狗和系统代理恢复不够可靠。

当前 `main` 分支（待发布）针对这些问题重构了代理分流、系统代理管理、网络转发、健康检查和进程管理。程序仍然很小，不引入任何运行时第三方库；只有隧道客户端 `warp-plus` 是独立下载并校验的第三方程序。

原作者联系邮箱：<wuyue201028@qq.com>。发现问题欢迎提 Issue 或邮件反馈。

## 它现在怎么工作

```text
浏览器
  │  读取系统 PAC（http://127.0.0.1:18086/github-control.pac）
  │
  ├─ github.com 等 11 个域名后缀 ──▶ 127.0.0.1:18086（GitHubProxy.exe）
  │                                      │
  │                                      └─ SOCKS5 127.0.0.1:8086（warp-plus.exe）──▶ WARP ──▶ GitHub
  │
  └─ 其他网站 ──▶ DIRECT（不经过本地代理）
```

- 系统代理只改当前用户的 `AutoConfigURL`（必要时临时关闭 `AutoDetect`），指向 `http://127.0.0.1:18086/github-control.pac`，由本地 HTTP 代理提供 PAC 文本。Chromium 内核的 Chrome/Edge 不允许从 `file://` 加载 PAC，因此不能写成本地文件 URL。即使隧道未就绪，这个本地地址也会先启动并能返回 PAC。
- GitHub 相关域名返回 `PROXY 127.0.0.1:18086; DIRECT`（先走本地代理，本地代理不可用时浏览器会回退直连）；其他域名一律 `DIRECT`。
- 本地代理仍兼容没有启用 PAC 的程序，可以手动设置 HTTP 代理 `127.0.0.1:18086`。
- 只监听回环地址，不向局域网开放，也不需要管理员权限。

## 主要改进

### 1. PAC 分流与系统代理恢复

- 启动前备份 `ProxyEnable`、`ProxyServer`、`ProxyOverride`、`AutoConfigURL`、`AutoDetect`；v1.0.0 留下的备份也能读取。
- 本版本只写 `AutoConfigURL`；若“自动检测设置”（`AutoDetect=1`）开启，会在使用 PAC 期间临时关闭它，避免 Chromium 先走 WPAD 而绕过自定义 PAC。退出时只撤销本程序写入的 PAC、按备份恢复自动检测，不整段清空用户的代理设置或静态代理字段。
- 如果检测到用户已有 PAC，或已启用手动代理（`ProxyEnable=1` 且 `ProxyServer` 非空），**不会覆盖**，而是在控制台和日志中提示。关闭已有代理后再启动即可。
- 运行期间定期检查代理字段；发现用户在 Windows 设置里改了网络代理，会立即释放本程序的 PAC 并退出托管，退出时也不再改回。
- 备份文件丢失时不会清空用户代理字段：只移除本程序的 `AutoConfigURL`；由于原始 `AutoDetect` 值已不可知，临时关闭的自动检测会保持关闭，需要时请在 Windows 设置里手动重新开启。备份文件损坏时拒绝新的改动（若当前 PAC 已是本程序写入的，退出时仍只撤销自己的 PAC）。
- `GitHubProxy.exe --restore` 会通知正在运行的主程序退出，等它释放后再恢复；同时阻止看门狗把主程序重新拉起。旧版 v1.0.0 主程序不响应停止通知，请先手动关闭旧版再执行。
- 如果升级前 v1.0.0 异常退出并把静态代理留在 `127.0.0.1:18086`，启动时会根据旧备份修复一次。

### 2. 异步转发与资源控制

- 用 `async/await` 和异步 Socket/NetworkStream 重写 HTTP 代理转发，不再为每条连接额外创建一个线程。
- 最多同时建立 256 条上游连接；超出时返回 `503`。本机健康检查不受此上限影响。
- 使用可复用缓冲区池（16 KB）；缓冲区归还时清零，池有容量上限。
- 空闲 120 秒的连接自动回收；单向结束后保留 10 秒半关闭宽限，再强制关闭。
- 请求头读取超时 10 秒，单次客户端读写超时 10 秒。

### 3. 超时、重试与阶段耗时

- WARP 路由：连接总预算 12 秒，最多尝试 3 次，指数退避 250 ms / 500 ms；单次尝试不超过 5 秒，受总预算约束。
- 直连路由：总预算 8 秒，按解析出的地址逐个尝试。
- 临时性网络错误和 SOCKS5 握手失败才重试；取消、进程退出会立即中止等待。
- 连接日志记录路由、目标主机/端口、DNS、TCP、SOCKS5 耗时、总耗时和尝试次数；失败日志带阶段、分类和耗时。
- 超时返回 `504`，其他上游失败返回 `502`，不再让浏览器干等几十秒。

### 4. 分层健康检查与常驻看门狗

- **主程序进程**：看门狗通过 PID、可执行文件路径和启动时间验证主程序身份。
- **本地代理**：看门狗通过仅在本机回环使用的健康请求 `GET http://github-control.invalid/__health` 检查 HTTP 代理是否能正常处理请求。
- **WARP 隧道**：主程序每 15 秒经 SOCKS5 探测 `one.one.one.one:443`。
- **GitHub 可达性**：WARP 探测通过后，再经 WARP 做 `github.com:443` 的 TLS 握手并发送 `HEAD /`，校验证书和 HTTP 状态码。
- 连续 3 次 WARP 探测失败才会重启隧道；WARP 正常但 GitHub 连续失败 6 次才换接入点。WARP 进程退出会更快触发重启。
- 重启受限：10 分钟内最多 5 次，秒级起步的指数冷却（最高 60 秒），超限后暂停 5 分钟，避免无限重启和日志刷屏。
- `Watchdog.exe` 现在是常驻循环：正常情况下每 2 秒检查，不再“健康一次就退出”。
- 看门狗只杀通过身份校验的主程序；管理器只杀自己启动并记录过身份的 `warp-plus.exe`。不再按进程名或端口占用情况杀进程。
- 用 `--restore` 或在主程序窗口按 `Ctrl+C` 属于主动停止：会写入停止标记，看门狗随之退出。主程序崩溃（或看门狗检测到本机代理无响应）才会触发自动重启。

### 5. 第三方依赖与发布完整性

- `warp-plus` 固定为 v1.2.6，不再使用 `releases/latest`。版本、下载地址和两个 SHA-256 写在 [`dependencies/warp-plus.txt`](dependencies/warp-plus.txt)。
- 归档 SHA-256 来自官方 Release 资产摘要，`warp-plus.exe` 的 SHA-256 从校验通过的归档中算出。下载后先校验压缩包，再校验解压出的可执行文件；任何一步不匹配都不执行。
- 发布包包含 `THIRD-PARTY-NOTICES.md` 与 `licenses/warp-plus-LICENSE`。
- `build.ps1 -Package` 生成 `GitHub-Control-win-x64.zip` 和 `dist/SHA256SUMS.txt`；可用 `Get-FileHash -Algorithm SHA256` 核对下载的包。
- 回滚第三方版本时，修改 pin 文件中的版本、URL 和两个 SHA-256 后重新执行 `-Package` 并实测；不要改回 `latest`。

### 6. 日志

- 管理器和看门狗分别写 `logs/manager.log`、`logs/watchdog.log`，单文件 5 MB，保留 3 个轮转文件。
- 关键事件结构化记录，例如 `proxy_apply`、`proxy_restore`、`connect_ok`、`connect_attempt_failed`、`health_warp`、`health_github`、`stats`。
- 每分钟输出一次汇总：活跃/总连接数、成功/失败数、成功率、拒绝数、WARP/直连成功数、流量字节数、健康状态、重启次数、工作集内存、CPU 累计及增量占比、失败分类。
- 日志会对 URL 查询串、URL 中的用户名密码、`token/password/authorization/key=` 以及 Bearer 凭据做脱敏。仍建议分享日志前自己检查一遍。

### 7. 系统托盘入口

- `GitHubProxy.exe --tray` 是同一个程序的可选托盘入口，不引入新的运行时依赖，也不改变代理、PAC 和看门狗的实现。
- 通知区域图标每 2 秒显示一次状态：代理是否运行、本地代理是否健康、系统 PAC 是否仍指向本程序；状态文字和按钮可用状态由独立的无界面单元覆盖。
- 右键菜单可启动代理（后台启动主程序）、停止代理并恢复系统代理、单独恢复系统代理、打开日志目录，以及退出。退出前会先执行恢复流程；如果主程序仍运行或本程序写入的 PAC 仍生效，图标会保留并提示失败，避免用户失去恢复入口。
- 右键菜单的“查看实时延迟看板”（或双击托盘图标）会打开实时延迟看板：每 3 秒采样一次本地代理健康检查、WARP 隧道 TCP 握手、经隧道访问 GitHub 的耗时，用卡片和折线图显示最近 120 次采样，并统计平均值、最高值和成功率。看板只在打开时采样，关闭后不额外探测；采样历史写入 `runtime\latency-history.tsv`，下次打开会恢复最近 15 分钟内的记录。
- 看板右上角的“一键诊断并导出”会立即执行一次实时探测并检查主程序进程、看门狗、系统 PAC、本地代理、WARP 隧道与 GitHub 访问，然后在程序目录的 `exports\` 下生成 `GitHub-Control-diagnostic-<时间>.zip` 并在资源管理器中选中。诊断包包含 `report.txt`（结论、逐项检查、实时延迟、延迟统计、注册表当前值）、`system-proxy.txt`、`runtime.txt`、最近的 `latency-history.tsv` 以及 `logs\manager.log` / `logs\watchdog.log`（存在时）。URL 凭据、查询串、令牌和系统代理里的用户名密码会自动脱敏，但日志仍可能包含访问过的域名和本机路径，分享前请自行检查。
- 托盘模式**不会自动启动看门狗**，需要常驻兜底时仍按下面的说明手动启动 `Watchdog.exe`；`--restore` 或托盘里的停止/退出会写入主动停止标记，看门狗看到后退出。

## 本次未包含

- 不支持局域网共享代理、HTTPS 中间人解密、游戏客户端/UDP 代理。
- 依赖 `warp-plus` v1.2.6 的 SOCKS5 实现，只固定并验证了这个版本；没有做跨版本自动升级测试。

## 使用方法

### 直接使用发布包（推荐）

1. 打开仓库右侧的 **Releases**，下载 `GitHub-Control-win-x64.zip` 和 `SHA256SUMS.txt`，用校验文件核对压缩包的 SHA-256 后再解压。
2. 解压到一个不含中文和空格的目录，例如 `D:\GitHubProxy`。目录中应包含 `GitHubProxy.exe`、`Watchdog.exe`、`warp-plus.exe`、`dependencies\`、`licenses\` 和 `README.md`。
3. 如果 Windows 里已经启用了手动代理或第三方 PAC，先在 **设置 → 网络和 Internet → 代理** 中关闭，再启动本程序。
4. 双击 `GitHubProxy.exe`，窗口出现后不要关。看到日志写入 `logs\manager.log` 且 `event=proxy_apply result=ok` 后，用浏览器打开 <https://github.com>。
5. 需要常驻兜底时再双击 `Watchdog.exe`；它会常驻并在主程序异常时重启主程序。

> 发布包已经内置校验通过的 `warp-plus.exe`。如果从源码编译且没有带 `-Package`，首次启动会从固定的官方地址下载 v1.2.6 并校验哈希，网络慢时需要等待。

### 托盘模式（可选）

在程序目录打开 PowerShell，运行：

```powershell
.\GitHubProxy.exe --tray
```

程序会隐藏控制台窗口并显示通知区域图标；如果图标没有直接显示，请点任务栏的“显示隐藏的图标”查看。右键菜单的“启动代理”等价于直接启动主程序，只是主程序窗口保持隐藏；状态正常时会显示“运行中 · 代理正常，PAC 已启用”。同一时间只允许一个托盘实例。`--tray` 不写入开机启动项，需要开机自启时请自行把带 `--tray` 参数的快捷方式放入 Windows 的“启动”文件夹。

### 停止与恢复

首选：

```powershell
.\GitHubProxy.exe --restore
```

它会尝试停止正在运行的主程序（最多等 10 秒），然后撤销本程序写入的 PAC 并恢复临时关闭的自动检测；如果主程序没有响应，会明确报错而不会在后台继续改回代理。看门狗看到停止标记后会退出。

也可以在主程序窗口按 `Ctrl+C`：主程序会恢复 PAC 并退出，看门狗随之退出。直接在任务管理器结束主程序会被当作异常退出，看门狗会尝试重启它；此时先结束看门狗或运行 `--restore`。

如果使用托盘模式，右键图标选择“停止代理并恢复系统代理”或“退出（恢复系统代理后退出）”。即使状态栏仍显示异常，退出也会先尝试恢复；恢复失败时图标会保留并提示查看 `logs\manager.log`。

### 自己从源码编译

需要 Windows 10/11、系统自带的 .NET Framework 4.x 编译器（`csc.exe`）和 PowerShell 5.1 及以上。不需要 Visual Studio 或 .NET SDK。

```powershell
# 只编译两个程序
powershell -ExecutionPolicy Bypass -File scripts\build.ps1

# 下载固定版本 warp-plus、校验并打发布包
powershell -ExecutionPolicy Bypass -File scripts\build.ps1 -Package

# 已有校验过的压缩包时可离线打包（仍会核对 SHA-256）
powershell -ExecutionPolicy Bypass -File scripts\build.ps1 -Package -WarpArchive D:\downloads\warp-plus_windows-amd64.zip
```

输出在 `dist\`：

- `GitHubProxy.exe`：主程序（本地 HTTP 代理 + PAC/系统代理 + WARP 管理）
- `Watchdog.exe`：常驻看门狗
- `GitHub-Control-win-x64.zip`：发布包（仅 `-Package`）
- `SHA256SUMS.txt`：发布包和各可执行文件的 SHA-256（仅 `-Package`）

### 自测

```powershell
powershell -ExecutionPolicy Bypass -File scripts\test.ps1
```

自测不修改系统代理、不写用户注册表代理项，使用临时回环端口和假上游/假 SOCKS 服务测试：

- 域名路由与 PAC 文本；装有 Node.js 时还会实际执行 PAC 的 `FindProxyForURL`
- 备份序列化、损坏/丢失处理、原有 PAC 和手动代理冲突、用户修改检测、崩溃恢复、v1.0.0 残留修复
- 重启策略、日志轮转与脱敏、进程身份校验
- HTTP 正向代理、`CONNECT` 转发、SOCKS5 路由、并发上限、健康探针、失败返回码
- 打包后的 `warp-plus.exe` 哈希校验
- 托盘状态文案、通知提示长度，以及启动/停止按钮的可用条件
- 延迟采样记录的文件读写、统计与展示文案；诊断检查项、脱敏报告，以及诊断压缩包的内容与重名处理

可选的真实隧道测试（会启动 `warp-plus` 到测试 SOCKS 端口，不修改系统代理）：

```powershell
$work = '.\tests\bin\live-test'
.\tests\bin\SelfTest.exe --live-warp .\dist\warp-plus.exe .\dist\dependencies\warp-plus.txt $work 18096
```

脚本会逐项打印 `PASS/FAIL` 和 `SUMMARY`。

本次本地验证的项目、参考实现和未覆盖项记录在 [`docs/VERIFICATION.md`](docs/VERIFICATION.md)。

### 命令行参数

| 命令 | 作用 |
| --- | --- |
| `GitHubProxy.exe` | 启动主程序（默认） |
| `GitHubProxy.exe --tray` | 启动通知区域托盘入口（不自动启动看门狗） |
| `GitHubProxy.exe --restore` | 停止正在运行的主程序并恢复本程序写入的 PAC |
| `Watchdog.exe` | 常驻监控主程序；异常时按冷却和次数上限重启 |

`--watchdog-child` 是看门狗内部拉起主程序时使用的参数，普通用户不需要传。

## 目录结构

```text
GitHub-Control/
├─ src/
│  ├─ GitHubProxy.cs      主循环：启动顺序、PAC 应用、健康检查、退出恢复
│  ├─ ProxyCore.cs        HTTP 代理、异步转发、SOCKS5、直连、健康探针
│  ├─ SystemProxy.cs      PAC 备份/应用/恢复、注册表和防冲突逻辑
│  ├─ WarpRuntime.cs      warp-plus 固定版本校验、进程身份与启动管理
│  ├─ AppLog.cs           轮转日志、分级与脱敏
│  ├─ AppPaths.cs         安装目录与运行期路径
│  ├─ Tray.cs             可选托盘入口（启动/停止/状态/恢复）
│  ├─ Dashboard.cs        实时延迟看板窗口（卡片、折线图、一键诊断按钮）
│  ├─ LatencyTelemetry.cs 延迟采样、统计、历史文件与展示文案
│  ├─ Diagnostics.cs      诊断采集、检查项、脱敏报告与压缩包导出
│  └─ Watchdog.cs         常驻看门狗
├─ tests/
│  └─ SelfTest.cs         自测与可选的真实隧道测试
├─ docs/
│  └─ VERIFICATION.md     本地验证记录、设计参考与未覆盖项
├─ scripts/
│  ├─ build.ps1           编译、固定依赖下载校验、打包与校验文件
│  └─ test.ps1            编译并运行自测
├─ dependencies/
│  └─ warp-plus.txt       第三方依赖版本、URL、SHA-256 锁定
├─ licenses/
│  └─ warp-plus-LICENSE   warp-plus 的 MIT 许可证
├─ .github/workflows/build.yml
├─ THIRD-PARTY-NOTICES.md
├─ LICENSE
├─ .gitignore
└─ README.md
```

## 运行期文件

| 路径 | 说明 |
| --- | --- |
| `logs\manager.log` | 主程序与托盘入口的结构化日志（自动轮转） |
| `logs\watchdog.log` | 看门狗日志（自动轮转） |
| `proxy-backup.txt` | 启动前的代理配置备份（v2 格式，兼容 v1）；恢复后删除 |
| `runtime\manager.pid`、`runtime\warp.pid` | 带路径和启动时间的进程身份记录 |
| `runtime\user-stopped.flag` | 主动停止标记；看门狗据此避免自动重启 |
| `runtime\latency-history.tsv` | 最近 120 次延迟采样（打开看板时写入，最多恢复 15 分钟内的记录） |
| `cache\primary\wgcf-identity.json` | `warp-plus` 的免费 WARP 设备身份缓存（由它自己生成） |
| `exports\GitHub-Control-diagnostic-*.zip` | 一键诊断导出的诊断包（可能含脱敏后的日志，分享前请检查） |

## 常见问题

**Q：启动后提示“已有 PAC / 手动代理”，没有生效？**

这是有意的保护。先在 Windows 代理设置里关闭已有手动代理或自动配置脚本，再重新启动本程序。如果关闭后程序还在运行，它会在 30 秒内自动重试应用 PAC。

**Q：以前打开别的网页会卡，现在还会吗？**

普通域名在 PAC 里直接返回 `DIRECT`，不经本地代理；即使本地代理退出或卡住，也只会影响 GitHub 系域名（且浏览器会回退直连）。同时本版本不再每分钟重写系统代理，也不会覆盖你后来手动改的设置。

**Q：为什么“安全吗”里还留着第三方程序？**

`warp-plus.exe` 是可选的隧道组件，不是本项目源码。现在版本与哈希都被锁定，下载/替换前后都会校验；发布包和第三方许可证一起分发。请只使用官方 Release 或本项目发布包，不要用来源不明的同名程序。

**Q：怎么彻底关闭？**

先运行 `GitHubProxy.exe --restore`，再确认 `Watchdog.exe`、`GitHubProxy.exe`、`warp-plus.exe` 都已退出。正常情况下恢复命令会通知前两个进程退出并清理本程序自己启动的 `warp-plus.exe`。使用托盘时也可以在图标菜单里停止并退出，但要完全关闭仍需确认看门狗没有单独运行。

**Q：我在用 Windows 7 / 旧版 .NET 可以吗？**

当前代码按 Windows 10/11 + .NET Framework 4.x 构建和测试，Windows 7 没有实测。看门狗的停止事件、异步 TLS 等依赖较新的 .NET Framework 行为；如果系统太旧，建议升级或自行验证后再用。

**Q：`--restore` 说主程序没退出？**

可能是旧版 v1.0.0 主程序还在运行（它不响应停止事件），或者主程序正在执行无法中断的依赖下载。先关闭旧版或等下载结束后重试；恢复命令在拿不到锁时不会继续改系统代理。

## 许可证与第三方声明

本项目以 [MIT License](LICENSE) 开源。

`warp-plus` v1.2.6 是独立第三方程序，采用 MIT 许可证，详见 [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md) 和 [`licenses/warp-plus-LICENSE`](licenses/warp-plus-LICENSE)。
