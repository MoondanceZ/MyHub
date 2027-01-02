# MyHub 项目上下文与架构备忘（CONTEXT）

> 本文档用于在 `D:\Workspace\MyHub` Monorepo 中快速接续开发上下文，汇总各端当前版本、网络协议、部署拓扑、硬件资料与核心约定。

## 1. 仓库结构与当前版本

| 目录 | 角色 | 当前版本 | 关键入口 |
| :--- | :--- | :--- | :--- |
| `CloudHub/` | .NET 10 云端中枢（远程桌面信令/中继、内置 STUN、AI 语音、Web 管理台） | `2.0.0` | `CloudHub/src/CloudHub/Program.cs` |
| `DeskHub/` | Windows 桌面端（声音桥接、设备管理、远程电脑、AI 看板、系统监控、跨端互传、剪切板、定时任务、远控宿主） | `2.0.0` | `DeskHub/DeskHub.csproj`、`DeskHub/Installer/Build.ps1` |
| `MobileHub/` | Flutter 手机端（局域网 & CloudHub 远程桌面、语音桥接、跨端互传、电脑监控、AI 看板） | `2.0.0+20000` | `MobileHub/lib/services/hub_controller.dart` |
| `Esp32Hub/` | ESP32-S3 2.16 寸 AMOLED 桌面屏固件、共享协议头文件、内置 `cJSON` 与嘉立创 3D 充电底座图纸 | `2.0.0` | `Esp32Hub/S3Voice/`、`Esp32Hub/hardware/stand/` |

---

## 2. 网络与协议架构

### 2.1 DeskHub 单端口统一网关（`:8765`）
- DeskHub 通过 `DeskHub/Net/UnifiedPortGateway.cs` 在**唯一端口 `8765`** 上并发承接所有局域网流量（旧 `8766` 端口已彻底移除）：
  - **HTTP / WebSocket**（`<0.1ms` 零等待分流）：`/api/*`、`/ws`（控制/遥测）、`/ws/desktop`（远程桌面）、`/ws/voice`（鉴权 PCM16 语音流）。
  - **ESP32-S3 硬件二进制流**（90ms 首字节探测，原有桌面屏固件**无需重烧**即可直连 `:8765`）。
- 局域网发现使用 UDP `48766`，默认关闭（`LanDiscoveryEnabled = false`，避免在公共/多人局域网对外广播暴露本机）；用户可在「远程电脑」或「设备管理 → 手机设备」按需开启，关闭状态下已配对设备仍支持扫码/手动 IP/鉴权直连。

### 2.2 CloudHub 公网互联（端到端加密 E2EE）
- **线上部署**：自有云服务器（1Panel 托管，具体节点与面板地址保存在本地环境，不写入仓库）
  - HTTP/WS 入口：`https://<CLOUDHUB_HOST>:8095`
  - 内置 RFC 5389 STUN UDP 反射端口：`8096/udp`
  - 详细原子更新与回滚步骤见 `CloudHub/AGENTS.md`（数据库默认 `cloudhub.db`）。
- **加密与隧道**：
  - 握手认证：X25519 密钥交换 + HMAC(`pairToken`) 双向认证 + HKDF-SHA256 派生会话密钥 + ChaCha20-Poly1305 AEAD。
  - **控制与语音隧道**（`kind: "control"`）：复用同一 E2EE WebSocket 隧道，`RelayChannelControl = 1` 承载 JSON 控制/遥测/AI 看板/文字互传，`RelayChannelVoice = 3` 承载 16kHz PCM16 加密语音流（支持云端模式下直接按住说话触发电脑声音桥接）。
  - **远程桌面三层自适应传输**：局域网 WS 直连 → 公网 UDP P2P 打洞直连（含 XOR FEC 抗丢包）→ CloudHub E2EE 中继兜底。
  - **云端远距配对（防跨用户暴露）**：`GET /api/remote/hosts` 对普通客户端不再枚举全服主机（仅管理员后台可见）；客户端对已配对电脑按 `GET /api/remote/hosts/{hostId}/status` 定点查在线状态，跨网新增配对统一使用目标电脑的**远程匹配码**（`设备代码-6位PIN`）经 `POST /api/remote/pair` 核验签发。局域网仍保留 UDP `48766` 自动发现。

