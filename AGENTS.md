# MyHub Monorepo 开发与提交约定

## 1. 仓库结构

- `CloudHub/`：.NET 10 云端中枢（1Panel 部署流程见 `CloudHub/AGENTS.md`）
- `DeskHub/`：Windows 桌面客户端（Native AOT + WiX MSI 打包脚本 `DeskHub/Installer/Build.ps1`）
- `MobileHub/`：Flutter 手机客户端（`flutter test` + `flutter build apk --release`）
- `Esp32Hub/`：ESP32-S3 2.16 寸 AMOLED 桌面屏固件、共享渲染协议头文件（`Esp32Hub/S3Voice/`）与内置 `cJSON`

## 2. Git 提交约定

- 完成一次会话中的工作后，先检查差异并运行对应模块的构建/测试验证，再自动创建本地 Git 提交并推送到远程仓库 `origin`，无需另行确认。没有变更时跳过提交。
- 仅提交本次任务相关改动，保留用户的其他未提交/已暂存内容；严禁提交密钥、Token、数据库（`*.db`）、日志、安装包（`*.msi` / `*.apk`）或构建产物（`bin/`、`obj/`、`out/`、`build/`）。

### 工作树合并统一使用 Rebase

所有 Git 工作树（包括 Orca 工作树）的功能分支合入目标分支时，统一使用 Rebase，保留独立提交，禁止创建合并提交或使用 Squash。默认目标为 `main`，指定其他目标时替换下文中的 `main`。

1. 先检查两个工作树的状态，保留未提交的改动。执行 `git fetch origin`，在主工作树运行 `git merge --ff-only origin/main` 同步目标分支。若本地与远程已分叉，先核对差异，禁止直接覆盖。
2. 在功能工作树运行 `git rebase main`。逐个解决冲突并用 `git rebase --continue` 继续。无法判断如何处理时暂停并说明冲突，禁止跳过提交或改用普通合并。
3. 在功能工作树检查变基后的差异，确认 `git rev-list --merges main..HEAD` 无输出，并运行相关模块的验证。
4. 本地合入时，在主工作树执行 `git merge --ff-only <功能分支>`，再执行 `git push origin main`。通过 GitHub PR 合入时，推送功能分支并选择 **Rebase and merge**。

若目标分支有新提交导致无法快进，重新同步并变基，禁止强推目标分支。若需改写已推送的功能分支，先确认远端没有他人的新增提交，仅对该功能分支使用 `git push --force-with-lease`。

## 3. 硬件烧录与桌面端打包

- ESP32 桌面屏烧录前查阅 `Esp32Hub/README.md`：日常升级先留存旧应用，核对板型、分区表与启动选择，仅写 app0（`0x10000`），禁止自动转为整片覆盖。
- 打包发布 `DeskHub` 时执行 `DeskHub/Installer/Build.ps1`；当 `Esp32Hub/S3Voice/*.h` 共享头文件发生变化时重新完整发布，避免使用 `-SkipPublish` 打入旧版预览组件。打包生成 MSI 后默认直接静默升级安装（`msiexec /i <msi> /qn /norestart`）并独立拉起运行新版 `DeskHub.exe`。
