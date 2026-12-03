# Emby.Plugin.Link — Emby 媒体库联动插件

类 ETK 通信桥：装在 Emby 进程内的插件，向上联动外部服务提供 **媒体库事件推送** 与 **联动回调控制** 两条通道，全面替代 Webhook 方案。

## 架构

```
┌─────────────┐   事件订阅(ILibraryManager)   ┌──────────────┐
│ Emby Server │ ───────────────────────────► │  插件 DLL     │
│             │   ◄─ 回调REST(/api/link/*) ── │ (进程内)      │
└─────────────┘                              └──────┬───────┘
                                                    │ HTTP POST (X-Link-Token)
                                                    ▼
                                             ┌──────────────┐
                                             │  联动服务     │
                                             │ (ETK 类后端)  │
                                             └──────────────┘
```

## 功能

| 通道 | 方向 | 说明 |
|------|------|------|
| 事件推送 | 插件 → 联动服务 | `ItemAdded/ItemUpdated/ItemRemoved` 去抖合并后 POST `{ServerUrl}/api/link/events` |
| 全量对账 | 插件 → 联动服务 | 计划任务或回调触发，分批（200条/批）推送全库快照 `batchType=reconcile` |
| 回调控制 | 联动服务 → 插件 | `ping` / `libraries` / `refresh` / `reconcile` |

### VICETK NFO 元数据体系（1.0.2.0+）

对齐 ETK MediaInfo Bridge 的用户可见能力——插件以 "VICETK NFO" 名义注册为 Emby 元数据提供器，出现在媒体库设置的三处下拉中：

| 位置 | 接口 | 作用 |
|------|------|------|
| 元数据获取器 | `IRemoteMetadataProvider`（Movie/Series/Season/Episode 四子类，Order=-100 排最前） | 刷新条目时从本地 NFO 解析中文元数据（plot/演员+tmdbid/uniqueid），命中即优先采用，未命中回落 TheMovieDb |
| 元数据读取器 | `ILocalMetadataProvider`（四子类，优先于官方 Nfo） | 媒体库扫描时读取 `.nfo` |
| 元数据保存器 | `IMetadataSaver`（四子类） | **保护性写入，防覆写**：NFO 已存在且非用户显式编辑（自动导入/下载触发）→ 拒绝写入，保留 VICETK 中文化数据；用户编辑 → XmlDocument DOM 合并，仅更新编辑字段，actor/tmdbid/VICETK 节点原样保留；NFO 不存在 → 全新 Kodi 格式（`lockdata=true`）。原子写入 + `.vicetk_bak` 备份 |

数据源适配：ETK 经 HTTP 查 ETK 服务端；VICETK 无对应 API，但 `write_nfo:true` 已把刮削成果（标准 Kodi NFO + 海报）落盘到媒体目录，故直接读本地 NFO。

### 自动部署（1.0.1.0+，类 ETK Docker Socket 方案）

配套 link-service（与 Emby 同宿主机，挂载 `docker.sock`）零手动完成：定位 Emby 容器 → 旧 DLL 备份 `.bak` → `put_archive` 写入 → 容器重启 → 轮询 `/Plugins` 确认加载 → REST 回写配置 → ping 验证。SSH 仅为跨机场景的可选通道。

```bash
docker exec link-service python3 /app/link_service.py install \
    --emby-url http://<emby-host>:8096 --api-key <KEY> --force-deploy
```

## 接口契约

### 出站：POST `{ServerUrl}/api/link/events`

请求头：`X-Link-Token: {ApiKey}`，`Content-Type: application/json`

```json
{
  "serverName": "Link",
  "batchType": "event",            // event | reconcile
  "timestamp": "2026-12-04T02:00:00.000Z",
  "events": [
    { "id": "32位guid", "name": "片名", "type": "Movie|Series|Season|Episode",
      "path": "/media/xx.mkv", "eventType": "Added|Updated|Removed|Reconcile" }
  ]
}
```

### 入站：`/api/link/{command}`（免登录，需 `X-Link-Token: {EventToken}` 头或 `?token=` 参数）

| 指令 | 方法 | 参数 | 返回 |
|------|------|------|------|
| `ping` | GET/POST | - | `{status, plugin, version}` |
| `libraries` | GET | - | `{libraries:[{name, collectionType, itemId, locations[]}]}` |
| `refresh` | GET/POST | `ItemId=32位guid` | `{status:"refreshing", itemId}` |
| `reconcile` | GET/POST | - | `{status:"scheduled"}`（异步唤醒全量对账） |

