# 本地验证记录

日期：2026-12-27。环境：Windows 10.0.26300 x64，系统自带 `csc.exe` 14.8.10001.0，Node.js v24.22.0。

## 已执行的验证

### 1. 自动自测

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test.ps1
```

结果：`SUMMARY checks=130 failures=0`，随后 9 个 PAC 用例经 Node.js 实际执行通过，打包后的 `warp-plus.exe` 校验返回 `warp_verify=ok`。

覆盖内容：

- GitHub 域名匹配与 PAC 文本；Node.js 执行 `FindProxyForURL`，验证 GitHub 子域、大小写/末尾点、`notgithub.com`、`github.com.evil.test`、普通网站
- v2 备份序列化/解析、损坏格式、v1 旧备份兼容
- PAC 应用：不覆盖静态代理字段；临时关闭并恢复 `AutoDetect`；已有 PAC、已有手动代理冲突；用户中途修改其他代理字段立即释放 PAC；崩溃恢复；备份丢失/损坏；v1.0.0 残留静态代理修复
- 重启策略、日志轮转/脱敏/级别、进程身份（PID + 路径 + 启动时间）校验，错误路径不会杀子进程
- 本地 HTTP 代理：PAC 文本服务（origin-form）、`Proxy-Authorization` 不转发、直连转发、`CONNECT` 双向转发、并发上限返回 503、健康哨兵在满并发时仍返回 200
- 假 SOCKS5 服务下的 WARP 路由转发、真实目标和端口传递、失败分类和 5xx 返回
- 固定版本 pin 解析；非官方 URL 和短哈希被拒绝

### 2. 打包与完整性

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\build.ps1 -Package -WarpArchive <已下载的官方 v1.2.6 zip>
```

结果：生成 `dist\GitHub-Control-win-x64.zip` 和 `dist\SHA256SUMS.txt`。压缩包内包含两个程序、`warp-plus.exe`、依赖 pin、第三方声明/许可证、README 和 LICENSE；`SHA256SUMS.txt` 中的四项哈希全部重新核对通过。

官方发布资产信息来自 `bepass-org/warp-plus` 的 GitHub Releases API（v1.2.6，2025-06-04 发布）：

- zip SHA-256：`ef7b1f9b9b019d0518eee08bd160ef89ee8401df448d5ed3c6a47de0ff28280c`
- 解压后的 `warp-plus.exe` SHA-256：`ffe76f545317e7e511c9b1723d935f0c0dca6d355403e30101720f1a5882c47c`

### 3. 真实 WARP / GitHub 测试

用打包后的 `warp-plus.exe` 在测试 SOCKS 端口 18096 启动（不修改注册表）：

```powershell
.\tests\bin\SelfTest.exe --live-warp .\dist\warp-plus.exe .\dist\dependencies\warp-plus.txt .\tests\bin\live-test 18096
```

结果：

- `warp_start=True`，启动端点 `162.159.192.1:2408`，约 8 秒后 SOCKS 端口可用
- WARP 隧道探测：`ok`，约 7–10 ms
- 经 WARP 的 GitHub 探测：`HTTP 200`，约 2.4–2.9 秒（TLS 握手约 1.8–2.0 秒）
- 实际本地代理请求 `GET http://github.com/`：`HTTP/1.1 301 Moved Permanently`，经真实 WARP 路由

### 4. `--restore` 空操作测试

把发布包复制到临时目录，在当前注册表本来没有本程序 PAC 的情况下运行 `GitHubProxy.exe --restore`：退出码 0，日志记录 `result=NothingToRestore`；`ProxyEnable/ProxyServer/ProxyOverride/AutoConfigURL/AutoDetect` 前后完全一致。

## 验证中发现并修正的问题

1. **PAC 不能从 `file://` 加载**：Chrome 79+/Edge 不支持 `file://` PAC。改为由本地 HTTP 代理的 `http://127.0.0.1:18086/github-control.pac` 提供 PAC，并在 `AutoConfigURL` 中指向它；PAC 请求不占上游并发名额，也不依赖 WARP 就绪。
2. **WPAD 会先于自定义 PAC**：Chromium 在 `AutoDetect=1` 时先尝试 WPAD，再尝试自定义 PAC。现在应用 PAC 时临时把 `AutoDetect` 设为 0，退出时按备份恢复；用户中途重新开启自动检测会触发释放 PAC。
3. **warp-plus 自带连通性门槛**：官方默认的 Cloudflare connectivity URL 在本次网络经 WARP 返回 `context deadline exceeded`，warp-plus 因此不开放 SOCKS 端口；改用原项目的 `http://www.msftconnecttest.com/connecttest.txt` 后成功。该地址只作为 warp-plus 的就绪门槛，GitHub 可达性仍由独立的 WARP 和 GitHub TLS 探测确认。
4. **缓存目录**：启动前创建 `cache\primary`，避免首次运行时的目录缺失路径错误。

