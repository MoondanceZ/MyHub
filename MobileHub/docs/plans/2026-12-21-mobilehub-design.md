# MobileHub ↔ DeskHub 联机架构与功能设计

## 1. 产品定位
- **MobileHub**（`D:\Workspace\Test\MobileHub`）：Flutter 移动端伴侣（首版主攻 Android，代码保持跨平台兼容），与 Windows 端 **DeskHub**（`D:\Workspace\Test\DeskHub`）组成局域网互联生态。
- 视觉延续 DeskHub「云蓝浅色」与「夜间深色」主题，支持「跟随系统 / 云蓝浅色 / 夜间深色」三档切换。

## 2. 界面布局（顶部连接条 + 4 主 Tab + 双抽屉）
- **顶部常驻连接条**：
  - 未连接态：显示「未连接电脑 · 点击连接」，点击直接弹出连接抽屉（局域网发现列表 + 扫一扫连接 + 手动 IP）。
  - 已连接态：显示主机名、IP、实时延迟与状态，点击可断开/切换电脑/再扫新电脑。
  - 右侧图标：AI 提醒铃铛（带待确认角标）+ 设置齿轮（主题与偏好抽屉）。
- **Tab 1 · 语音**：分段切换「语音输入」与「AI 语音对话」；下半屏拇指热区「按住说话 / 锁定免提」、24 柱实时声纹、电脑开麦自动收音开关、静音/增益/电平测试。
- **Tab 2 · 互传**：顶部四宫格（选文件、发照片、拍文档、扫一扫）、跨端剪贴板（双向文本/图片 + 自动粘贴开关）、局域网高速传输队列与记录、Android 系统分享菜单直传。
- **Tab 3 · AI 看板**：Codex / Antigravity Gemini 剩余额度、待确认琥珀横幅、来源筛选、会话列表、离座震动通知提醒与双向已读同步。
- **Tab 4 · 电脑**：CPU/GPU/内存/网速实时监控、系统主音量与媒体控制、3×2 快捷遥控宏（锁屏、息屏、一键静音、截屏取图、切音频输出、自定义宏）、底部「外观主题与 App 设置」入口。

## 3. 双通道联机协议
1. **语音低延迟通道（TCP 8765，复用 `BridgeServer`）**：
   - 保持 5 字节帧头 `[type:1][len:4 BE][payload]`，16kHz / 单声道 / PCM16 LE。
   - 新增 `deskhub-mobile-mic-start` 支持电脑应用开麦触发手机自动收音（不模拟 Alt+Q）。
2. **MobileHub 互联服务（TCP/HTTP+WebSocket 8766 + UDP 48766）**：
   - **UDP 发现（48766）**：被动广播 + 主动探测响应，返回 `hostId`、`name`、`ip`、`voicePort`、`hubPort`、`version`。
   - **安全配对**：
     - 扫码配对：`mobilehub://connect?host=...&voicePort=8765&hubPort=8766&hostId=...&name=...&pairToken=...`
     - PIN 配对：局域网发现后输入 DeskHub 显示的 6 位数字配对码换取持久化设备 Token。
   - **WebSocket (`/ws?token=...`)**：实时双向推送（AI 会话/额度/提醒、硬件遥测、剪贴板同步、文件推送通知、语音桥接/自动收音指令、心跳 RTT）。
   - **HTTP 流式接口**：`/api/files/upload`、`/api/files/{id}`、`/api/files/list`、`/api/clipboard`、`/api/remote`、`/api/ai/read`、`/api/assistant/info`、`/api/assistant/turn`。
