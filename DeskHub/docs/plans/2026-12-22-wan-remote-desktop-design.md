# WAN 远程桌面架构设计（基于 CloudHub 三层自适应传输）

日期：2026-12-22  
适用仓库：`CloudHub`（云端 .NET 10）、`DeskHub`（Windows .NET 10 + C++）、`MobileHub`（Flutter Android）

## 1. 目标与约束

- **目标**：在不改动现有 DXGI 采集、H.264/HEVC 硬件编码及 Android 异步 `MediaCodec` 渲染管线的前提下，打通跨公网（4G/5G、跨 Wi-Fi）一键直连远程桌面的闭环体验。
- **云服务器约束**：已部署 CloudHub 的云服务器公网带宽约 `3~10 Mbps`，因此必须坚持 **「LAN 优先 → 公网 UDP P2P 打洞直连 → 云端低码率中继兜底」** 的三层架构，避免视频流长期消耗云端带宽。
- **安全约束**：即使云服务器当前走公网 IP + HTTP（`:8095`），所有公网信令认证、键鼠控制与视频流均强制端到端加密（E2EE），云服务器仅作盲转发，无法解密桌面内容或伪造 PC 控制权。

## 2. 总体拓扑与三层选路

1. **第 1 层 · 局域网直连（`lan_ws`）**：优先快速探测局域网 IP（600ms 超时）；可达时直连现有 `ws://<lan_ip>:8766/ws/desktop`。
2. **第 2 层 · 公网 UDP P2P 直连（`wan_direct`）**：LAN 不可达时，MobileHub 通过 CloudHub 发起会话邀约；双方通过 CloudHub 内置 STUN（`8096/udp`）+ 公共 STUN 备用探测公网 `IP:Port` 并交换候选地址，执行 2.5s 双向 UDP 打洞。打通后视频流与键鼠直接在 PC ↔ 手机间走加密 UDP，同时关闭云端会话通道（云端零带宽占用）。
3. **第 3 层 · 云端中继兜底（`wan_relay`）**：遇到对称型 NAT 打洞超时，双方自动切换为在已有 CloudHub 会话 WebSocket 上透传端到端加密帧，并自动启用中继带宽保护（默认限速 ~3.5 Mbps，优先 HEVC + 1080p/720p 省流预设）。

## 3. CloudHub 云端模块（`CloudHub/src/CloudHub/Remote/`）

- **`UdpReflectorService`**（`CLOUDHUB_STUN_PORT`，默认 `8096/udp`）：标准 RFC 5389 STUN Binding 响应服务，返回 `XOR-MAPPED-ADDRESS` 与 `MAPPED-ADDRESS`。
- **`RemoteRegistry`**：纯内存线程安全注册表，管理在线 PC 主机（`hostId`、主机名、显示器摘要、局域网 IP、允许远程控制标记）与会话房间（信令缓冲 + 中继令牌桶限速 `CLOUDHUB_RELAY_MAX_KBPS`，默认 `4500`）。
- **API 与 WebSocket 端点**（均受 CloudHub 设备 `Bearer Token` 保护）：
  - `WS /ws/remote/host`：DeskHub 常驻长连接，注册在线状态并接收 `session_invite`。
  - `GET /api/remote/hosts/{hostId}/status`：MobileHub 查询已配对 PC 云端在线状态与显示器列表。
  - `POST /api/remote/sessions`：创建随机 `sessionId` 并通知目标 DeskHub。
  - `WS /ws/remote/session/{sessionId}?role=host|client`：同连接完成「阶段 1 信令交换 → 阶段 2（如需）中继密文透传」。

## 4. 端到端加密与互信认证（`WanCrypto`）

- **互信身份绑定**：局域网配对时 PC 已为手机签发高熵 `pairToken`。外网握手时双方各生成临时 **X25519（RFC 7748）** 密钥对与随机 16 字节 nonce，并通过 `HMAC-SHA256(pairToken, transcript)` 双向验签，防止公网中间人与未配对设备冒充。
- **前向安全会话密钥**：`IKM = X25519(myPriv, peerPub) || SHA256(pairToken)`，经 `HKDF-SHA256(salt = hostNonce || clientNonce)` 派生出 4 个独立 32 字节密钥：`hostToClientKey`、`clientToHostKey`、`punchKey`、`sessionTag`。
- **AEAD 数据加密**：全平台统一采用 **RFC 8439 ChaCha20-Poly1305**（12 字节单调递增 nonce + 16 字节认证标签），C# 与 Dart 实现均通过 RFC 官方测试向量校验，无操作系统 CNG 限制且零重型原生依赖。

## 5. UDP P2P 弱网视频与可靠控制协议（`WanProtocol`）

所有 UDP 报文均携带 4 字节 `sessionIdTag` + 1 字节 `type` + 8 字节 `pktNonce` + ChaCha20-Poly1305 密文与标签（总头部 29 字节），单包严格控制在 `<= 1220` 字节以内以规避公网分片：

- **`0x01 PUNCH_PING` / `0x02 PUNCH_PONG`**：带 `punchKey` 鉴权的 NAT 打洞探测与地址确认包。
- **`0x10 CTRL_DATA` / `0x11 CTRL_ACK`**：键鼠输入与控制 JSON 走带序号的轻量可靠 ARQ（80ms 快速重传，累计 ACK），低延迟且不被视频丢包阻塞。
- **`0x20 VIDEO_SHARD` / `0x21 VIDEO_FEC`**：将 20 字节头 + 视频帧按 `1140` 字节分片，每组最多 `K = 6` 个数据片附加 `1` 个 XOR 校验片（单组任意丢 1 包 0ms 立即本地恢复，无需等待重传 RTT）。
- **`0x22 VIDEO_NACK`**：某帧丢失超过 FEC 纠错能力且超过组帧窗口（35ms）时，丢弃残帧并立刻发送 `request_keyframe` 触发 PC 端 IDR 关键帧恢复，杜绝花屏与 TCP 队头阻塞。
- **`0x30 KEEPALIVE`**：每 3 秒保活 NAT 映射并统计 RTT / 丢包率。

## 6. 自动配置同步与验证计划

- **零手动手机配置**：DeskHub 在「设备管理 → 云端互联」提供 CloudHub 地址与设备 Token 配置；手机局域网扫码/PIN 配对或正常连接时，DeskHub 在响应中自动下发中继配置给 MobileHub 持久化。
- **验证矩阵**：
  1. `CloudHub.Tests`：STUN UDP 反射、主机上线查询、信令转发、中继回落与未授权拦截。
  2. `DeskHub/Checks`：RFC 7748 X25519、RFC 8439 ChaCha20-Poly1305、XOR FEC 丢包恢复、STUN 编解码测试。
  3. `MobileHub/test`：与 C# 一致的跨语言加密向量测试、FEC 组帧恢复测试与 `AdaptiveDesktopTransport` 状态机测试。
