# CloudHub 开发与 1Panel 云端部署约定

## 1. 服务器现状与目录拓扑

CloudHub 运行在自有云服务器 `<CLOUDHUB_HOST>`（如部署在 1Panel，管理面板地址为 `http://<CLOUDHUB_HOST>:<1PANEL_PORT>/`，开启安全入口登录并需先在浏览器中保持已登录状态）。

- **容器名称**：`cloudhub`
- **基础镜像**：`mcr.microsoft.com/dotnet/aspnet:10.0`（Debian/Ubuntu `linux-x64`，非 Alpine，发布时必须指定 `-r linux-x64`）
- **宿主机目录**：`/data/cloudhub`
  - `./app` → 挂载为容器 `/app:ro`（存放 `dotnet publish` 产物，主程序为 `CloudHub.dll`）
  - `./data` → 挂载为容器 `/data`（存放 SQLite 数据库 `cloudhub.db`；**任何部署都禁止删除或覆盖此目录**）
  - `./docker-compose.yml` → 1Panel 编排文件
- **端口映射**：
  - `127.0.0.1:18095:8080`（宿主机反代对外提供 `https://<CLOUDHUB_HOST>:8095` HTTP/WebSocket 入口）
  - `8096:8096/udp`（内置 RFC 5389 STUN 反射端口，用于 DeskHub ↔ MobileHub 公网远程桌面 UDP P2P 打洞）
- **关键环境变量**：
  - `TZ=Asia/Shanghai`
  - `ASPNETCORE_URLS=http://+:8080`
  - `CLOUDHUB_DATA_DIR=/data`
  - `CLOUDHUB_STUN_PORT=8096`
  - `CLOUDHUB_RELAY_MAX_KBPS=4500`

## 2. 标准部署流程（打包或下载 Release + 1Panel 无感替换）

### 第一步：获取 `linux-x64` 发布包（二选一）

- **方式 A（推荐）**：直接从 GitHub Releases 下载对应版本的 `CloudHub-<ver>-linux-x64.tar.gz`。
- **方式 B（本地打包）**：在 `CloudHub/` 目录执行（PowerShell）：

```powershell
# 1. 运行全量单元与集成测试
dotnet test tests/CloudHub.Tests/CloudHub.Tests.csproj --nologo -v minimal

# 2. 发布 linux-x64 产物（与线上 mcr.microsoft.com/dotnet/aspnet:10.0 匹配）
$pubDir = Join-Path $env:TEMP "cloudhub-publish"
$tarPath = Join-Path $env:TEMP "cloudhub-app.tar.gz"
if (Test-Path $pubDir) { Remove-Item $pubDir -Recurse -Force }
if (Test-Path $tarPath) { Remove-Item $tarPath -Force }

dotnet publish src/CloudHub/CloudHub.csproj -c Release -r linux-x64 --no-self-contained -o $pubDir --nologo -v minimal
tar -czf $tarPath -C $pubDir .
```

确认归档根目录直接包含 `CloudHub.dll`、`libe_sqlite3.so` 和 `wwwroot/`（不是多一层子目录）。

### 第二步：通过已登录 1Panel（或 `ego-browser`）原子替换 `./app`

使用 `ego-browser` 操作已登录 1Panel 时（注意：若新标签页被扩展接管，先 `const page = await task.newPage()` 再 `goto("http://<CLOUDHUB_HOST>:<1PANEL_PORT>/containers/container")`），按以下原子步骤更新（以下用 `$BASE` 表示线上宿主机目录，如 `/data/cloudhub`）：

1. **上传归档**：通过 1Panel 文件管理或 `POST /api/v1/files/upload`（`FormData`: `file=cloudhub-app.tar.gz`, `path=$BASE`, `overwrite=true`）上传至 `$BASE/cloudhub-app.tar.gz`。
2. **解压到暂存目录**：新建 `$BASE/app_new`，调用 `POST /api/v1/files/decompress`（`type: "tar.gz"`, `dst: "$BASE/app_new"`），核对其中存在 `CloudHub.dll`。
3. **备份并原子切换**：
   - 将旧版 `$BASE/app` 重命名为 `$BASE/app_bak_<YYYYMMDD>`（调用 `/api/v1/files/rename`）。
   - 将 `$BASE/app_new` 重命名为 `$BASE/app`（若失败立即将备份目录改回 `$BASE/app`）。
   - 删除临时压缩包 `$BASE/cloudhub-app.tar.gz`。
4. **重启或更新编排**：
   - 仅代码更新（启动命令已是 `CloudHub.dll`）：在 1Panel 容器列表重启容器（`POST /api/v1/containers/operate`）。
   - 涉及端口或环境变量变更：调用 `POST /api/v1/containers/compose/update` 更新 `$BASE/docker-compose.yml` 并自动重建容器。
5. **收尾清理**：使用 `ego-browser` 完成后必须在新一轮执行 `await task.finish({ keep: [] })`，不要关闭用户自己打开的标签页。

线上 `docker-compose.yml` 参考模板：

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

### 第三步：部署后必检项

1. **HTTP 健康检查**：
   ```powershell
   Invoke-WebRequest -Uri "https://<CLOUDHUB_HOST>:8095/api/health" -UseBasicParsing
   ```
   期望返回 `200 OK` 与 `{"ok":true,"service":"CloudHub",...}`。
2. **远程桌面信令路由检查**：
   请求 `GET https://<CLOUDHUB_HOST>:8095/api/remote/hosts/probe/status`，期望返回 `401 Unauthorized`（而非 `404`）。
3. **STUN `8096/udp` 连通性检查**：
   向 `<CLOUDHUB_HOST>:8096` 发送 20 字节 RFC 5389 Binding Request，期望收到 44 字节 `0x0101` 响应并解析出本机公网 `IP:Port`。
4. **容器状态核对**：在 1Panel 确认容器处于 `running` 状态且 `RestartCount` 为 `0`。

## 3. 快速回滚方案

若新版本启动异常：
1. 在宿主机目录将当前 `app` 重命名为 `app_bad`，将 `app_bak_<YYYYMMDD>` 改回 `app`。
2. 在 1Panel 重启容器并复检 `/api/health`。
3. 严禁删除 `./data` 中的 SQLite 数据库文件（`cloudhub.db`）。

## 4. Git 提交约定

- 遵循仓库根目录 `AGENTS.md` 约定：修改 CloudHub 代码或文档后，先运行 `dotnet test` 通过，再自动创建本地 Git 提交并推送到 `origin`；严禁提交 `out/`、构建产物、数据库或密钥。
