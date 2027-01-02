# CloudHub · .NET 10 云端中枢

专为 `DeskHub`、`MobileHub` 和 ESP32-S3 桌面屏（`S3Voice`）设计的轻量级 .NET 10 云端中枢，统一提供公网远程桌面与控制中继、内置 RFC 5389 STUN 打洞辅助与云端 AI 语音助手服务，支持单容器部署到 **1Panel** / Docker，单文件 SQLite（`cloudhub.db`）持久化。

## 特性

- **极低资源占用**：单进程 `.NET 10` 服务，运行内存约 50–100 MB，适合轻量云服务器长期运行。
- **公网远程互联（DeskHub ↔ MobileHub / DeskHub）**：提供主机在线注册、云端 6 位 PIN 远距配对、端到端加密（`X25519 + ChaCha20-Poly1305`）控制与语音隧道、内置 STUN UDP P2P 打洞与中继兜底。
- **云端 AI 语音全链路**：内置 `mimo-v2.5-asr` 识别 + SSE 流式对话（自动禁用思考）+ `mimo-v2.5-tts` 首句并发分段合成 + 服务端 24 kHz → 16 kHz 流式重采样；文字对话也可随时指向自建 OpenAI 兼容网关。
- **内置工具调用（Tool Calling）**：支持北京时间查询、Open-Meteo 实时天气预报，以及向 ESP32 桌面屏下发音量/亮度/倒计时控制指令。
- **统一 WebSocket 语音通道（`/ws/voice`）**：支持 `pcm16`（16 kHz）和 `adpcm`（4:1 压缩，8 KB/s）两种音频编码，支持播报中途发 `abort` 秒断并取消后续 TTS。
- **轻量 Web 管理台**：按「服务概览 / 在线主机与中继 / 语音试聊 / 模型与语音 / 角色预设 / 对话日志 / 设备与 Token」分区展示，支持浅色云蓝 / 夜间深色主题、管理员密码初始化、密钥掩码保存与网页实时试聊。

---

## 1Panel 部署指南（推荐：预编译包 + 单容器无感升级）

