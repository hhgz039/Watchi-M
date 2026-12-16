## Watchi M v1.3 — .NET 10、NAudio 3 与应用内自动更新

> Git 标签：`v1.3`（对应 Velopack SemVer 包版本：`1.3.0`）

本次版本完成运行框架升级、音频依赖升级，并正式接入 Velopack 安装器与应用内自动更新。

### 下载说明
- **普通用户推荐**：下载 **`WatchiM-win-Setup.exe`** 安装（支持应用内自动更新、创建桌面与开始菜单快捷方式）。
- **便携版用户**：下载 **`WatchiM-win-Portable.zip`** 解压即用（在可写目录下支持 Velopack 便携版自更新）。
- **免装运行环境**：本版本采用自包含发布（已内置 `.NET 10.0.16` Windows Desktop Runtime），安装版与便携版均无需系统额外安装 .NET 运行时。

### 旧版 ZIP 用户迁移步骤（仅需一次）
`v1.2` 及更早版本为普通 ZIP 压缩包，不包含 Velopack 安装结构，**无法在应用内自动升级**。请执行一次以下操作：
1. 退出正在运行的旧版 Watchi M；
2. 从本页面下载并运行一次 **`WatchiM-win-Setup.exe`**；
3. 启动新版后，原有设置、音乐库和歌单会自动保留（均保存在 `%AppData%\Watchi M`，安装、升级和卸载均不会改动）。

### 本次更新内容

#### 1. 应用内自动更新（Velopack `1.2.161`）
- 快捷设置与音乐库设置页同步新增「软件更新」卡片（显示当前版本、运行模式、状态与进度）。
- 新增「自动检查更新」与「自动下载更新」开关（默认开启，兼容旧版 `settings.json`）。
- 启动后延迟静默检查，24 小时跨重启节流（含失败退避），断网或限流时不弹窗、不阻塞启动，诊断日志写入 `%LocalAppData%\WatchiM\update.log`。
- 后台下载支持实时进度条与取消；播放音频期间绝不自动重启或打断播放。
- 下载完成后提供三种选择：**立即重启更新**、**退出时更新**（通过托盘“退出”生效）、**稍后**（重启也不会静默安装）。
- 更新源固定为官方公开仓库 `https://github.com/hhgz039/Watchi-M`（无凭据、仅稳定版）。

#### 2. 底层框架升级（`.NET 8` → `.NET 10`）
- 目标框架升级为 `net10.0-windows`（`CommunityToolkit.Mvvm` 升级至 `8.4.2`）。
- 采用自包含发布，直接携带 `Microsoft.NETCore.App 10.0.16` 与 `Microsoft.WindowsDesktop.App 10.0.16`，避免缺少运行环境时无法启动。

#### 3. 音频依赖升级（`NAudio 2.2.1` → `3.3.0`）
- 升级至模块化 `NAudio.Core` / `NAudio.Wasapi` / `NAudio.WinMM 3.3.0` 与 `NAudio.Vorbis 3.0.0`。
- 保留现有完整音频能力：双槽预加载与无缝切歌、等功率交叉淡入淡出、10 段均衡器、防削波软限幅、WASAPI 共享/独占模式与独占失败自动回退共享。

### 数据与安全提示
- **数据保留**：设置、音乐库与封面保存在 `%AppData%\Watchi M`，安装、升级、卸载均完整保留。
- **日志清理**：诊断日志（`crash.log`、`update.log`）位于 `%LocalAppData%\WatchiM\`，升级保留，卸载时随安装目录一并清理。
- **未签名与 SmartScreen 提示**：本程序未配置商业代码签名证书。请务必确认下载来源为官方仓库 `https://github.com/hhgz039/Watchi-M/releases`，如需核验完整性可比对本页提供的 SHA256。若 Windows SmartScreen 弹出未知发布者提示，确认来源无误后再按系统界面选项放行。
