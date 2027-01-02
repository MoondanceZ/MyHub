# MyHub

> **自托管、局域网直连优先、跨网端到端加密的跨端个人桌面与硬件互联生态（Monorepo）**

MyHub 将 **Windows 电脑端（DeskHub）**、**Android 手机端（MobileHub）**、**ESP32-S3 桌面屏硬件（Esp32Hub）** 与 **自托管云端中枢（CloudHub）** 整合在同一仓库中，打通 **2K 远程桌面、多工具 AI 编程会话看板、低延迟无线语音输入桥接、跨端图文/文件/剪贴板互传、实时硬件监控与桌面副屏硬件联动**。

- **局域网零云端直连**：无需云服务器、无需注册账号，仅凭电脑端一个 `:8765` 统一端口即可同时直连手机与 ESP32-S3 桌面屏。
- **公网 P2P 打洞 + 端到端加密**：外出切 5G / 异地办公时，通过自托管 `CloudHub` 自动切换 **UDP P2P 直连 → 加密中继**，全程 `X25519 + ChaCha20-Poly1305` 端到端加密，云端零明文。
- **四端统一版本与自动发版**：下载开箱即用的最新四端安装包与固件 → [**GitHub Releases**](https://github.com/MoondanceZ/MyHub/releases)

---

## 模块总览

| 模块 | 定位 | 技术栈 | 详细文档 |
| :--- | :--- | :--- | :--- |
| **[DeskHub/](DeskHub/)** | Windows 桌面宿主：硬件监控、AI 会话中枢、声音桥接、远程桌面被控/主控、跨端互传、剪贴板、定时任务、ESP32 桌面屏管理 | `.NET 10 Native AOT` / `AwAUI` / `C++` / `WiX 5 MSI` | [DeskHub/README.md](DeskHub/README.md) |
| **[MobileHub/](MobileHub/)** | Android 随身伴侣：2K 远程桌面、AI 看板与图文远程回复、双向互传与剪贴板、电脑监控遥控、低延迟语音输入 | `Flutter` / `Dart` / `Kotlin` | [MobileHub/README.md](MobileHub/README.md) |
| **[Esp32Hub/](Esp32Hub/)** | 微雪 2.16 寸 ESP32-S3 AMOLED 触控桌面屏固件、共享 C++ 渲染协议与开源 3D 打印桌面充电底座 | `Arduino-ESP32` / `C++` / `ESP-IDF` / `3D CAD` | [Esp32Hub/README.md](Esp32Hub/README.md) |
| **[CloudHub/](CloudHub/)** | 轻量自托管云端中枢：在线主机注册、内置 `8096/UDP` STUN 打洞、端到端加密中继、AI 语音对话与 Web 管理台 | `.NET 10` / `ASP.NET Core` / `SQLite` / `Docker` | [CloudHub/README.md](CloudHub/README.md) |

---

## 直连与跨端联动架构

```mermaid
flowchart LR
    subgraph LAN["局域网直连（零云端依赖 · 统一单端口 :8765）"]
        PC["DeskHub (Windows PC)<br/>单端口网关 :8765"]
        Phone["MobileHub (Android)<br/>扫码 / PIN 一键配对"]
        S3["Esp32Hub (ESP32-S3 桌面屏)<br/>Wi-Fi TCP 直连"]
        PC2["另一台 DeskHub (PC)<br/>PC ↔ PC 远程桌面"]

        Phone <-->|"HTTP / WS · 2K 远程桌面<br/>文件互传 · 剪贴板 · 16kHz 语音"| PC
        S3 <-->|"90ms 协议探测 · 二进制帧<br/>监控曲线 · AI 提醒 · IO18 语音"| PC
        PC2 <-->|"局域网低延迟直连互控"| PC
    end

    subgraph WAN["跨网互联（外出 5G / 异地 Wi-Fi · 端到端加密）"]
        Cloud["CloudHub (自托管云端中枢)<br/>Web 管理台 · STUN :8096/UDP · 中继"]
        Phone -.->|"1. UDP P2P 打洞直连<br/>2. 自动降级 E2EE 中继"| Cloud
        PC2 -.->|"远程匹配码跨网互控"| Cloud
        Cloud -.->|"X25519 + ChaCha20-Poly1305<br/>云端仅转发密文"| PC
        S3 -.->|"脱离电脑独立 AI 语音对话"| Cloud
    end
```

### 三种联动模式如何协同工作

1. **局域网单端口直连（默认、最快、零配置）**
   - `DeskHub` 在本机仅开放一个统一端口 **`:8765`**，通过 `<0.1ms` 首字节协议嗅探同时承接两类客户端：
     - **MobileHub 手机端 / 另一台 DeskHub**：走 HTTP + WebSocket，支持扫码或 6 位 PIN 授权配对，承载实时硬件遥测、AI 会话同步与远程回复、双向文件/图片/剪贴板互传、硬件编码 2K/60fps 远程桌面、以及 16kHz PCM 低延迟语音桥接。
     - **Esp32Hub 桌面屏硬件**：走轻量化原始 TCP 二进制协议（90ms 探测分流），同步 CPU/内存/GPU 曲线、AI 任务运行/待确认亮屏提醒、以及按住实体键 `IO18` 或电脑开麦触发的无线语音输入。
   - **隐私优先**：局域网广播发现（UDP `48766`）默认关闭，公共 Wi-Fi 下不对外暴露主机，已配对设备直接通过 IP + 令牌安全重连。

2. **跨网自动切换（局域网直连 ↔ CloudHub P2P / 加密中继）**
   - 在 `DeskHub → 设备管理 → 云端互联` 填入自建 `CloudHub` 地址与设备 Token 后，配置会自动同步给已配对的 `MobileHub`。
   - 外出离开家/公司网络时，`MobileHub`（以及另一台 `DeskHub`）自动经 `CloudHub` 发起连接：
     - **优先 UDP P2P 直连打洞**（依托 `CloudHub` 内置 `8096/UDP` STUN 反射服务），延迟低且不占服务器带宽；
     - **打洞受限时自动降级为加密中继**，并内置带宽限速保护语音与控制不卡顿；
     - **全程端到端加密（X25519 密钥交换 + ChaCha20-Poly1305）**，服务器只负责信令撮合与密文透传，看不到任何桌面画面、文件或对话内容。

3. **多端日常高频联动场景**
   - **AI 编程全端联动**：电脑跑着 `Orca` / `Codex` / `Antigravity` / `WorkBuddy` / `DeepSeek` 时，**DeskHub** 统一聚合会话与剩余额度 → **ESP32-S3 桌面屏** 在桌角亮屏提醒「运行中 / 待确认」→ **MobileHub** 离开工位也能随时查看实时命令流、Diff、HTML 交互预览图，并直接发图文远程回复或一键采纳 AI 联想提问。
   - **无感语音听写联动**：电脑应用（如微信输入法 `Alt+Q` 或任意语音输入框）打开虚拟麦克风 `CABLE Output` 时，`DeskHub` 自动唤醒 **MobileHub** 或 **ESP32-S3 桌面屏** 开始收音，说话完毕自动把 16kHz 音频注入电脑输入法，无需摸键盘。
   - **跨端互传与剪贴板联动**：电脑右键「使用 DeskHub 发送到手机」或复制文字/截图，手机秒收；手机选图/文件/剪贴板直发电脑并自动落盘，支持局域网流式传输与云端 E2EE 分片传输。
   - **手机/PC 随时远控**：支持多显示器切换、横竖屏自适应、手机虚拟键盘/输入法直输、以及 Windows 系统级服务（`DeskHubRemoteService`）穿透操控管理员窗口、UAC 弹窗与锁屏界面。

---

## 各模块介绍与软件截图

### 1. DeskHub — Windows 桌面端中枢

采用 `.NET 10 Native AOT` + `AwAUI` + 原生 `C++` 渲染组件构建，单文件轻量启动，内置硬件监控、5 大 AI 工具会话管理、声音桥接、跨端互传、剪贴板历史、定时任务中心（含 AI 定时日报/脚本/提醒）、PC 远程桌面主控/被控，以及 ESP32-S3 桌面屏同款像素级实时模拟器。

<table>
  <tr>
    <td width="50%" align="center">
      <img src="docs/screenshots/deskhub-overview.png" alt="DeskHub 总览与桌面屏联动预览" /><br/>
      <sub><b>总览面板</b>：实时硬件曲线、AI 会话汇总、声音桥接与 ESP32-S3 桌面屏（纯白主题）实时预览</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/screenshots/deskhub-pairing.png" alt="DeskHub 统一端口扫码直连与安全设置" /><br/>
      <sub><b>统一接入 (:8765)</b>：二维码局域网直连、PIN、跨网匹配码与系统级远控开关</sub>
    </td>
  </tr>
  <tr>
    <td width="50%" align="center">
      <img src="docs/screenshots/deskhub-remote-pc.png" alt="DeskHub 远程电脑互控" /><br/>
      <sub><b>远程电脑 (PC ↔ PC)</b>：支持 60fps 硬编、局域网直连与 CloudHub 跨网互控</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/screenshots/deskhub-schedule.png" alt="DeskHub 定时任务中心" /><br/>
      <sub><b>定时任务中心</b>：支持 AI 定时任务、脚本执行、电脑控制与周期提醒</sub>
    </td>
  </tr>
</table>

---

### 2. MobileHub — Flutter Android 随身伴侣

一套界面打通 **语音桥接、跨端互传、AI 看板、电脑监控与 2K 远程桌面**，在局域网直连与 CloudHub 端到端加密云端之间无感切换。

<table>
  <tr>
    <td width="33.3%" align="center">
      <img src="docs/screenshots/mobilehub-pc.png" alt="MobileHub 电脑监控与远程桌面" /><br/>
      <sub><b>电脑监控与远控</b>：2K 硬编远程桌面、CPU/GPU/内存/网速监控、媒体音量与快捷遥控</sub>
    </td>
    <td width="33.3%" align="center">
      <img src="docs/screenshots/mobilehub-ai.png" alt="MobileHub AI 看板与远程交互" /><br/>
      <sub><b>AI 会话看板</b>：Codex/Gemini 额度、待确认高亮、实时命令流、图文与网页预览回复</sub>
    </td>
    <td width="33.3%" align="center">
      <img src="docs/screenshots/mobilehub-voice.png" alt="MobileHub 无线声音桥接" /><br/>
      <sub><b>声音桥接与 AI 语音</b>：16kHz 极速听写、电脑开麦自动收音与独立 AI 语音对话</sub>
    </td>
  </tr>
</table>

---

### 3. Esp32Hub — ESP32-S3 2.16 寸 AMOLED 桌面屏 & 开源 3D 充电底座

面向微雪 `ESP32-S3-Touch-AMOLED-2.16`（`480×480` 圆角方屏 AMOLED 触控显示 + `QMI8658` 自动旋转 + `ES7210` 双麦 + `ES8311` 扬声器 + `AXP2101` 电源管理），支持 **纯白 / 夜间 / 山水** 多套主题切换。连接 DeskHub 时是桌面 AI 提醒与硬件监控副屏，也可按住实体键 `IO18` 无线听写；脱离电脑后支持独立 Wi-Fi 时钟天气、未来 5 天预报、定时省电息屏与 CloudHub 独立 AI 连续对话。

仓库同步开源了适配嘉立创 3D 打印的桌面充电底座图纸（含 Type-C 压板与 `M2×12` 紧固结构），详见 [Esp32Hub/hardware/stand/README.md](Esp32Hub/hardware/stand/README.md)。

<table>
  <tr>
    <td width="33.3%" align="center">
      <img src="docs/screenshots/esp32-ai.png" alt="ESP32-S3 桌面屏 AI 会话总览（纯白主题）" width="260" /><br/>
      <sub><b>AI 会话与额度（纯白主题）</b>：实时显示 5 大工具运行/待确认状态与剩余额度</sub>
    </td>
    <td width="33.3%" align="center">
      <img src="docs/screenshots/esp32-monitor.png" alt="ESP32-S3 桌面屏系统监控（纯白主题）" width="260" /><br/>
      <sub><b>硬件监控（纯白主题）</b>：每秒同步 CPU/内存/GPU 占用、温度、功耗与上下行速率</sub>
    </td>
    <td width="33.3%" align="center">
      <img src="docs/screenshots/esp32-stand.png" alt="ESP32-S3 开源 3D 打印充电底座装配图" width="260" /><br/>
      <sub><b>开源 3D 打印底座</b>：嘉立创 3D 打印模型 + Type-C 压板装配图纸</sub>
    </td>
  </tr>
</table>

---

### 4. CloudHub — .NET 10 自托管云端中枢

轻量单进程服务端（内置 SQLite，支持 1Panel / Docker / Systemd 部署），为跨网远程桌面与移动控制提供 **在线主机注册、内置 `8096/UDP` STUN 打洞、端到端加密密文中继**，同时集成 **多厂商 ASR + LLM + TTS 统一 AI 语音中枢** 与开箱即用的 Web 管理台。

<p align="center">
  <img src="docs/screenshots/cloudhub-overview.png" alt="CloudHub Web 管理台总览" width="88%" /><br/>
  <sub><b>CloudHub Web 管理台</b>：实时查看在线主机、STUN 打洞状态、中继吞吐、AI 语音配置与设备 Token</sub>
</p>

---

## 快速开始

### 方式一：直接下载预编译安装包（推荐）

前往 [**GitHub Releases**](https://github.com/MoondanceZ/MyHub/releases) 下载对应版本的四端产物：
- **Windows 电脑端**：安装 `DeskHub-<ver>-win-x64.msi`，启动后即在 `:8765` 就绪。
- **Android 手机端**：安装 `MobileHub-<ver>-android.apk`，点击顶部连接栏扫描 DeskHub 二维码即可局域网直连。
- **ESP32-S3 桌面屏**：首次刷入 `S3Voice-<ver>-merged-0x0.bin`（`0x0`），日常保留配置升级仅刷 `S3Voice-<ver>-app0-0x10000.bin`（`0x10000`），详见 [Esp32Hub/README.md](Esp32Hub/README.md)。
- **自托管云端中枢（可选，跨网才需要）**：将 `CloudHub-<ver>-linux-x64.tar.gz` 部署至 Linux 服务器并开放 HTTP/WS 与 `8096/UDP`，详见 [CloudHub/README.md](CloudHub/README.md)。

### 方式二：从源码本地编译与测试

所有模块均为**开箱即编译**，克隆仓库后无需任何私密密钥即可直接构建：

```powershell
# 1. CloudHub 单元测试与发布
dotnet test CloudHub/tests/CloudHub.Tests/CloudHub.Tests.csproj

# 2. DeskHub 构建、WAN 加密自检与 MSI 打包
dotnet build DeskHub/DeskHub.csproj
dotnet run --project DeskHub/Checks/Checks.csproj -- --wan
powershell -NoProfile -ExecutionPolicy Bypass -File DeskHub/Installer/Build.ps1

# 3. MobileHub 单元测试与 Android APK 构建（无签名文件时自动回退 debug 签名）
Set-Location MobileHub
flutter pub get
flutter test
flutter build apk --release
```

更多架构细节与各模块开发规范见 [docs/CONTEXT.md](docs/CONTEXT.md) 与各自目录下的 `README.md`。

---

## 统一版本管理与 GitHub Actions 自动发版

仓库四端采用 **Git Tag 驱动统一版本号**（参考 `BeautyGit` 方案）：无论是**本地直接编译**还是 **GitHub Actions 流水线**，都会自动读取当前分支最近一个 `vX.Y.Z`（或 `vX.Y.Z-rc.1`）Git 标签作为四端程序内部与产物版本号（若以 ZIP 方式下载无 `.git` 时自动回退到根目录 [VERSION](VERSION)）：

- **CloudHub & DeskHub**：通过根目录 [Directory.Build.targets](Directory.Build.targets) 的 `ResolveGitTagVersion` 与 [Build.ps1](DeskHub/Installer/Build.ps1) 自动注入 `Version` / `FileVersion` / `AssemblyVersion`。
- **MobileHub**：[build.gradle.kts](MobileHub/android/app/build.gradle.kts) 自动从最新 Git 标签派生 `versionName` 与递增 `versionCode`（`X*10000+Y*100+Z`）。
- **Esp32Hub**：[build.ps1](Esp32Hub/build.ps1) 与 CI 编译前自动将标签同步写入 `S3Voice/Version.h`。

推送任意语义化标签 `vX.Y.Z`（例如 `git tag -a v2.0.2 -m "Release v2.0.2" && git push origin v2.0.2`）即自动触发 [.github/workflows/release.yml](.github/workflows/release.yml) 并行构建四端并发布 GitHub Release（附带 `SHA256SUMS.txt`）：

- `CloudHub-<X.Y.Z>-linux-x64.tar.gz`
- `DeskHub-<X.Y.Z>-win-x64.msi`
- `MobileHub-<X.Y.Z>-android.apk`
- `S3Voice-<X.Y.Z>-app0-0x10000.bin` & `S3Voice-<X.Y.Z>-merged-0x0.bin`

### MobileHub Android 正式签名说明（可选）

- **直接克隆 / Fork 编译**：无需配置任何密钥，Gradle 自动回退为 Android 默认 `debug` 签名，本地与 Fork 仓库 Actions 均可直接编出可安装 APK。
- **配置个人正式签名（实现本地与 CI 产物互相覆盖升级）**：
  - **本地构建**：参考 [MobileHub/android/key.properties.example](MobileHub/android/key.properties.example) 创建 `MobileHub/android/key.properties`（已被 `.gitignore` 忽略）。
  - **GitHub Actions**：在仓库 `Settings → Secrets and variables → Actions` 配置 `ANDROID_KEYSTORE_BASE64`、`ANDROID_KEYSTORE_PASSWORD`、`ANDROID_KEY_ALIAS`、`ANDROID_KEY_PASSWORD`（可选 `DEFAULT_CLOUDHUB_URL` 预填默认云端地址）。
