# MobileHub

Flutter 手机端多功能联机伴侣，与 Windows 桌面中心 **DeskHub**（`../DeskHub`）配合使用。

## 核心功能
- **顶部常驻连接条**：未连接时点击直接弹出连接抽屉，支持局域网 UDP 自动发现、扫一扫 DeskHub 二维码一键配对、6 位 PIN 码配对与手动 IP 连接，以及多台电脑快速切换。
- **语音中心**：
  - **语音输入**：低延迟 TCP 16kHz PCM 声音桥接（兼容微信输入法/VB-CABLE）、24 柱实时声纹、按住说话与上滑锁定免提、电脑开麦自动收音、静音与增益调节。
  - **AI 语音对话**：直接复用电脑 DeskHub 已配置的 CloudHub 或自定义对话/ASR/TTS 模型与角色音色。
- **双向互传与内容桥**：类似 LocalSend 的局域网流式文件与照片互传（支持 Android 系统「分享菜单」直传）、跨端剪贴板（支持推送后自动粘贴到光标处）、拍文档直传、扫一扫直传（网址可选在电脑浏览器打开）。
- **AI 看板**：实时同步 DeskHub 监控的 Codex / Antigravity / Orca / WorkBuddy / DeepSeek 会话与剩余额度，支持离座震动与通知提醒、双向同步已读。
- **电脑监控与遥控**：实时查看 CPU / GPU / 内存 / 局域网状态，远程调节电脑主音量与媒体播放，内置锁屏、息屏、一键静音、截屏取图、自定义快捷键宏。
- **双主题切换**：右上角设置齿轮与「电脑」页底部卡片双入口，支持「跟随系统 / 云蓝浅色 / 夜间深色」。

## 开发与打包

```powershell
cd MobileHub
flutter pub get
flutter analyze
flutter test
flutter build apk --release
```

APK 输出位置：`build/app/outputs/flutter-apk/app-release.apk`。