## 参考实现

- Chromium 代理文档：<https://chromium.googlesource.com/chromium/src/+/main/net/docs/proxy.md>（PAC 直接获取、加载限制、失败回退）
- Chromium `proxy_config_service_win.cc`、`pac_file_decider.cc`（读取 WinINET 配置、WPAD 与自定义 PAC 的尝试顺序）
- Eric Lawrence，*Debugging Proxy Configuration Scripts in the new Edge*：<https://textslashplain.com/2020/03/25/debugging-proxy-configuration-scripts-in-the-new-edge/>（Chrome/Edge 不支持 `file://` PAC）
- v2rayN `ProxySettingWindows.cs`：<https://github.com/2dust/v2rayN/blob/master/v2rayN/ServiceLib/Handler/SysProxy/ProxySettingWindows.cs>（通过 WinINET 设置和刷新系统代理；本项目选择在已有手动代理或 PAC 时直接让步，避免覆盖其他代理软件）

## 尚未在本机实测

- 为避免改动当前机器的真实系统代理，没有在本机执行完整的“写入 HKCU → 浏览器按 PAC 上网 → 退出恢复”端到端流程。PAC 文本、HTTP 服务、冲突/恢复状态机和真实 WARP 分别已测；发布前仍建议在一台测试机上用 Chrome/Edge 实际打开 GitHub 和普通网站验收。
- 未在本机运行 GitHub Actions 工作流（只验证了本地同款构建和打包命令）。
- 本次提交未修改 `.github/workflows/build.yml`（提交令牌缺少 `workflow` 权限）；后续 CI 改动已把 `SHA256SUMS.txt` 纳入构建产物与 Release 附件，并新增自测步骤，本地 `build.ps1 -Package` 生成校验文件的逻辑未变。
- 未实际执行“删除 `warp-plus.exe` 后由运行期自动下载”的慢速网络路径；固定归档下载、zip/exe 双重哈希校验和安装后校验已通过构建脚本与 `--verify-warp` 测试。
- 看门狗完整循环的进程杀灭/重启集成未做破坏性实测；重启策略、身份校验与 PID/路径/启动时间匹配已有自测覆盖。

## 2026-12-31 托盘模式（`feat/tray-mode`）

环境：Windows，使用系统自带 `csc.exe`（.NET Framework 4.x）；当天在当前 PowerShell 环境中没有找到 Node.js，因此 `scripts/test.ps1` 跳过了 PAC 的 Node.js 实际执行用例，C# 侧的 PAC 字符串断言仍已执行。

- **自动自测**：在当前检出上运行 `powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test.ps1`，结果 `SUMMARY checks=145 failures=0`。相比 2026-12-27 的 130 项，新增 15 项托盘状态文案、通知提示长度和启动/停止按钮可用条件测试；打包后的 `warp-plus.exe` 校验仍返回 `warp_verify=ok`。
- **隔离构建**：把 `src/`、`scripts/`、`dependencies/`、`licenses/`、`docs/`、README、LICENSE 和 THIRD-PARTY-NOTICES 复制到临时目录后运行 `scripts\build.ps1`（不覆盖当前目录的 `dist\`）：退出码 0，生成 `GitHubProxy.exe`（116736 字节）和 `Watchdog.exe`（94720 字节），编译无警告。构建过程不运行已经存在的 `D:\GitHubProxy` 部署。
- **托盘启动冒烟**：在临时构建目录执行 `GitHubProxy.exe --tray`，3 秒后进程仍存活；临时目录 `logs\manager.log` 记录 `event=tray_started pid=13148`。测试随后只结束了这个临时进程；当前机器原有的 `GitHubProxy.exe`（pid 13400）、`Watchdog.exe`（pid 4820）和 `warp-plus.exe`（pid 17488）仍在运行，未被该测试触碰。
- **未做破坏性实测**：为了避免改动当前机器的真实系统代理，没有在真实桌面点击托盘菜单执行“启动代理 → 写 PAC → 打开 GitHub → 停止/退出恢复”的端到端流程；托盘菜单动作只做了进程启动冒烟和独立状态文案单测。`--tray` 不会自动启动 `Watchdog.exe`，也没有实现开机自启或延迟看板。
