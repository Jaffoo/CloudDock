# CloudDock — WebDAV 本地磁盘

<p align="center">
  <img src="Assets/logo.png" alt="CloudDock" width="160" />
</p>
 
<p align="center">
  <b>把 WebDAV 挂载成真正的本地磁盘</b><br/>
  纯 C# · AwAUI 0.3 · Shadcn + Tailwind v4 · WinFsp · NativeAOT-friendly
</p>

<p align="center">
  <a href="LICENSE"><img alt="License: MIT" src="https://img.shields.io/badge/license-MIT-blue.svg" /></a>
  <img alt=".NET" src="https://img.shields.io/badge/.NET-10-512BD4.svg" />
  <img alt="AwAUI" src="https://img.shields.io/badge/AwAUI-0.3-111827.svg" />
  <img alt="Platforms" src="https://img.shields.io/badge/platform-Windows%20%7C%20macOS%20%7C%20Linux-0ea5e9.svg" />
</p>

CloudDock 是一个使用纯 C# 与 **AwAUI 0.3**（`AwAUI.Desktop.App` + `AwAUI.Markup` + `AwAUI.Shadcn` + `AwAUI.Tailwind` + `AwAUI.Icons.Lucide`）构建的跨端桌面应用。它把 WebDAV 账号挂载为本地盘符（Windows 如 `Z:`；macOS / Linux 为挂载目录），可以像本地磁盘一样用资源管理器和其他程序直接读写文件。

---

## 目录

