## Watchi M v1.3.1 — 新增自定义安装位置支持

> 标签：`v1.3.1`（Velopack SemVer 包版本：`1.3.1`）

本次小版本在 `v1.3` 的基础上新增**自定义安装位置**（安装前自选 + 软件内一键迁移）能力；已安装 `v1.3` 的用户可直接通过软件内自动更新获取本次升级（增量包约 0.3 MB）。

### 新增功能
- **软件内查看与迁移安装位置**：
  - 在快捷设置与音乐库设置页的「软件更新」卡片中新增「安装位置」信息栏，支持一键 **打开目录** 与 **更改位置**；
  - 选择目标盘符/文件夹（非空文件夹会自动新建 `WatchiM` 子目录）并校验可写权限后，后台完整复制程序文件，同步更新桌面/开始菜单快捷方式与控制面板卸载信息，迁移完成自动重启并清理原安装目录；
  - 完整保留 `%AppData%\Watchi M` 中的个人设置、音乐库索引、歌单与专辑封面。
- **安装前自选安装目录引导**：
  - 新增 `WatchiM-CustomInstall.bat` 引导脚本：将其与 `WatchiM-win-Setup.exe` 放在同一目录双击即可弹出系统文件夹选择器，并自动调用 `WatchiM-win-Setup.exe --installto "<所选目录>"` 安装；
  - 仍支持直接命令行运行 `WatchiM-win-Setup.exe --installto "D:\Apps\WatchiM"`。

### 升级与下载说明
- **已有 `v1.3` 用户**：在设置「软件更新」点击「检查更新」（或等待自动检查）即可通过增量包 `WatchiM-1.3.1-delta.nupkg` 快速升级。
- **全新安装 / `v1.2` 及更早 ZIP 用户**：下载 `WatchiM-win-Setup.exe`（默认安装）或连同 `WatchiM-CustomInstall.bat` 放在一起双击自选安装路径；便携版可下载 `WatchiM-win-Portable.zip`。
- **免装运行环境**：自包含内置 `.NET 10.0.16` Windows Desktop Runtime，无需额外安装运行环境；安装包未签名，请仅从官方仓库 `https://github.com/hhgz039/Watchi-M/releases` 下载并核对 SHA256。