带 Emby 登录态时也可走 `/emby/plugin/link/{command}`。

## 安装

### 方式一：一键自动安装（推荐，类 ETK 自动部署）

配套联动服务端 `link-service/link_service.py`（Python 3.8+，零第三方依赖）：

```bash
# 启动联动服务（事件接收 + 插件分发 + 远程安装 API）
python link-service/link_service.py serve --port 5257

# 一键安装到 Emby（与 Emby 同机时加 --dll-dir 直写插件目录）
python link-service/link_service.py install \
    --emby-url http://127.0.0.1:8096 \
    --emby-user admin --emby-pass <密码> \
    --dll-dir --restart
```

安装流程自动完成（已通过 MockEmby 端到端测试验证）：

1. **自动鉴权**：`AuthenticateByName` 获取 AccessToken
2. **目录定位**：从 `/System/Info/Public` 读取 DataPath，按平台推断插件目录（Windows `%APPDATA%\Emby-Server\programdata\plugins`、Linux `/var/lib/emby/plugins`、Docker `/config/plugins`）
3. **DLL 部署**：同机直写（`--dll-dir`）；Emby 4.9+ 走 `/Plugins/{id}/DLL` 远程直传；4.8 拒绝并给出手动放置指引
4. **配置回写**：自动生成出站/入站令牌，ServerUrl 自动识别局域网地址（手动 `--service-url` 优先）
5. **自动重启**：触发 Emby 重启并等待回来
6. **端到端验证**：轮询 `/api/link/ping` 确认插件加载、令牌生效

远程安装（从其他机器触发）：`POST http://联动服务:5257/link/api/install`，body `{"embyUrl","embyUser","embyPass","dllDir":true,"restart":true}`

### 方式二：手动安装

1. 将 `Emby.Plugin.Link.dll` 复制到 Emby 插件目录：
   - Windows: `%AppData%\Emby-Server\programdata\plugins\`
   - Linux: `/var/lib/emby/plugins/`（或配置目录下 `plugins/`）
   - Docker: 挂载的配置目录 `plugins/`
2. 重启 Emby Server。
3. 控制台 → 插件 → 联动配置：填写联动服务地址、出站令牌、入站回调令牌。

## 构建

```
dotnet build -c Release
```

产物：`bin/Release/Emby.Plugin.Link.dll`（单 DLL，无第三方依赖；引用 `MediaBrowser.Server.Core 4.8.5`，适用于 Emby Server 4.8+）。

## 二次开发要点

- **去抖窗口**：`Configuration.PluginConfiguration.DebounceSeconds`（默认 15 秒），批量扫描事件风暴合并的关键参数。
- **回环抑制**：联动服务下发 `refresh`/`reconcile` 时置 `SingletonManager.SuppressEvents = true`，操作完成后自动复位，避免刷新事件再次外推。
- **扩展指令**：在 `Controllers/LinkController.cs` 的 `switch (command)` 中增加分支即可；出站事件字段在 `Model/LinkModels.cs` 调整，两端需同步契约。
- **库配置写入**（进阶）：当前 `libraries` 指令为只读。如需编程式增删虚拟库，可在控制器中注入 `IServerConfigurationManager`，修改 `Configuration/library.xml` 后调用 `ILibraryManager.ValidateTopLibraryFolders` 触发重载——建议仅在联动服务单写方场景下启用，避免多写冲突。

## 已知边界

- SDK 基准为 Emby 4.8（`MediaBrowser.Server.Core 4.8.5`）；Emby 4.9/beta 与 Jellyfin 未验证。
- `refresh` 指令调用 `IProviderManager.RefreshFullItem`（已按 4.8.5 DLL 元数据核实签名），大条目刷新耗时随媒体信息探测增长，已设为后台异步执行。
- 事件队列在 Emby 异常退出时可能丢失最后一次未推送批次，联动服务应依赖 `reconcile` 对账兜底。

## 分支工作流说明

本仓库遵循 PR 工作流：
1. 功能开发在 `feat/*` 分支进行，不直接推送 main
2. 提交信息格式：`<type>: <what>`，描述体说明 what/why/verify
3. 定期 `git fetch origin && git rebase origin/main` 保持与主分支同步
4. PR 合入 main 后删除功能分支