- [功能特性](#功能特性)
- [使用说明](#使用说明)
- [性能说明](#性能说明)
- [配置文件](#配置文件)
- [构建与运行](#构建与运行)
- [项目结构](#项目结构)
- [关键设计](#关键设计)
- [调试 / 测试钩子（仅 Debug 构建）](#调试--测试钩子仅-debug-构建)
- [平台说明与限制](#平台说明与限制)
- [常见问题](#常见问题)
- [License](#license)

---

## 功能特性

- **把 WebDAV 挂载为本地盘**：Windows 通过 WinFsp 挂载为盘符（如 `Z:`）；Linux 通过 `davfs2`；macOS 使用系统自带 `mount_webdav`。
- **多磁盘管理**：可配置多个 WebDAV 磁盘，每个磁盘可设置：
  - **盘名称**：不区分大小写唯一，同时决定默认缓存子目录名。
  - **盘符**：`A`–`Z`，不与系统已占用盘符或已配置磁盘重复。
  - **容量（可选）**：单位可选 `GB` / `TB` / `PB`（1024 进制）；修改磁盘时自动选择最合适的单位回显。
  - **WebDAV 地址、用户名、密码**（HTTP Basic 认证）。
  - 保存 / 修改后**不会自动挂载**，需要在列表中手动点击“挂载”。
  - 列表操作：**挂载 / 卸载**、**修改**、**删除（同时清空该盘缓存）**、**清空缓存（当前盘）**，页面顶部还有 **清空全部缓存**。
  - 挂载中的磁盘不允许修改或清空缓存；删除时会先卸载再移除配置与缓存。
- **容量规则**：容量留空时，挂载阶段向 WebDAV 服务器读取 RFC 4331 配额（`quota-used-bytes` + `quota-available-bytes`）；有返回则使用实际容量，没有返回则默认 **1 TB**。手动填写容量时以填写值为准（空闲空间按服务器返回的已用量扣减）。
- **本地缓存**：
  - 默认缓存根目录 `%LOCALAPPDATA%\CloudDock\Cache`，每个盘使用独立子目录 `{缓存根目录}/{盘名称}`；可在设置中改成任意可写目录。
  - **缓存大小上限**：默认 **5 GB**，单位可选 `GB` / `TB` / `PB`（默认 `GB`，留空恢复默认 5 GB）。所有磁盘缓存合计超过上限时，自动按最近使用时间从旧到新删除缓存文件，正在打开或尚未上传的文件不会被清理。
  - 打开文件时按需下载并缓存；写入先落到本地缓存，在刷新或关闭文件时通过 `PUT` 上传到 WebDAV。
- **开机自启动（静默启动）**：通过 AwAUI 统一 `Platform.AutoStart` 写入系统自启动项（Windows 为 `HKCU\...\Run` 并带 `--silent`；macOS 为 LaunchAgent；Linux 为 XDG autostart）。
  - **启动自动恢复挂载**：**每次启动 CloudDock**（开机自启动、手动双击、命令行或 `--silent` 启动）都会检查 `webdav[i].mounted`，并自动重新挂载上次处于挂载状态的磁盘，不依赖开机自启动或重启系统。手动点击“卸载”会清除该标记；直接退出/关机不会清除，下次启动仍会恢复。自动挂载失败会重试 3 次（间隔 3 秒），失败原因显示在磁盘卡片上，可手动点击“重新挂载”。
  - 开机自启动只是让 CloudDock 在登录系统时以 `--silent` 自动静默启动；自动恢复挂载与它相互独立。
- **系统托盘**：可启用 / 禁用。
  - 启用：关闭主窗口最小化到托盘，托盘菜单可“显示主窗口 / 退出 CloudDock”。
  - 禁用：不显示托盘图标，但**不影响已挂载的磁盘**；关闭主窗口只隐藏界面，程序继续在后台静默运行并保持挂载。再次运行 `CloudDock.exe`（单实例转发）可重新打开窗口；需要彻底退出时在“设置 → 启动与托盘 → 退出程序”中操作。
- **首次启动环境引导**：自动检查运行环境，已安装则直接跳过；未安装时给出安装步骤、可复制的安装命令、自动安装与重新检测。
  - Windows：检查 WinFsp（注册表 / `winfsp-x64.dll`），支持 `winget install --id WinFsp.WinFsp -e` 自动安装或打开发布页。
  - Linux：检查 `mount.davfs`，按发行版给出 `apt / dnf / pacman / zypper` 命令，并可通过 `pkexec` 自动安装。
  - macOS：原生支持，直接跳过。
- **管理员模式盘符同步**：以管理员身份挂载成功后，通过隐藏辅助进程把盘符同步到普通桌面用户会话，普通权限的“此电脑”也能看到盘符。
- **关于与检查更新**：设置页最下方新增“关于 CloudDock”栏目，展示版本信息、开发者（Jaffoo）与 GitHub 仓库地址；“检查更新”按钮从 GitHub Releases（`Jaffoo/CloudDock`）读取最新正式版本，发现新版本后可一键下载并自动安装更新（Windows：优先 `setup` 安装包静默安装，其次 `portableZip` 解压覆盖，最后单 exe 替换；更新辅助脚本会等待 CloudDock 退出后应用更新并自动重新启动）。

---

## 使用说明

### 1. 运行前准备

| 系统 | 需要安装 | 说明 |
|---|---|---|
| Windows 10 / 11 | [WinFsp](https://winfsp.dev/rel/) 2.x | CloudDock 首次启动会自动检测，未安装会进入引导页，可一键 `winget` 安装或打开发布页。只负责用户态文件系统，不附带 WinFsp 驱动。 |
| macOS | 无 | 使用系统自带 `mount_webdav`。 |
| Linux | `davfs2` + FUSE | 首次启动会检测 `mount.davfs` 并给出对应发行版的安装命令。 |

### 2. 启动

- **源码运行**：`dotnet run`（或直接运行 `bin/Debug/net10.0/CloudDock.exe`）。
- **打包后运行**：解压发布包后直接双击 `CloudDock.exe`（建议放在固定目录，如 `D:\Apps\CloudDock\`）。
- **请从文件资源管理器双击或 `Win+R` 启动**，不要从受限的自动化终端 / 代理 / 沙箱终端启动（见[常见问题](#常见问题)）。
- 首次启动若检测到缺少 WinFsp / davfs2，会先显示环境引导页；安装完成后点击“重新检测”，检测通过后点“进入 CloudDock”。已安装则自动跳过。

### 3. 添加 WebDAV 磁盘

1. 进入 **磁盘管理**，点击右上角 **添加 WebDAV 盘**。
2. 填写：
   - **盘名称**：例如 `团队网盘`（不能与已有磁盘重复）。
   - **盘符**：下拉里只会列出当前未被占用、未被其他磁盘使用的盘符（Windows 保留 A/B）。
   - **盘的大小（可选）**：留空 = 挂载时自动读取 WebDAV 配额，读取不到默认 1 TB；也可以填数字并选择单位 `GB` / `TB` / `PB`（如 `2 TB`、`512 GB`）。
   - **WebDAV 地址**：完整的 `http://` 或 `https://` 根地址，例如 `https://dav.example.com/remote.php/dav/files/me/`。
   - **用户名 / 密码**：Basic 认证；建议使用 HTTPS 和应用专用密码；匿名访问可留空。
3. 点击 **保存**。保存后不会自动挂载，磁盘卡片会出现在“已配置的磁盘”列表中。

> 示例：123 云盘 WebDAV 地址为 `https://webdav.123pan.cn/webdav`，用户名/密码填写 123 云盘提供的 WebDAV 账号与密码。它的 WebDAV 接口不返回 RFC 4331 容量，容量会显示为默认 1 TB；可以在“修改”里手动填写真实容量与单位。

### 4. 挂载、使用与卸载

1. 在磁盘卡片上点击 **挂载**。
2. 挂载成功后卡片变为“已挂载”，显示 `已挂载到 Z:`、容量、已用/可用空间进度条，以及“在文件管理器中打开”。
3. 打开“此电脑”（Windows）即可看到并像本地盘一样使用；若“此电脑”早就开着，按 `F5` 刷新一下。
4. 点击 **卸载** 即可卸载。卸载后才会清除该磁盘的“上次挂载状态”，下次以任何方式启动 CloudDock 都不会自动恢复它。

### 5. 修改、删除与缓存清理

- **修改**：只有未挂载的磁盘可以修改；修改盘名称后，旧名称对应的缓存目录会在保存成功后自动清空。
- **清空缓存（当前盘）**：删除该盘本地缓存文件，下次打开文件需要重新下载；挂载中的磁盘需先卸载。
- **清空全部缓存**（页面顶部）：清空所有未挂载磁盘的缓存，自动跳过挂载中的磁盘。
- **删除**：先卸载（如已挂载）→ 从 `config.json` 移除配置 → 清空该盘缓存目录。

### 6. 设置

进入左侧 **设置**：

- **缓存根目录**：默认 `%LOCALAPPDATA%\CloudDock\Cache`，可输入绝对路径或点“浏览…”选择；“恢复默认”清空输入；留空保存即恢复默认。每个盘实际使用 `{缓存根目录}/{盘名称}`。
- **缓存大小上限**：默认 `5 GB`，单位 `GB` / `TB` / `PB`；留空恢复默认 5 GB。超过上限时自动清理最久未使用的缓存文件。
- **开机自启动（静默启动）**：开启后登录系统以 `--silent` 启动，不显示主窗口。上次处于挂载状态的磁盘在**任何方式启动 CloudDock 时**都会自动恢复挂载（与是否开启自启动无关）。
- **启用系统托盘**：控制是否显示托盘图标；关闭托盘不影响已挂载磁盘，关闭主窗口只会隐藏界面到后台。
- **退出程序**：卸载全部已挂载磁盘并彻底结束后台进程（仅关闭窗口不会退出有挂载的进程）。
- **运行环境**：查看 WinFsp / davfs2 状态并重新检测、打开安装引导。
- **数据与配置**：查看配置文件路径、生效缓存目录与挂载后端，可一键打开所在位置 / 缓存目录。

### 7. 开机自启动与后台行为

- 挂载过磁盘后：**直接退出/关机不会清除挂载标记**；下次无论开机自启动还是手动启动 CloudDock，都会自动恢复挂载（开机自启动只决定“登录时是否静默启动”，不决定是否恢复挂载）。
- 如果希望某磁盘下次**不要**自动挂载：先手动点击该盘的“卸载”，再退出。
- 托盘禁用时：关闭主窗口 = 隐藏到后台，挂载保持不变；再次双击 `CloudDock.exe` 会唤出已运行的实例窗口（单实例）。要彻底退出，重新打开窗口后在设置里点“退出程序”。

### 8. 关于与检查更新

设置页最下方“关于 CloudDock”包含：

- **版本信息**：显示当前版本（`Core/AppPaths.cs` 的 `AppVersion`），旁边是 **检查更新** 按钮。
- **开发者**：Jaffoo（按钮打开 GitHub 主页）。
- **GitHub 官网**：`https://github.com/Jaffoo/CloudDock`（“打开仓库”/“发布页”按钮）。

**检查更新流程**：

1. 点击 **检查更新**，请求 `https://api.github.com/repos/Jaffoo/CloudDock/releases/latest`。
2. 比较 `tag_name`（支持 `v1.2.3` 或 `1.2.3` 格式）与当前版本：
   - 已是最新：显示“当前已是最新版本”。
   - 有更新的正式版本（`prerelease` / `draft` 会跳过）：显示新版本号、更新说明（最多预览 800 字）和选中的更新包。
   - 尚无 Release、网络失败或触发 GitHub 未登录频率限制（HTTP 403/429）时，会显示原因并可直接点“打开发布页”手动下载。
3. 点击 **下载并安装更新**（仅在找到适用于当前 Windows 架构的资产时显示）：
   - 下载到 `%TEMP%\CloudDockUpdate\{版本}\`，显示下载进度。
   - 根据资产类型准备安装：`setup`/`installer` 的 `.exe`（Inno Setup 静默参数）或 `.msi` 静默安装；`portable` `.zip` 解压后 `robocopy` 同步到程序目录（保留 `config.json`、`clouddock.log` 与 `Cache`）；单个 exe 直接替换。
   - 启动 `cmd` 辅助脚本，等待当前 CloudDock 进程退出（最多约 40 秒）后执行安装/替换，并自动重新启动 `CloudDock.exe`；CloudDock 随即卸载已挂载磁盘并退出。
   - 若 Release 没有匹配的自动安装包（或非 Windows 系统），按钮会变为提示，请使用“打开发布页”手动下载。

> 发布新版本时建议：tag 使用 `vX.Y.Z`，Release 资产名包含 `win-x64` / `win-arm64` 与 `setup`（安装包）或 `portable`（zip）等标识，CloudDock 会按“安装包 > 便携 zip > 单 exe”和当前 CPU 架构自动选择。

---

## 性能说明

CloudDock 的目标是“像本地盘一样顺手”，但 WebDAV 是网络文件系统，理解它的读写模型有助于获得更好的体验。

### 读写模型

| 操作 | 实际行为 | 性能影响 |
|---|---|---|
| 目录浏览 / 文件属性 | 实时 `PROPFIND` 请求 WebDAV（`FileInfoTimeout = 0`，不缓存元数据） | 每次浏览都走网络；延迟取决于 WebDAV 服务器。目录项很多时首次打开会稍慢。 |
| 首次读取文件 | 打开文件时把整个文件流式下载到本地缓存（16 位 SHA-256 哈希文件名），之后从本地缓存分块读取 | 大文件第一次打开需要等待完整下载；下载完成后读取速度接近本地 SSD。 |
| 写入文件 | 先写入本地缓存文件（`FlushAsync` 落盘），`FlushFileBuffers` / 关闭句柄（`Cleanup`）时整文件 `PUT` 上传 | 写入程序感知很快；真正耗时在上传，关闭大文件时可能有等待。 |
| 覆盖 / 截断 | 截断本地缓存并标记脏数据，关闭时整文件上传 | 小文件修改成本低；大文件小幅修改也会整文件上传。 |
| 新建 / 重命名 / 删除 | 标准 WebDAV `PUT` / `MKCOL` / `MOVE` / `DELETE` | 取决于网络往返延迟。 |

**适合的场景**：个人文档、笔记、代码/素材同步盘、图片/视频查看、轻度编辑。
**不太适合的场景**：多人同时编辑同一个远端文件（后上传者覆盖先上传者）、超大文件的随机小改写、对延迟极敏感的数据库/虚拟机镜像类负载。

### 已做的性能优化

- **异步 I/O**：`IFileSystem` 全部使用 `ValueTask` 异步回调，网络请求不阻塞 WinFsp 调度；`SynchronousIo = false` 由 WinFsp 处理挂起与取消。
- **本地写回缓存**：下载后的文件保存在本地缓存目录，会话内重复打开不再重新下载；缓存文件使用 32 位十六进制 SHA-256 前缀命名，查找 O(1)，不受远端路径层级影响。
- **缓存大小上限 + LRU 淘汰**：默认 5 GB 上限，后台节流检查（最多约每 1.5 秒一次），按最近写入/访问时间淘汰最旧且未被固定（未打开、无脏数据）的缓存文件，防止缓存无限增长占满磁盘。淘汰在后台线程执行，不阻塞界面与文件系统回调。
- **80 KB 流式缓冲**：下载、上传、本地缓存读写统一使用 81920 字节缓冲区流式处理，避免大文件一次性读入内存。
- **按需取配额**：只在挂载时做一次 `PROPFIND` 配额探测；手动设置容量时不再依赖服务器配额。
- **延迟挂载状态 / 失败处理**：挂载在后台任务执行；磁盘列表与统计通过单次状态刷新批量更新。
- **轻量 WebDAV 客户端**：自实现 HTTP 客户端（`SocketsHttpHandler`、连接池 5 分钟、GZip/Deflate 解压、手动重定向），无额外 WebDAV SDK 依赖，减少启动开销与包体积。
- **UI 渲染**：Shadcn + Tailwind v4 静态类名，`[State]` 细粒度响应式更新；`@foreach` 均带稳定 `@key`；枚举/页面切换只重建受影响子树。
- **空闲 / 后台内存回收**：窗口隐藏到托盘（或关闭窗口但仍在后台保持挂载）约 6 秒后、以及静默启动完成自动挂载约 6–10 秒后，自动执行一次回收：`UIHost.TrimMemory(aggressive: true)` 释放渲染/图层/字形/图像缓存与文字引擎缓存 → 两次压缩 GC（含终结器回收）→ `SetProcessWorkingSetSize(-1, -1)` 把空闲工作集归还系统。再次显示窗口时会取消待执行的回收并正常重建缓存。实测 Debug 构建（含 DevTools）隐藏后工作集从约 150 MB 降到约 10 MB，重新打开后约 23 MB；AOT 发布版基线更低，实际数值取决于显卡驱动与系统字体。
- **渲染缓存预算收紧**：通过 `UseRenderCacheOptions` 将 GPU 图像 / 图层缓存各限制为 8 MB（合计 24 MB 上限）、字形缓存 4 MB（默认 8 MB）、光栅图像缓存 8 MB、渐变缓存 2 MB、光栅化后台线程 2 个。CloudDock 界面以文字和卡片为主，无需默认的大缓存预算，长时间使用也不会无限制增长。
- **文件 I/O 轻量缓冲**：`ReadFile` / `WriteFile` / 覆盖 / 截断 / 上传 / 下载不再为每次调用创建 80 KB 缓冲的 `FileStream`，改为 4 KB 文件缓冲 + 16 KB 流式拷贝缓冲。大文件按 64 KB 分块读取时每次回调只分配很小的 gen0 对象，避免大块缓冲快速晋升到高代、导致打开文件越多内存越高且关闭后不回落。
- **每文件状态对象有界**：`WebDavFileSystem` 为每个打开的远端文件保存轻量 `NodeState`。当已知的不同文件状态超过 1024 个时，会移除最久未用、已关闭、无脏数据的状态对象（磁盘缓存文件仍保留并由 LRU 上限管理；再次打开时重新校验/下载），避免浏览大量文件时托管对象无限增长。
- **文件关闭后的空闲回收**：所有挂载盘文件句柄关闭约 4 秒后（`HandleActivityMonitor`），即使主窗口仍然可见，也会执行压缩 GC、归还空闲工作集，并在 UI 线程温和清理渲染缓存；与隐藏到后台/托盘的激进回收互补。
- **Release / AOT 运行时内存配置**：关闭后台并发 GC（`ConcurrentGarbageCollection=false`）、服务器 GC 与 VM 保留（`RetainVMGarbageCollection=false`），关闭调试器支持、`System.Diagnostics.Metrics` 与 HTTP Activity 传播，并启用 `UseSystemResourceKeys` 精简资源；小工具类应用可因此减少 GC 线程 / 段与运行时附属结构的内存占用。
- **无反射、无动态加载**：配置 JSON 使用 System.Text.Json 源生成上下文；图标与 UI 全部编译期生成，兼容 NativeAOT 裁剪；Release 构建不包含 DevTools 与调试测试钩子。
- **图标解码**：窗口（256 px）与托盘（64 px）图标直接从嵌入 ICO 的对应尺寸帧解码，启动时无需缩放整个 1024 图。

### 调优建议

- **缓存目录放在本地 SSD**（默认 `%LOCALAPPDATA%` 即可）；不要放到网络盘或正在被其他同步工具频繁扫描的目录。
- **缓存上限**不要小于你经常打开的最大文件体积的 1.5～2 倍，否则刚下载的大文件可能在下次写入新文件时被 LRU 淘汰、再次打开需要重新下载。
- 如果需要频繁编辑大文件：把远端目录拆小、减少目录内文件数量可以明显降低 `PROPFIND` 耗时；对超大文件优先使用支持 HTTP Range 的 WebDAV 服务器，但当前版本读取策略仍是整文件缓存。
- 首次打开远程大文件时耐心等待下载完成；之后同一次挂载会话内的再次打开会直接命中本地缓存。
- 机器磁盘较慢或网络较差时，避免同时挂载大量磁盘并并发拷贝大文件；WinFsp 驱动会并发调度回调，瓶颈通常在 WebDAV 服务器带宽。
- 使用 `HTTPS` + 支持 HTTP/2 的服务器通常比明文 HTTP/1.1 在高延迟网络下表现更好（.NET HttpClient 默认协商 HTTP/2）。

---

## 配置文件

默认路径：`%LOCALAPPDATA%\CloudDock\config.json`（缓存、日志、挂载记录也都在同一数据目录下）。

数据目录解析顺序（`Core/AppPaths.cs`）：

1. 环境变量 `CLOUDDOCK_DATA_DIR`（显式便携/测试覆盖，可选）；
2. 环境变量 `LOCALAPPDATA` → `{LOCALAPPDATA}\CloudDock\`（即 `C:\Users\{用户}\AppData\Local\CloudDock\`）；
3. 环境变量 `USERPROFILE` → `{USERPROFILE}\AppData\Local\CloudDock\`；
4. 以上都取不到（或该目录不可写）时，回退到**软件所在目录**（`CloudDock.exe` 所在目录）：`config.json`、`Cache\`、`Assets\` 均位于该目录下。

```json
{
  "config": {
    "cachePath": "",
    "cacheLimitBytes": 5368709120,
    "autoStart": false,
    "trayEnabled": true
  },
  "webdav": [
    {
      "id": "0aa9e8551c124ed0a8a415d0ed74bda0",
      "name": "团队网盘",
      "letter": "Z",
      "url": "https://dav.example.com/remote.php/dav/files/team/",
      "username": "team",
      "password": "app-password",
      "sizeBytes": null,
      "mounted": true
    }
  ]
}
```

| 字段 | 说明 |
|---|---|
| `config.cachePath` | 缓存根目录；留空使用默认 `%LOCALAPPDATA%\CloudDock\Cache`。每个盘的实际缓存目录为 `{cachePath}/{盘名称}/files/`。 |
| `config.cacheLimitBytes` | 缓存总大小上限（字节），默认 `5368709120`（5 GB）；设置界面可按 GB / TB / PB 填写，留空恢复默认。 |
| `config.autoStart` | 是否开机静默自启动。 |
| `config.trayEnabled` | 是否启用系统托盘图标。 |
| `webdav[].name` | 盘名称，不区分大小写唯一；同时用作默认缓存子目录名（非法文件名字符会被替换）。 |
| `webdav[].letter` | 盘符 `A`–`Z`；Windows 上即挂载盘符，macOS / Linux 上用作挂载目录名。 |
| `webdav[].url` | WebDAV 根地址（`http://` 或 `https://`）。 |
| `webdav[].username` / `password` | Basic 认证凭据，可留空表示匿名访问；建议使用 HTTPS 与应用专用密码。 |
| `webdav[].sizeBytes` | 手动容量（字节）；`null` 表示自动（WebDAV 配额 → 默认 1 TiB）。 |
| `webdav[].mounted` | 上次运行时的挂载状态；每次启动 CloudDock 时据此自动恢复挂载。新增/修改磁盘保存时不会自动挂载，仍由用户手动点击“挂载”。 |

> 配置采用原子写入（写 `.tmp` 后替换）；文件损坏时会备份为 `config.json.corrupt-时间戳` 并生成全新的默认配置。

---

## 构建与运行

需要 [.NET 10 SDK](https://dotnet.microsoft.com/) 与 `awaui` 0.3 CLI（`dotnet tool install -g AwAUI.Cli` 或参见 AwAUI 文档）。

```sh
awaui check .          # .awaui 标记与 Tailwind 诊断
dotnet build           # Debug 构建（包含 DevTools，F12 打开）
dotnet build -c Release
dotnet run             # 启动桌面应用（Debug 下 F12 / Ctrl+Shift+I 打开 DevTools）
```

打包为单文件（可选）：

```sh
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

或使用 AwAUI CLI 打包（Windows 生成 app 发布目录、应用清单与可选的 Inno Setup 脚本）：

```sh
awaui package . -t windows
```

### 项目结构

```text
CloudDock/
├─ CloudDock.csproj           AwAUI 0.3 包引用、ApplicationIcon、嵌入 Logo
├─ Program.cs                 AwAppBuilder（UseShadcnTheme / UseDevToolsPanel / UseSingleInstance）
│                             + CloudDockApplication（CreateMainView / ConfigureMainWindow）+ --drive-bridge 辅助入口
├─ MainPage.awaui             全部界面：首次引导、磁盘管理、设置、添加/修改对话框、确认框
├─ AppController.cs           配置 / 挂载 / 托盘 / 自启动 / 窗口关闭与退出协调
├─ AppLogo.cs                 从嵌入的 Assets/app.ico 按尺寸解码窗口（256px）/ 托盘（64px）图标，并输出界面品牌图
├─ Assets/                    app.ico（多分辨率 Windows 图标：exe / 窗口 / 托盘）、logo.png（ICO 的 256px 帧，界面品牌图）
├─ Styles/app.css             Tailwind v4 + Shadcn 语义色映射
└─ Core/
   ├─ AppPaths.cs             应用数据 / 配置 / 默认缓存 / 日志路径
   ├─ ConfigStore.cs          config.json 读写与 Source-Generated JSON
   ├─ WebDavClient.cs         无第三方依赖的 WebDAV 客户端（PROPFIND/GET/PUT/MKCOL/DELETE/MOVE/配额）
   ├─ WebDavFileSystem.cs     WinFsp.Native 的 IFileSystem 实现（写回缓存、上传、重命名、删除、缓存固定）
   ├─ WinFspMounter.cs        Windows 盘符挂载（WinFsp.Native）+ 管理员模式盘符同步
   ├─ WindowsDriveBridge.cs   管理员模式下用桌面用户令牌向普通会话同步盘符的辅助进程
   ├─ UnixMounters.cs         Linux davfs2 / macOS mount_webdav 挂载
   ├─ Mounting.cs             挂载抽象、容量解析、挂载状态服务
   ├─ PrerequisiteService.cs  WinFsp / davfs2 环境检测与安装
   ├─ CacheService.cs         单盘 / 全部缓存统计、清理与 CacheLimiter（LRU + 上限）
   ├─ HandleActivityMonitor.cs 文件句柄关闭后的空闲检测（触发内存回收）
   └─ UpdateService.cs        GitHub Releases 检查更新、资产选择、下载与自动更新辅助脚本
```

### 关键设计

- **运行时内建元素**严格限定为 `div / text / span / img / input / textarea / svg`；C# 组件属性使用 `Class`，内建元素使用 `class`。
- 图标统一使用 `<Icon Document="@LucideIcons.*" Size="..." />`。
- 平台能力统一走 `Platform.*`：`Platform.Files.PickFolderAsync`、`Platform.Launcher`、`Platform.Clipboard`、`Platform.Tray`、`Platform.AutoStart`，不直接使用 WPF / WinForms / MAUI / Avalonia API。
- 界面状态使用 `[State]` + 不可变集合替换 + `@foreach` 的 `@key`；事件回调只通过控制器修改状态。
- 文件系统元数据实时读取（`FileInfoTimeout = 0`）；文件内容走本地写回缓存，`FlushFileBuffers` / `Cleanup` 时 `PUT` 上传；文件名与路径只通过 WebDAV 标准方法交互，无反射、无动态类型加载，兼容 NativeAOT（WinFsp.Native 提供 AOT 就绪绑定）。

---

## 调试 / 测试钩子（仅 Debug 构建）

| 环境变量 | 作用 |
|---|---|
| `CLOUDDOCK_DATA_DIR` | 将应用数据目录从 `%LOCALAPPDATA%\CloudDock` 重定向到指定目录（用于便携运行或自动化测试）。 |
| `CLOUDDOCK_DEBUG_FAKE_MOUNT=1` | 用内存假挂载替换真实挂载后端，便于在无 WinFsp / 无 WebDAV 环境下验证开机自动挂载、后台隐藏、退出流程。Release 构建不包含。 |
| `CLOUDDOCK_DEBUG_FORCE_MISSING_PREREQ=1` | 模拟未安装 WinFsp，用于预览首次启动引导页。Release 构建不包含。 |
| `CLOUDDOCK_DEBUG_INSTANCE_ID` | 覆盖单实例标识，便于在开发机已有 CloudDock 运行时并行启动一个测试实例。Release 构建不包含。 |

---

## 平台说明与限制

- **Windows**：需要安装 [WinFsp](https://winfsp.dev/rel/) 2.x；本应用只负责用户态 WebDAV 文件系统，不附带 WinFsp 驱动。若 `WinFsp.Launcher` 服务未运行或挂载被安全软件/沙箱拦截，挂载会返回明确的 NTSTATUS 说明。
  - **管理员模式挂载（`--drive-bridge`）**：Windows 的盘符映射按登录会话隔离，管理员进程通过 `DefineDosDevice` 创建的盘符普通权限的“此电脑”看不到。CloudDock 以管理员身份成功挂载后，会以交互式桌面用户（`explorer.exe`）的令牌启动自身隐藏辅助模式 `CloudDock.exe --drive-bridge map "Y:" "<volume>"`，在普通用户会话中再定义一次同一盘符（卸载时用 `--drive-bridge unmap` 移除），这样管理员模式下挂载的盘符也能在普通资源管理器中显示。若辅助进程启动失败，挂载仍会成功，但会弹出“未同步盘符”警告并写入 `clouddock.log`。
  - **受限运行环境**：如果环境变量给出了用户 AppData 目录但进程无法写入（例如从受限终端/沙箱/代理环境启动），CloudDock 会将数据回退到软件所在目录，并在界面显示“受限运行环境”横幅。这种会话通常也会拒绝非管理员进程创建盘符（`0xC0000022`）和启动 `explorer.exe`（`0xC0000142`）。此时请关闭后从文件资源管理器双击 `CloudDock.exe` 以普通方式启动，或以管理员身份运行（新版会自动同步盘符到桌面会话）。
- **Linux**：需要 `davfs2` 与 FUSE；挂载 / 卸载通过 `pkexec`（若可用）或直接调用 `mount` / `umount`，可能弹出系统授权窗口。`davfs2` 自身维护内核缓存；CloudDock 的“清空缓存”按钮清理的是本应用缓存目录。
- **macOS**：使用系统 `mount_webdav`，无“盘符”概念，盘符字母用作 `~/Library/Application Support/CloudDock/Mounts/webdav/{字母}` 目录名。
- **认证**：仅支持 HTTP Basic 认证（多数 WebDAV 服务使用应用专用密码 / 授权码）；不会在日志中记录密码，但按需求密码以明文保存在 `config.json`，请自行保护该文件与系统账户安全。
- **写入语义**：写回缓存以整个文件为单位上传，适合个人文档、同步盘场景；多人同时编辑同一远端文件时后上传者覆盖先上传者。

---

## 常见问题

**Q：挂载失败，提示 `WinFsp 挂载到 Z: 失败（NTSTATUS 0xC0000022）：系统拒绝访问`？**

A：WebDAV 探测已通过，失败发生在创建盘符这一步。常见原因与处理：

1. 当前是从受限终端/代理/自动化环境启动的：先看“设置 → 数据与配置”，如果配置文件路径不是 `C:\Users\...\AppData\Local\CloudDock\config.json` 而是 exe 所在目录，说明是受限环境。请完全退出所有 CloudDock 后，从文件资源管理器双击 exe 或 `Win+R` 启动。
2. 普通权限仍被拒绝：右键 `CloudDock.exe` → **以管理员身份运行**。新版本成功后会把盘符同步到普通桌面会话并显示 `已挂载到 Z:（已同步到桌面会话）`。
3. 仍失败：确认 `WinFsp.Launcher` 服务正在运行，或用 WinFsp 官方安装包重新安装后重启。

**Q：管理员模式挂载成功，但“此电脑”里没有盘符？**

A：正常情况下新版会自动同步，卡片显示“（已同步到桌面会话）”。若提示“未同步盘符”或仍看不到：在“此电脑”按 `F5` 刷新；查看 `clouddock.log` 中 `bridge` 相关日志；或改用普通权限从资源管理器双击启动。管理员权限创建的盘符默认属于管理员登录会话，普通 Explorer 看不到是 Windows 的会话隔离机制。

**Q：挂载成功，但容量显示“默认 1 TB（服务器未返回配额）”？**

A：WebDAV 的容量查询（RFC 4331，`quota-used-bytes` / `quota-available-bytes`）是可选项。部分网盘（如 123 云盘 WebDAV）不返回这些属性，CloudDock 会按规则回退 1 TB。可以点“修改”手动填写容量并选择单位（GB / TB / PB）；服务器不返回已用量时，“已用”只能显示 0。

**Q：点击“打开所在位置 / 打开缓存目录”没有打开文件夹，或之前出现 `explorer.exe - Application Error (0xC0000142)`？**

A：在受限会话中 `explorer.exe` 被系统拒绝启动。CloudDock 检测到受限环境时不再启动 explorer，而是把路径复制到剪贴板并提示，避免弹出系统错误框。正常桌面环境下会打开资源管理器并选中对应文件/目录。

**Q：之前挂载的磁盘，重启或重新打开 CloudDock 后会自动恢复吗？**

A：会。只要退出前磁盘处于挂载状态（`mounted == true`），**每次启动 CloudDock**（开机自启动、手动双击、命令行启动都一样）都会自动重新挂载它，不需要重启系统，也不要求开启开机自启动。只有手动点击“卸载”才会清除该磁盘的自动恢复标记；若修改磁盘后保存，不会自动挂载，需要手动点击“挂载”（保存时不再处于挂载状态）。

**Q：禁用托盘后关闭窗口，程序还在运行？**

A：是设计行为。禁用托盘不影响已挂载的磁盘，关闭主窗口只是隐藏界面，程序在后台静默运行并保持挂载。再次运行 `CloudDock.exe` 可唤出窗口；在“设置 → 启动与托盘 → 退出程序”中可彻底退出并卸载全部磁盘。

---

## License

本项目基于 [MIT License](LICENSE) 开源。
