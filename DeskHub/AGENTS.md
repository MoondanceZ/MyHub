# Git 提交约定

完成一次会话中的工作后，如果本仓库有本次任务产生的变更，先检查差异并运行相关验证，再自动创建本地 Git 提交，无需另行确认。没有变更时跳过提交。

- 仅提交本次任务相关的文件或改动，保留用户的其他未提交和已暂存内容。不要提交密钥、日志或构建产物。
- 如果同时修改了 DeskHub 和 waveshare，在两个仓库中分别提交。提交后检查工作区状态，向用户报告各自的提交 ID 和遗留问题。
- 仅在用户明确要求时推送到远程仓库。用户当次另有要求时按当次要求执行。

# 发布打包约定

固件烧录和 MSI 打包的完整步骤见相邻仓库 [waveshare README](../waveshare/README.md#构建与烧录)，本仓库入口见 [生成安装包](README.md#生成安装包)。修改 `waveshare/S3Voice` 共享头文件后，须重新发布以更新 `DeskHub.Panel.dll`，不要复用旧的发布目录。

后续发布 DeskHub 时，统一使用 WiX 5 安装包脚本打包，不再只导出零散目录或 zip：

- 先提交本次改动（确保版本信息带最新提交哈希），再执行 `powershell -ExecutionPolicy Bypass -File Installer/Build.ps1`，生成 `out/DeskHub-<version>-win-x64.msi`（如需复用刚完成的 Native AOT 发布目录可加 `-SkipPublish`）；打包完成后直接静默升级安装（`msiexec /i <msi> /qn /norestart`）并独立拉起新版 `DeskHub.exe` 验证运行版本。
- 安装包为当前用户（perUser）单文件 MSI，默认安装到 `D:\DeskHub`，并通过 `HKCU\Software\DeskHub\InstallDir` 记住上一次安装目录；升级/卸载时自动关闭运行中的 `DeskHub.exe`，并保留/同步已开启的开机自启路径。
