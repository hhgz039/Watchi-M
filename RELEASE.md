# Watchi M 发版与 Velopack 更新指南

本文档记录 Watchi M（`net10.0-windows` + `NAudio 3.3.0` + `Velopack 1.2.161` 整合分支）的打包参数、产物清单、验证步骤、数据保留策略与面向用户的迁移公告草稿。

> **已确认决策**：正式默认发布模式为 **`self-contained`（自包含，内置 .NET 10 Desktop Runtime）**；日志目录维持 **`%LocalAppData%\WatchiM\`**（升级保留，卸载时随安装根目录清理）。本阶段产物仅在本地隔离目录实测，未上传至 GitHub Releases。

---

## 1. 固定发布标识与生产更新源

| 项目 | 值 |
| --- | --- |
| 仓库规范地址 | `https://github.com/hhgz039/Watchi-M`（通过 `origin` 重定向核实） |
| 生产更新源 | `new GithubSource("https://github.com/hhgz039/Watchi-M", accessToken: null, prerelease: false)`（无凭据） |
| `packId` | `WatchiM`（发布后请勿随意更改） |
| `packTitle` | `Watchi M` |
| `mainExe` | `Watchi M.exe` |
| `icon` | `Assets\watchi_m.ico` |
| `channel` | `win` |
| `runtime` | `win-x64` |
| Velopack / `vpk` | `1.2.161`（见 `WatchiM.csproj` 与仓库根目录 `dotnet-tools.json`） |
| 输出目录 | `Releases\`（`build.bat` 仅清理 `build\`，发版脚本绝不清空 `Releases\`） |
| Native AOT / Trim | **未启用** |

> 首个正式 Velopack 版本号必须高于当前公开 Release / 标签（`v1.0.0`、`v1.1`、`v1.2`）和项目基线 `1.2.0`（例如 `1.3.0`）。

---

## 2. 使用发版脚本生成产物

脚本路径：[scripts/release.ps1](scripts/release.ps1)。

脚本只接受**单一 SemVer 2.0 参数** `-Version`（拒绝四段版本号如 `1.3.0.1`），并由该参数派生 MSBuild 的 `Version`、`InformationalVersion`（含 `IncludeSourceRevisionInInformationalVersion=false`）、`AssemblyVersion`、`FileVersion` 以及 `vpk pack --packVersion`。

```powershell
# 1. 如需生成 delta，请先在 Releases\ 中保留上一版 *-full.nupkg，或用 Velopack 拉取基线：
dotnet vpk download github --repoUrl https://github.com/hhgz039/Watchi-M --outputDir Releases

# 2. 正式默认发布（self-contained，内置 .NET 10 Desktop Runtime，无需系统预装）：
.\scripts\release.ps1 -Version 1.3.0