无需在云服务器安装 .NET SDK，直接复用 [GitHub Releases](https://github.com/MoondanceZ/MyHub/releases) 的 `CloudHub-<ver>-linux-x64.tar.gz` 即可 3 分钟上线，后续升级仅需替换 `./app` 目录并重启容器。

### 1. 准备宿主机目录与程序包

在服务器创建 `/data/cloudhub` 目录（也可在 1Panel「文件管理」中操作）：

```bash
mkdir -p /data/cloudhub/app /data/cloudhub/data
# 下载 GitHub Releases 中的最新 CloudHub-x.y.z-linux-x64.tar.gz 后解压到 ./app
tar -xzf CloudHub-2.0.1-linux-x64.tar.gz -C /data/cloudhub/app
```

> 确认 `/data/cloudhub/app` 根目录直接包含 `CloudHub.dll`、`libe_sqlite3.so` 和 `wwwroot/`（不要多套一层子目录）。

### 2. 在 1Panel 创建容器编排

进入 **1Panel → 容器 → 编排 → 创建编排**（目录指向 `/data/cloudhub`），粘贴以下 `docker-compose.yml`：

```yaml
services:
  cloudhub:
    image: mcr.microsoft.com/dotnet/aspnet:10.0
    container_name: cloudhub
    restart: unless-stopped
    working_dir: /app
    command: ["dotnet", "CloudHub.dll"]
    ports:
      - "127.0.0.1:18095:8080"
      - "8096:8096/udp"
    environment:
      - TZ=Asia/Shanghai
      - ASPNETCORE_URLS=http://+:8080
      - CLOUDHUB_DATA_DIR=/data
      - CLOUDHUB_STUN_PORT=8096
      - CLOUDHUB_RELAY_MAX_KBPS=4500
    volumes:
      - ./app:/app:ro
      - ./data:/data
```

> **重要**：
> - `./data` 挂载存放 `cloudhub.db`，**任何升级或重建操作都禁止删除 `./data`**。
> - 如果不打算在 1Panel 配置反向代理，也可以将 `127.0.0.1:18095:8080` 改为 `8095:8080` 直接暴露端口（公网环境仍强烈建议套 HTTPS 反代）。

### 3. 配置 1Panel 反向代理与防火墙端口

1. **反向代理（HTTPS + WebSocket）**：
   - 进入 **1Panel → 网站 → 创建网站 → 反向代理**，代理目标填 `http://127.0.0.1:18095`；
   - 为站点配置 SSL 证书（HTTPS），并在反向代理配置中保留 WebSocket 透传头（1Panel 默认已包含 `Upgrade` / `Connection` 透传，确保 `/ws/*` 长连接正常）。
2. **放行防火墙与云厂商安全组**：
   - **TCP**：放行你反向代理对外开放的 HTTPS 端口（如 `443` 或 `8095`）；
   - **UDP**：放行 **`8096/udp`**（内置 RFC 5389 STUN 反射端口，供 DeskHub ↔ MobileHub 跨网远程桌面 UDP P2P 打洞使用）。

### 4. 初始化与部署后必检

1. 浏览器打开你的 CloudHub 地址，首次访问会提示**初始化管理员密码**；登录后在「设备与 Token」签发 `ch_` 设备令牌，填入 DeskHub「设备管理 → 云端互联」即可完成联动。
2. **健康检查**：
   ```bash
   curl -fsS https://<你的域名或地址>/api/health
   ```
   返回 `{"ok":true,"service":"CloudHub","version":"2.0.1",...}` 即表示运行正常。
3. **信令路由校验**：访问 `/api/remote/hosts/probe/status` 应返回 `401 Unauthorized`（非 `404`）。
4. **STUN 校验**：管理台左下角状态胶囊显示 **`STUN 8096/UDP 正常`**。

### 5. 日常升级与快速回滚（零数据风险）

```bash
cd /data/cloudhub
mkdir -p app_new
tar -xzf CloudHub-<新版本>-linux-x64.tar.gz -C app_new
mv app app_bak_$(date +%Y%m%d) && mv app_new app
# 在 1Panel 容器列表点击「重启」cloudhub 容器即可
```

若新版启动异常，只需 `mv app app_bad && mv app_bak_<日期> app` 并在 1Panel 重启容器即可秒级回滚。

---

## 方式二：源码 Docker Compose 构建部署

如果你希望直接在服务器从源码构建镜像（使用仓库内 `Dockerfile` 与 `docker-compose.yml`）：

```bash
cd CloudHub
docker compose up -d --build
```

默认映射 `8095:8080`（HTTP/WebSocket）与 `8096:8096/udp`（内置 STUN），持久化目录挂载 `./data:/app/data`。

---

## 环境变量说明

| 变量名 | 默认值 | 说明 |
| :--- | :--- | :--- |
| `CLOUDHUB_DATA_DIR` | `/app/data` | SQLite 数据目录（存放 `cloudhub.db`） |
| `CLOUDHUB_STUN_PORT` | `8096` | 内置 RFC 5389 STUN UDP 端口，设为 `0` 可关闭 |
| `CLOUDHUB_STUN_SERVERS` | `stun.miwifi.com:3478,stun.cloudflare.com:3478` | 逗号分隔的备用公共 STUN 列表 |
| `CLOUDHUB_RELAY_MAX_KBPS` | `4500` | 对称 NAT 回落中继时的单会话带宽上限（kbps） |

---

## 本地运行与测试

```powershell
dotnet test
dotnet run --project src/CloudHub
```

默认访问 `http://localhost:8095`（数据默认保存在 `./src/CloudHub/bin/.../data/cloudhub.db`，可通过 `CLOUDHUB_DATA_DIR` 指定路径）。

## WebSocket 协议摘要 (`/ws/voice`)

- **鉴权**：`Authorization: Bearer <DeviceToken>`（或查询参数 `?token=...`），可选 `X-Device-Id: <MAC>`。
- **客户端上行 JSON**：
  - `{"type":"hello","codec":"pcm16","sampleRate":16000,"roleId":"default"}`（`codec` 可选 `"adpcm"`）
  - `{"type":"start","tts":true}` → 开始录音，随后发送音频二进制帧
  - `{"type":"stop"}` → 结束录音并触发识别、对话与流式播报
  - `{"type":"text_turn","text":"今天天气怎么样","tts":true}` → 文字触发语音回复
  - `{"type":"abort"}` → 立即打断当前播报与未发送的 TTS 片段
- **服务端下行**：
  - JSON 事件：`ready` / `asr` / `text_delta` / `text_done` / `audio_start` / `audio_end` / `command` / `done` / `error`
  - 二进制音频帧：16 kHz 单声道 PCM16（或 IMA-ADPCM 块，首包携带 `sampleRate`/`blockAlign`）