---

## 3. 核心界面与配置约定

- **CloudHub 全局唯一配置源**：统一在 DeskHub「设备管理 → 云端互联」配置站点地址与脱敏 Device Token；AI 助手（CloudHub 站点模式）、ESP32 桌面屏同步与手机端 AI 语音均共用此配置，不再单独填写。
- **DeskHub 页面职责**：
  - 「声音桥接」仅保留音频通道、桥接设置与实时语音输入源。
  - 「设备管理」顶部四分类（零重复职责分离）：`连接与授权`（本机二维码 / PIN / 通用远程匹配码、已授信连入本机的手机与电脑、允许远程控制开关[默认开启，关闭立即拒绝新连入并断开当前会话]、局域网发现开关[默认关闭]、统一接入端口） / `远程电脑`（主动远控目标电脑工作台：独立 D3D11 + Media Foundation HEVC/H.264/JPEG 低延迟窗口、局域网 WS → UDP P2P → CloudHub E2EE 三层自适应、无感本机复制→目标机粘贴、系统热键透传 `Ctrl+Alt+Home`、远程匹配码与手动 IP 配对） / `云端互联`（CloudHub 节点全局唯一配置） / `ESP32 设备`（桌面屏界面与外设配置）。
  - 「跨端互传」独立承担文件/图片/截图与文字消息收发。
- **MobileHub 特色交互**：
  - 「连接电脑」弹窗中每台已配对电脑合并为单张卡片，同时展示局域网与 CloudHub 状态并支持一键切换。
  - 「语音输入」页支持局域网与 CloudHub 云端双通道按住说话，外围带双层径向渐变呼吸光效。
  - 「远程桌面」横屏右侧「更多」菜单与设置面板均支持一键隐藏/显示左上角状态浮层。

---

## 4. 嘉立创 3D 打印桌面充电底座资料

已从旧工作树 `打印嘉立创底座` 完整迁移至 `Esp32Hub/hardware/stand/`：
- `S3Voice-Dock-20deg.stl`：20° 倾角桌面充电底座主体（适配微雪 2.16 寸屏与仁朝 PD140W 立体弯 USB-C 线，前挡边 1.5mm 已校核显示净空）
- `S3Voice-Retainer-M2.stl`：双 M2 免垫片浮动压盖（可拆卸夹持 USB-C 弯头）
- `S3Voice-Dock.pdf`：等比例装配与尺寸校核图纸
- `stand.py`：参数化建模与出图脚本
- `preview.png` / `assembly.png` / `README.md`：渲染预览、装配图与打印参数说明

---

## 5. 构建、安装与安全约束

- **CloudHub**：`dotnet test CloudHub/tests/CloudHub.Tests/CloudHub.Tests.csproj`（线上为 Debian `linux-x64`，发布须带 `-r linux-x64 --no-self-contained`）。
- **DeskHub**：`dotnet build DeskHub/DeskHub.csproj`（Native AOT 打包执行 `DeskHub/Installer/Build.ps1`，本地安装目录 `D:\DeskHub\`，启动须用 `Win32_Process.Create` 脱离会话）。
- **MobileHub**：`Set-Location MobileHub; flutter test; flutter build apk --release`，支持无线 ADB 安装至 `Xiaomi 14 Ultra`。
- **ESP32-S3 烧录**：务必查阅 `Esp32Hub/README.md`，仅写 `app0 (0x10000)`，严禁自动整片覆盖。
- **安全**：严禁提交真实 Token（`ch_` / `vh_`）、API Key、SQLite 数据库文件及二进制安装包。