# 3. 如需临时改为框架依赖模式（需独立输出目录，vpk 会传入 --framework net10.0-x64-desktop 并归一化为 net10-x64-desktop）：
.\scripts\release.ps1 -Version 1.3.0 -PublishMode framework-dependent -OutputDir Releases-fd
```

> **注意**：请勿把 `framework-dependent` 和 `self-contained` 产物放进同一个 `OutputDir`，以免混用 feed 与 delta 基线。

> 若本机 PowerShell 处于 `ConstrainedLanguage` 模式，请直接在当前会话用 `& .\scripts\release.ps1 ...` 调用，不要使用 `powershell -File` 子进程嵌套点源调用。

---

## 3. 打包体积与 Delta 实测（`1.3.0` → `1.3.1`）

### 整合版（`net10.0-windows` · `NAudio 3.3.0` · `self-contained` 默认模式）

| 指标 | `.NET 10 self-contained` 实测 |
| --- | --- |
| 内置运行时 | `Microsoft.NETCore.App 10.0.16` + `Microsoft.WindowsDesktop.App 10.0.16`（无需系统预装） |
| `WatchiM-win-Setup.exe` | **118,624,828 字节（约 113.13 MiB）** |
| `WatchiM-win-Portable.zip` | **110,833,757 字节（约 105.70 MiB）** |
| `WatchiM-1.3.0-full.nupkg` | 110,972,471 字节（约 105.83 MiB） |
| `WatchiM-1.3.1-full.nupkg` | 110,972,476 字节（约 105.83 MiB） |
| `WatchiM-1.3.1-delta.nupkg` | **304,877 字节（约 0.29 MiB）** |
| Delta 处理文件数 | 487 个（5 个打补丁，482 个未变） |
| `vpk delta patch` 校验 | 与 `1.3.1-full.nupkg` SHA256 一致 |
| 打包耗时（含 delta） | 约 13.2 秒 |

### 历史基线对比（`net8.0-windows` · `NAudio 2.2.1`）

| 指标 | `framework-dependent`（框架依赖） | `self-contained`（自包含） |
| --- | --- | --- |
| 运行时要求 | 需要 `.NET 8.0 x64 Windows Desktop Runtime`；缺失时 `Setup.exe` 通过 `net8-x64-desktop` 引导安装（待无运行时干净环境实测） | **无需系统预装 .NET Runtime** |
| `WatchiM-win-Setup.exe` | 42,358,998 字节（约 40.40 MiB） | 114,402,012 字节（约 109.10 MiB） |
| `WatchiM-win-Portable.zip` | 34,567,904 字节（约 32.97 MiB） | 106,610,941 字节（约 101.67 MiB） |
| `WatchiM-1.3.0-full.nupkg` | 34,706,636 字节（约 33.10 MiB） | 106,749,649 字节（约 101.80 MiB） |
| `WatchiM-1.3.1-full.nupkg` | 34,706,646 字节（约 33.10 MiB） | 106,749,660 字节（约 101.80 MiB） |
| `WatchiM-1.3.1-delta.nupkg` | **145,673 字节（约 0.14 MiB）** | **302,500 字节（约 0.29 MiB）** |
| Delta 处理文件数 | 22 个（5 个打补丁，17 个未变） | 480 个（5 个打补丁，475 个未变） |
| `vpk delta patch` 校验 | 与 `1.3.1-full.nupkg` SHA256 一致 | 与 `1.3.1-full.nupkg` SHA256 一致 |
| 打包耗时（含 delta） | 约 3.6 秒 | 约 12.3 秒 |

说明：后续版本若依赖库或模型资产（`dafayu.glb` / `miku.glb` 共约 31.5 MiB）发生变更，delta 体积会相应增大，不承诺所有版本 delta 都维持数百 KiB。

---

## 4. GitHub Release 上传文件清单

手动发布到 GitHub Release 时，请按下列分类核对附件（文件名必须与 `releases.win.json` 内记录完全一致）：

| 文件 | 是否必需 | 说明 |
| --- | --- | --- |
| `releases.win.json` | **必传** | Velopack 更新索引，必须与它引用的 full / delta `.nupkg` 一起上传。 |
| `WatchiM-<ver>-full.nupkg` | **必传** | 当前版本完整更新包；若仍保留在 `releases.win.json` 的历史基线条目中也需保持可访问。 |
| `WatchiM-<ver>-delta.nupkg` | **条件必传** | 仅在本次生成并被 `releases.win.json` 引用时上传。 |
| `WatchiM-win-Setup.exe` | **推荐用户首选** | 普通 Windows 用户下载安装入口，支持自动更新与快捷方式创建（支持 `--installto "<目录>"`）。 |
| `WatchiM-win-Portable.zip` | **推荐保留** | Velopack 生成的便携版压缩包，请明确标注为“便携版”。 |
| `WatchiM-CustomInstall.bat` | 可选引导 | 与 `WatchiM-win-Setup.exe` 放在同一文件夹后双击即可弹出目录选择器，调用 `--installto` 安装到自定义盘符/目录。 |
| `assets.win.json` | 可选 | 仅在使用 Velopack CLI / Flow 部署命令时需要；手动上传 GitHub Release 并非硬性必需。 |
| `RELEASES` | 仅兼容用 | 仅在需要兼容旧版 Squirrel 客户端时处理。**旧版普通 ZIP 用户不属于 Squirrel 用户**。 |

---

## 5. 旧版普通 ZIP 用户迁移与便携版说明

- **旧版普通 ZIP（`v1.0.0` ~ `v1.2`）**：未包含 Velopack 的 `Update.exe` 与安装清单，**无法自动迁移或应用内自更新**。应用内会识别为 `旧版 ZIP`，跳过自动检查，并在手动点击“检查更新”时提示下载安装一次 `WatchiM-win-Setup.exe`。
- **Velopack 新版 `Portable.zip`**：内置 `.portable` 标记、`Update.exe`、`current\Watchi M.exe` 与 `current\sq.version`。
  - 本机隔离目录实测：使用 `Update.exe apply --silent --norestart` 可从 `1.3.0` 成功升级至 `1.3.1`，升级后 `.portable` 标记保留、`current\sq.version` 更新为 `1.3.1`、`Watchi M.exe` / `Watchi M.dll` / `Velopack.dll` / `Assets\watchi_m.ico` 的 SHA256 与原始 `1.3.1` 完全一致，且日志明确记录 `Skipping uninstall entry for portable app.`。
  - 注意：实际使用中若将便携版解压至无写入权限目录（如 `Program Files`），将无法原地自更新。
- **自定义安装位置（安装前 + 软件内迁移）**：
  - **安装前**：将 `WatchiM-CustomInstall.bat` 与 `WatchiM-win-Setup.exe` 放在同一文件夹双击运行（或命令行运行 `WatchiM-win-Setup.exe --installto "D:\Apps\WatchiM"`）。
  - **安装后**：在软件「设置 → 软件更新」的「安装位置」一行点击「更改位置」，可选择新文件夹自动迁移安装目录、重写桌面/开始菜单快捷方式与控制面板卸载项，并自动重启清理原目录。
  - 注：若通过 `Setup.exe` 自定义安装到了非默认目录，后续仍可能保留首次写入时的 `%LocalAppData%\WatchiM` 空日志目录或转用新目录之外的独立 `%LocalAppData%\WatchiM` 日志目录，不影响 `%AppData%\Watchi M` 用户配置与歌单。

---

## 6. 用户数据保留与卸载行为

经代码审计与 Velopack 文档核对：

1. **Roaming 用户数据 `%AppData%\Watchi M\`**（`settings.json`、`library.json`、`covers\` 及备份文件）：
   - 安装、升级和卸载均**不会移动、删除或重写**该目录。
2. **Local 诊断日志 `%LocalAppData%\WatchiM\`**（`crash.log`、`update.log`）：
   - ⚠️ **重要说明**：当 `packId` 为 `WatchiM` 时，Velopack 的 `Setup.exe` 默认安装根目录也是 `%LocalAppData%\WatchiM\`。
   - **升级时**：Velopack 只替换 `current\` 子目录，位于根目录的日志文件会保留。
   - **卸载时**：Velopack 会删除整个 `%LocalAppData%\WatchiM\` 目录，包括其中的 `crash.log` 与 `update.log`。
   - **已确认决策**：维持 `%LocalAppData%\WatchiM\` 现状——升级时保留日志，卸载时随安装根目录一并清理、不留诊断残留。
3. **Velopack 更新器自身日志**：`%LocalAppData%\velopack\velopack_WatchiM.log`（不写入程序目录）。

---

## 7. 未签名程序与 Windows SmartScreen 说明

本项目未购买或配置代码签名证书。本机 `Get-AuthenticodeSignature` 实测结果：
- `WatchiM-win-Setup.exe`：`NotSigned`
- `current\Watchi M.exe`：`NotSigned`

因此 Windows Defender SmartScreen 可能会拦截或提示未知发布者（具体弹窗文案以目标 Windows 版本实际显示为准，**此处不编造文案**，待真机截屏核对）。建议用户在 Release 说明中确认：
1. 仅从官方仓库下载：`https://github.com/hhgz039/Watchi-M/releases`
2. 如需核验文件完整性，可比对 Release 附件提供的 SHA256（或使用 PowerShell `Get-FileHash <文件路径> -Algorithm SHA256`）。
3. 确认来源为官方 Release 后，再按当前系统 SmartScreen 界面的“更多信息 / 仍要运行”类选项放行。

---

## 8. 中文 Release Notes 草稿

```markdown
## Watchi M v<VERSION> — 接入自动更新

本次版本接入 Velopack 自动更新与安装体验，后续版本可直接在软件内完成检查与更新。

### 下载说明
- **普通用户推荐**：下载 **`WatchiM-win-Setup.exe`** 安装（支持自动更新、桌面与开始菜单快捷方式）。
- **便携用户**：下载 **`WatchiM-win-Portable.zip`** 解压即用（可写目录下支持 Velopack 便携版更新）。
- **免装运行环境**：本版本采用自包含发布（已内置 .NET 10 Desktop Runtime），安装版与便携版均无需系统额外安装 .NET 运行时。

### 旧版 ZIP 用户迁移步骤（一次性）
`v1.2` 及更早的普通 ZIP 压缩包无法自动升级。请执行一次以下操作：
1. 退出正在运行的旧版 Watchi M；
2. 从本页面下载并运行一次 `WatchiM-win-Setup.exe`；
3. 启动新版即可看到原有设置、音乐库和歌单完整保留（数据位于 `%AppData%\Watchi M`，安装/升级/卸载均不会删除）。

### 更新功能亮点
- 设置页新增「软件更新」卡片（支持「自动检查更新」与「自动下载更新」开关，默认开启）。
- 启动后延迟静默检查，24 小时节流且失败自动退避，不弹窗、不阻塞启动。
- 后台下载支持进度条与取消；播放音频期间绝不自动重启或打断播放。
- 下载完成后支持三种选择：**立即重启更新** / **退出时更新** / **稍后**（选择“稍后”后重启不会静默安装）。

### 安全提示
安装包暂未做商业代码签名，请务必确认下载地址为官方仓库 `https://github.com/hhgz039/Watchi-M/releases`。若系统出现 SmartScreen 提示，核对下载来源（及 SHA256）无误后按界面提示继续运行。
```

---

## 9. 迁移公告 / 博客草稿

```markdown
### Watchi M 即将开启应用内自动更新

从 `v<VERSION>` 起，Watchi M 引入 Velopack 安装器与自动更新机制：以后无需每次手动解压覆盖新版。

- **如何升级？** 老用户只需前往官方 GitHub Releases 下载并运行一次 `WatchiM-win-Setup.exe`，之后即可通过「设置 → 软件更新」自动检查和更新。
- **我的歌单和设置会丢吗？** 不会。所有配置、曲库索引与封面缓存都保存在 `%AppData%\Watchi M`，安装、升级和卸载都不会改动这些文件。
- **听歌时会突然重启吗？** 不会。更新只在后台下载，下载完成后由你决定是「立即重启更新」「退出时更新」还是「稍后」，即使选了“稍后”后重启软件也不会偷偷安装。
- **喜欢绿色版怎么办？** 每次发布仍会同步提供 `WatchiM-win-Portable.zip` 便携包。
```

---

## 10. 验收记录与待真机验证清单

### 已完成实测
- [x] `scripts/release.ps1` 拒绝四段版本号（`1.3.0.1`），单一 `-Version` 准确写入 `FileVersion` / `ProductVersion` / `sq.version`。
- [x] `framework-dependent` 与 `self-contained` 在隔离目录分别完成 `1.3.0` → `1.3.1` 打包，`vpk` 自动验证 `VelopackApp.Run()` 位于 `WatchiM.Program::Main`。
- [x] 两种模式的 `vpk delta patch` 还原包与原始 `1.3.1-full.nupkg` SHA256 完全一致。
- [x] 使用 `SimpleFileSource` 对 `framework-dependent` 完成了 `1.3.0` → `1.3.1` 检查与 delta 下载（`progress=70,100`），并由真实 `Update.exe apply` 在隔离便携目录完成原地升级（核心文件 SHA256 全部一致，`.portable` 保留）。
- [x] 阶段一 40/40 项自动化单元测试通过（含 `AppSettings` 兼容、24 小时节流与失败退避、生产 `GithubSource` 核对、`Deferred` / `ScheduledOnExit` / 取消下载）。

### 待真机 / 干净环境验证
- [ ] 干净 Windows 环境运行 `WatchiM-win-Setup.exe`：验证安装路径、桌面与开始菜单快捷方式、控制面板卸载入口、卸载后快捷方式与程序文件清理结果，以及 `%AppData%\Watchi M` 完整保留。
- [ ] 在**无 .NET Desktop Runtime** 的干净 Windows 虚拟机中实测 `.NET 10 self-contained` 安装版与便携版直接启动运行（无需弹出运行时安装提示）。
- [ ] 实测 GUI 模式下播放音频时检查/下载更新不爆音不中断，并依次验证「立即重启更新」「退出时更新（通过托盘退出再重开）」「稍后（重开不静默安装）」。
- [ ] 实测真实断网、GitHub 不可用 / 限流场景下无阻塞无弹窗，且 `%LocalAppData%\WatchiM\update.log` 正常记录。
- [ ] 实测旧版普通 ZIP（`v1.2`）解压至独立目录时的提示文案与 GitHub 链接跳转。
- [ ] 实测并记录未签名 `Setup.exe` 在目标 Windows 版本上的实际 SmartScreen 提示文案。
- [ ] 长时间播放稳定性与音频独占模式回归（确认更新功能未改变音质/帧率）。
