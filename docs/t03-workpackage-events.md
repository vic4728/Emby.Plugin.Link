# T03 工作包规格：事件通道（EmbyEventRelay）

> **文档性质**：实现就绪工作包——工程师照此直接写代码，无需再回头读主设计文档。有冲突时以主文档为准并在本文件登记修订。
> **来源**：`115-station/docs/link2-etk-parity-design.md` §7（事件与手动编辑检测）、§10.1（契约）、§10.6（抑制窗口）、§11.1/§11.2（文件清单）、§14 T03 卡、R7/R7b/R18（风险）。
> **作者**：software-architect（高见远）；**状态**：rev1，待 team-lead 批准。
> **验收清单格式**：对齐 `t02-acceptance-checklist.md`（A/B/C 分组 + 可执行命令 + 预期输出 + 判定标准）。

---

## 0. 一页速览

| 项 | 值 |
|---|---|
| 任务 ID | T03 |
| 任务名 | 事件通道（播放/评分 5 类先行，权限/合集/元数据/图片 4 类同包交付但分开关） |
| 交付物 | C# `EmbyEventRelay` + 9 类事件订阅 + DTO + 出站客户端复用 + Go 侧 `/api/emby/events` 接收端点 |
| 依赖 | **T01**（`LinkClient` / `MediaInfoRefreshGuard` / `ManualEditUaIgnore` 配置 / `ServerEntry` 装配骨架）；**T03 不依赖 T02 代码**，但真机验收 ④（片头跳过联动）依赖 **T02 的真机窗口结论**（见 §8 挂起点） |
| 硬约束 | H7（出站 UA）、§7.5 分工（不许重复推）、D3 双保险、单 DLL（H3）、命名空间表（§11.0） |
| 配置项 | 6 个（见 §3） |

---

## 1. 文件清单与命名空间

> ⚠️ **命名空间铁律（§11.0 对照表）**：`Events/` 目录 → `Emby.Plugin.Link.Events`（无冲突，沿用目录名）；`Harmony/` → `Emby.Plugin.Link.Patching`、`MediaInfo/` → `Emby.Plugin.Link.Media`——T03 **不改这两个目录**，但引用其类型时必须用正确命名空间。写文件前先抄命名空间，再写代码。

### 1.1 C#（`Emby.Plugin.Link/`）

| 文件 | 状态 | 行数估 | 职责 |
|---|---|---|---|
| `Events/EmbyEventRelay.cs` | **新** | 460 | `IServerEntryPoint`。9 类事件订阅 + `Classify` 判源 + DTO 组装 + 出站（经 `LinkClient`）+ 失败静默重试队列 + 播放类限流（R18）+ `playback.halfway` 去重 |
| `Events/EventDto.cs` | **新** | 90 | `EventDto`（§4 契约的序列化形态）+ `EventItem` / `EventUser` / `EventSession` / `EventData` 子对象。**字段名与 §4 逐字一致**（Go 侧按此反序列化） |
| `ServerEntry.cs` | 改 | ~15 | 装配 `EmbyEventRelay`（`SingletonManager` 注册 + `Dispose` 链） |
| `MediaInfo/MediaInfoRefreshGuard.cs` | 改 | ~0（只引用） | **不改代码**。T03 是 `Classify()` / `Suppress()` 的**消费方**；若发现需要新增 Guard API，先回本文件登记再改（防止 T03 私自扩 Guard 契约） |
| `Configuration/PluginConfiguration.cs` | 改 | ~12 | §3 的 6 个配置项 |
| `Configuration/configPage.html` / `config.js` | 改 | ~30 | §3 的配置页区块与文案 |

**明确不新增**：`Events/EventRateLimiter.cs`（限流逻辑内聚在 `EmbyEventRelay`，40 行以内不值得单独一类）；`Events/EventRetryQueue.cs`（同上，`ConcurrentQueue` + 定时 flush 内聚）。

### 1.2 Go（`115-station/internal/api/`）

| 文件 | 状态 | 行数估 | 职责 |
|---|---|---|---|
| `link_events.go` | **新** | 320 | `POST /api/emby/events`：token 校验 → 9 类分发 → `SyncEvent` / 播放记录 / `EmbyMeta` 增量落库；未知事件 `{"ok":true,"handled":"ignored"}`（**不 4xx**，防插件重试风暴）；入库类事件（见 §5）写台账 |
| `link_route.go` | 改 | ~5 | `registerLinkRoutes` 里加 `/api/emby/events` |

**明确不改**：`emby_notify.go`（`/api/emby/webhook`，Emby 原生 webhook 通知链，与 T03 无关）；`embylibrary.go` 的 UA 已在 T01 改过（H7）。

### 1.3 命名空间与 using 备忘

```csharp
namespace Emby.Plugin.Link.Events          // 新目录，无撞名
// 引用：
//   Emby.Plugin.Link.Media          → MediaInfoRefreshGuard / WriteOrigin / Classify
//   Emby.Plugin.Link.Link           → LinkClient
//   MediaBrowser.Controller         → ISessionManager / IUserManager / IUserDataManager / ILibraryManager（4.8.5 均在）
//   MediaBrowser.Controller.Entities → BaseItem
```

**⚠️ H16 自查（新增 Emby API 订阅前必做）**：本包要用 4 个事件源管理器——`ISessionManager`（PlaybackStart/Progress/Stopped）、`IUserDataManager`（UserDataSaved）、`IUserManager`（UserPolicyUpdated）、`ICollectionManager`（ItemsRemovedFromCollection）。**每个订阅点在 4.8.5（编译期 SDK）与 4.10.2（运行期）的委托签名必须逐一核对**（委托签名漂移 = 编译期合法、运行期订阅时 `MissingMethodException`/`ArgumentException`，炸在 `Run()` 里）。核对结果写进 `harmony/status` 的 `apiProbes`（T01 已建该数组）。**当前假设**（按 §17 U5）：4 个管理器的事件签名 4.8.5/4.10 未漂移；`PlaybackProgressEventArgs.IsPaused` 假设 4.8.5 存在（U5 未关闭，见 §8 挂起点）。

---

## 2. 9 种事件面：订阅点 → 契约 → 抑制 → VICETK 消费 全景表

> **裁决 D1（沿用主文档 §7.1）**：9 类全做，P2 交付 1–5（播放/评分，业务价值最高），6–9 同包实现但由独立开关门控（§3 `EnableEventRelayAdvanced`，默认 false）。分期的原因是 6–9 需要 VICETK 侧有对应消费逻辑，否则推过去只是落一条 `ignored` 日志。

### 2.1 全景表

| # | 事件名 | Emby 订阅点（委托签名见 §1.3 H16 自查） | 触发/过滤条件 | 查抑制表？ | 命中后处置 | VICETK 侧消费（现状） | 期 |
|---|---|---|---|---|---|---|---|
| 1 | `playback.start` | `ISessionManager.PlaybackStart` | 直接转发 | 否（播放不是写库） | 不适用 | **暂无**（webhook 只有 `playback.*` 通知链，T03 的 `link_events.go` 新增消费） | P2 |
| 2 | `playback.pause` | `ISessionManager.PlaybackProgress` | `IsPaused` **false→true 边沿**（不是电平！） | 否 | 不适用 | 暂无 | P2 |
| 3 | `playback.start`（继续） | 同上 | `IsPaused` **true→false 边沿**，作为新的 `playback.start` 上报（§7.1：从暂停继续算 start） | 否 | 不适用 | 暂无 | P2 |
| 4 | `playback.halfway` | `ISessionManager.PlaybackProgress` | **仅 Episode**；`PositionTicks / RunTimeTicks >= 0.5`；按 `(itemId, session)` 去重，一次播放只报一次（R18） | 否 | 不适用 | 暂无 | P2 |
| 5 | `playback.stop` | `ISessionManager.PlaybackStopped` | 直接转发；带 `PlayedToCompletion` | 否 | 不适用 | 暂无 | P2 |
| 6 | `item.rate` | `IUserDataManager.UserDataSaved` | **跳过** 4 种 reason：`PlaybackStart` / `PlaybackProgress` / `PlaybackFinished` / `Import`（评分同步的噪音源） | **是** | `Classify`：`User` → 上报；`Self`/`Vicetk` → 进 `pendingManualEdit` 等复议；`System` → 丢弃 | 暂无 | P2 |
| 7 | `user.policyupdated` | `IUserManager.UserPolicyUpdated` | 直接转发 | 否 | 不适用 | 暂无（P4 消费） | 6–9 开关 |
| 8 | `collection.items.removed` | `ICollectionManager.ItemsRemovedFromCollection` | 直接转发 | 否 | 不适用 | 暂无（P4 消费） | 6–9 开关 |
| 9 | `metadata.update` | `ILibraryManager.ItemUpdated` | `UpdateReason ∈ {MetadataEdit, MetadataDownload}`；**容器条目过滤**（同旧 helper 的 Movie/Series/Season/Episode 白名单） | **是** | 同 #6（双保险主战场，§7.2 致命故障在此） | **暂无**（`webhook` 通知链不消费它；T05 的干预标记才是消费方） | 6–9 开关 |
| 10 | `image.update` | `ILibraryManager.ItemUpdated` | `UpdateReason == ImageUpdate`；容器过滤同上 | **是** | 同 #6 | 暂无 | 6–9 开关 |

> **行号说明**：本表 #1–10 对应主文档 §7.1 的 9 类（其中 `playback.start` 拆成两行是因为「从暂停继续」与「首次开始」共用事件名、不同边沿）。

### 2.2 事件面裁决（team-lead 点名要的裁决摘要）

**裁决 E-1：VICETK webhook 现状只识别入库类，其余事件「插件侧过滤、不上报」——降级转发到 `/api/emby/events` 的只有 1–5 类。**

锚定硬事实（读代码核实，非推测）：
- VICETK 现有入站口只有一个：`POST /api/emby/webhook`（`emby_notify.go`），是 **Emby 原生 webhook 格式的通知转发链**（企微/TG 卡片），事件归类只认 `library.new`（入库）/ `delete|remove`（删除）/ `playback.*`（播放通知），且**入库事件名是 `library.new` 不是 `item.added`**（`emby_notify.go:271` 注释，此前 `Contains("add")` 判不出 `library.new` 导致入库通知从未响过——这是既有教训）。
- 团队负责人本轮口径：VICETK webhook 只识别**入库类**（Added / Updated / Reconcile → `item.add`；Removed → `item.deleted`）。**注意口径差异**：`emby_notify.go` 用的原生事件名是 `library.new` / `library.deleted`，而团队负责人给的 `item.add` / `item.deleted` 是 **T03 新契约 `/api/emby/events` 的事件名**。两者并存且不冲突：
  - **台账同步流（旧）**：`LibraryManagerEventsHelper` → `POST {ServerUrl}/api/link/events`（`batchType=event/reconcile`），事件语义「库里多了什么」——**不受 T03 影响，不许动**（§7.5 分工）。
  - **行为同步流（新，T03）**：`EmbyEventRelay` → `POST {VicetkUrl}/api/emby/events`，事件名用**新契约的 9 类名**（§4）——**与 webhook 通知链完全无关**（webhook 是用户通知，`/api/emby/events` 是状态同步；一个走 Emby 官方 webhook 插件，一个走我们插件进程内直推）。
- 所以 T03 的裁决是：
  1. **播放/评分（#1–6）**：`EnableEventRelay=true`（默认）时上报。VICETK 侧 `link_events.go`（本包新写）落 `SyncEvent` + 播放记录——**VICETK 从今天起有了第二个消费点**，与 webhook 通知链并行。
  2. **权限/合集/元数据/图片（#7–10）**：插件侧**默认过滤不上报**（`EnableEventRelayAdvanced=false`）。已实现的订阅 + Classify + DTO 路径保留（开关一开即通），但**不上报**——因为 VICETK 侧还没有对应消费逻辑（干预标记是 T05 的活），推过去只是 `ignored` 日志，纯噪音。
  3. **「降级转发」不采用**：不把 6–9 类转成 `item.add`/`item.deleted` 假事件塞给台账流——那会污染台账语义（§7.5 分工原则：两个端点、两个语义、互不覆盖）。等 T05/P4-1 给 VICETK 补了消费逻辑，开 `EnableEventRelayAdvanced` 即可，插件侧零改动。

**裁决 E-2：`metadata.update` / `image.update` 查抑制表；命中后「降级不丢弃」（进 `pendingManualEdit`）**——这是 §7.2 致命故障（VICETK 中文化一次 → 被判用户干预 → 自动刮削永久停摆）与 §10.6「窗口内真实手动改动不许吞」两条硬需求的交汇点，判源用 `Classify()` 单点（§7.6：**不许在 relay 里另写一份判定逻辑**）。

**裁决 E-3：播放类（#1–5）不查抑制表**——播放不是写库动作，`Suppress` 窗口对它无语义；查了反而引入「VICETK 中文化 120s 窗口内用户暂停了视频 → 事件被吞」这种荒谬行为。

---

## 3. 配置项全集（6 个）

> 落 `Configuration/PluginConfiguration.cs`；配置页放**「事件上报」分组**（在「Harmony 状态摘要」之后、「高级」区之前）。

| 配置项 | 默认 | 类型 | 配置页文案（逐字） | 说明 |
|---|---|---|---|---|
| `EnableEventRelay` | `true` | bool | `[√] 上报播放与评分事件（EnableEventRelay）` + 说明行 `播放开始/暂停/看完/评分 → VICETK 记录观看历史。关闭后 VICETK 的"继续观看/最近播放"不再更新。` | 总开关（#1–6） |
| `EnableEventRelayAdvanced` | **`false`** | bool | `[ ] 上报元数据/图片/权限/合集变更（EnableEventRelayAdvanced）` + 说明行 `默认关闭：VICETK 尚未消费这四类事件，开启只会产生无意义的网络请求。等 VICETK 支持后再开。` | 6–9 类开关（裁决 E-1 第 3 点） |
| `PlaybackRateLimitPerItem` | `1` | int | `同一影片播放进度上报频率上限（次/秒）`（数字输入框） | R18 限流；只对 `PlaybackProgress` 生效 |
| `EventQueueMax` | `2000` | int | `事件重试队列上限（条）` | 失败静默重试队列上限，超限丢最老（VICETK 长时间离线时的内存护栏） |
| `ManualEditUaIgnore` | `"python-requests,python-urllib,ETK,VICETK,Go-http-client"` | string | `手动编辑 UA 排除表（逗号分隔）` + 说明行 `含这些字样的请求不算"用户手动编辑"。改错会把 VICETK 的自动写入误判为人工操作，导致对应影片不再自动刮削。` | D3 第 3 点；**默认值 5 项是安全底线，文案必须警告改错的后果** |
| `EventRetryInitialMs` | `2000` | int | `事件上报失败重试基础间隔（毫秒）` | 指数退避基数（2s→4s→8s→…封顶 60s），VICETK 恢复后自动续传 |

**配置项纪律**：不放「事件白名单/黑名单」细粒度开关（9 类全做或按大开关分组，不做逐类开关）——ETK 没做、需求没提、配置页已经 20+ 项，再加会失焦。

---

## 4. 出站契约：`POST {VicetkUrl}/api/emby/events`

> **鉴权**：仅 `X-Link-Token: <EventToken>`（VICETK 校验）。**`EventToken` 会随 install 轮换，权威值在 VICETK 侧 `/opt/link-service/state.json`（严格说在 link-service 数据卷）——契约与代码一律引用 `Plugin.Instance.Configuration.EventToken`（Emby 配置 XML 里 install 时写入的那份），绝不写死字面值**。VICETK 侧校验时读它自己的 state.json，两边同一来源轮换。
> **地址**：走 `LinkClient`（T01 已建：base=`VicetkUrl`、超时 5s/30s、失败返回 null 不抛）。**不经 link-service（:5257）**。

```json
{
  "event": "playback.start",
  "occurredAt": "2026-12-06T10:00:00Z",
  "item": {
    "id": "a1b2c3d4e5f60718293a4b5c6d7e8f90",
    "internalId": 2848,
    "type": "Episode",
    "name": "第 3 集",
    "path": "/mnt/share1/ESrtm/动漫连番/xxx/S01E03.strm",
    "seriesId": "11112222333344445555666677778888",
    "seasonNumber": 1,
    "episodeNumber": 3,
    "runTimeTicks": 1234567890
  },
  "user": { "id": "u1", "name": "vic" },
  "session": { "deviceName": "Living Room TV", "clientName": "Emby Theater", "playMethod": "DirectPlay" },
  "data": {
    "positionTicks": 0,
    "playedToCompletion": false,
    "rating": null,
    "updateReason": null,
    "imageTypes": [],
    "origin": "User",
    "removedItemIds": []
  }
}
```

**字段纪律**：
- `item.id` 恒为 `Guid.ToString("N")`（32 位十六进制小写）；`internalId` 是插件内部的 `long`（两个都给，Go 侧台账键用 internalId 免二次解析，诊断用 string id 对齐 Emby 日志）。**ID 口径陷阱**（§10.6 已写）：转换必须走 `GetItemById(hexString)` → `.InternalId`，**不许 `Convert.ToInt64(hex, 16)`**。
- `origin` 是 `WriteOrigin` 的字符串（`Self|Vicetk|User|System|Unknown`）——`Classify()` 的判定结果**随事件带上**，VICETK 侧不用自己猜；`Self`/`Vicetk` 的事件根本不会出站（被 relay 拦下），`origin=User` 与 `origin=System` 是仅有的两种出站值。
- 时间一律 ISO 8601 UTC。
- **响应**：`{"ok":true,"handled":"playback.start"}`；未知事件 `{"ok":true,"handled":"ignored"}`——**VICETK 永远 200**，4xx/5xx 一律视为失败进重试队列。

---

## 5. 与 T01 已有骨架的接线点

| 接线点 | T03 怎么用 | 禁止事项 |
|---|---|---|
| `LinkClient`（T01 建） | 唯一出站通道。`PostEventAsync(EventDto dto)` 是 T03 在 `LinkClient` 里**新增的第 8 个方法**（复用 base/token/超时/失败返回 null 语义） | 不许在 relay 里自建 `HttpClient`（连接池碎片化 + 绕过 UA 统一设置） |
| `MediaInfoRefreshGuard.Classify(itemId, ua)` / `ClassifyAndDispatch(...)` | **唯一判源入口**（§7.6 三句话：抑制环是来源标注器，两个消费者共用同一个 `Classify`） | **不许**在 relay 里重写任何 UA/窗口判定逻辑——这是主文档点名的「最容易漂移的地方」 |
| `MediaInfoRefreshGuard.Suppress(id)` | **不主动调**。T03 只读判源；打抑制窗口是写入方（T02 applier / T04 图片 / NFO saver）的责任 | relay 里若出现 `Suppress(...)` 调用 = 设计错误，code review 必拦 |
| `pendingManualEdit` + `WriteLedger`（T01/Guard 已建） | `ClassifyAndDispatch` 内部落表，relay 只看「复议结果」：窗口过期后 Guard 回调/下次事件触发时按证据强度补报（§10.6 两档判定） | 补报判定不许放 relay——它属于 Guard 的复议逻辑，relay 只消费「补报指令」 |
| `RefreshContext.Captured` 订阅模式 | T03 的 `metadata.update`/`image.update` 若发现该 item 存在**未过期的 RefreshContext**（`TryPeekRefreshContext`），把 `context.action` 附进 `data.updateReason` 上报——这是「用户点了替换所有图像」与「批量刷库」的唯一区分手段（§7.6 理由 4） | 不许消费式读取（`Take`）——`RefreshContext` 的消费者是回填链（T02），relay 只能 peek。**消费权归 T02** |
| `CheckToken()`（`Configuration.EventToken`） | 出站时从 `Plugin.Instance.Configuration.EventToken` 取，**每次发送现读**（install 轮换后不重启也能拿到新值） | 不许缓存到静态字段/构造函数——轮换后会静默 401 |
| `ServerEntry` 装配 | `IServerEntryPoint` 注册；`Run()` 只做事件订阅 + `Task.Run(FlushLoop)`，**不许同步阻塞** | 订阅回调里不许做重活（ETK 坑：`OnItemAdded` 里直接 `Task.Delay`）——回调只做 `Enqueue` |

---

## 6. 抑制闭环边界（team-lead 点名项，浓缩版）

| 事件 | 查抑制？ | Classify 结果 → 处置 |
|---|---|---|
| 播放 4 类（start/pause/继续/halfway/stop） | **否**（裁决 E-3） | 直接上报，`origin=System`（播放无写入者语义） |
| `item.rate` | **是** | `User`→上报；`Self`/`Vicetk`→进 pendingManualEdit 等复议；`System`→**丢弃**（Emby 内部评分同步不是行为事件） |
| `metadata.update` | **是** | 同上；**这是双保险主战场**：VICETK 演员中文化（UA=`VICETK-Link/x` 或窗口内）必须一条都不上报 |
| `image.update` | **是** | 同上 |
| `user.policyupdated` / `collection.items.removed` | 否 | 开关默认关；开了也直接上报（无判源语义） |

**窗口命中的降级路径（§10.6 两档判定，属于 Guard，relay 只消费结果）**：
1. **强证据**（pending 里记了浏览器/客户端 UA）→ 窗口过期立即补报 `origin=User`。
2. **弱证据**（UA 缺失/自动化 UA）→ 窗口过期后 `WriteLedger[itemId]` 未增加 → 补报；增加了 → 丢弃。

**`pendingManualEdit` 的边界（team-lead E-2 补充，防「静默黑洞」）**：

| 边界 | 值 | 语义 |
|---|---|---|
| 容量上限 | **`MaxPending = 2000`**（LRU 淘汰最老，主文档 §10.6 既定值） | 内存护栏（≈200KB）。淘汰时打 `Warn(pending-overflow itemId=…)`——被淘汰的条目**等于放弃复议**，必须留痕 |
| 滞留超时 | **`PendingMaxAge = 24h`** | 条目滞留超 24h 仍无人触发复议（窗口早过期了都没等到下一次事件）→ **丢弃 + `Warn(pending-expired itemId=… 停留=…h)`**。理由：复议靠「窗口过期后的下一次事件/定时扫描」触发，一个条目 24h 都没等到触发点，说明它对应的场景已经不存在了（比如那次「窗口内真实手动改动」用户早就重做过），继续留着只会形成**静默黑洞**——看着有 pending、实际永远不会被复议 |
| 扫描时机 | 复用 Guard 既有的 TTL 扫描周期（≤30s 一次） | 不新增定时器；超时判定在扫描里顺带做（`ExpiresAt` 和 `EnqueuedAt` 同一个结构体） |

> **为什么容量上限 2000、滞留 24h 是「兜底中的兜底」**：正常流里 pending 的生命周期是「窗口 5s/120s → 过期后第一次事件触发复议」，分钟级就清空。上限和滞留超时只在异常流（VICETK 长期离线 + 批量抑制风暴 + 用户同时手动编辑）才会触达——它们的存在意义不是「日常工作」，是**保证异常流也有确定的终点**，而不是无限膨胀或无限滞留。
> 两条边界都有对应诊断出口：`/api/link/diagnostics` 的 `guard.pendingManualEdit` 计数（主文档 T05 验收 9 已验 LRU），超时丢弃走 `Warn` 日志（`[抑制] pending-expired`）。


---

## 7. 单元测试清单（`Emby.Plugin.Link.Tests/Events/`）

> T02 的先例：`StreamWriteDecision 9 例 + HandleCaptured 分支纯逻辑` 单测先行，真机窗口只验「量」不验「对错」。T03 照此办理——**判源、限流、去重、DTO 组装全部纯逻辑，单测必须全覆盖**。

| # | 测试 | 断言 |
|---|---|---|
| U-1 | `Classify` 五态判定 × 抑制窗口矩阵 | 抑制窗口内 → `Self`；显式批量窗口内 → `Vicetk`；UA=`VICETK-Link/2.0` → `Vicetk`（即使无窗口）；UA=`Go-http-client/1.1` → `Vicetk`（排除表第 5 项兜底）；UA=浏览器 → `User`；全空 → `System` |
| U-2 | **UA 排除表 5 项逐项验证**（§7.2 致命故障的回归测试） | 每一项 UA 单独喂 `Classify`，必须全落 `Vicetk`；从 `ManualEditUaIgnore` 删掉 `Go-http-client` 后同 UA 必须落 `User`（证明可配置性真实生效） |
| U-3 | `IsPaused` 边沿检测 | false→true 恰好产 1 个 `playback.pause`；true→false 恰好产 1 个 `playback.start`；连续两个 true 电平 → 0 个事件（不是边沿） |
| U-4 | `halfway` 去重 | 同 `(itemId, session)` 第二次 >=50% → 0 事件；不同 session 同 item → 各报一次 |
| U-5 | `halfway` 阈值边界 | 0.499 → 无事件；0.5 → 有事件；`RunTimeTicks==0` → 不除零、无事件 |
| U-6 | `item.rate` reason 过滤 | 4 种噪音 reason（PlaybackStart/Progress/Finished/Import）各喂一次 → 0 事件；`RatingEdit` → 1 事件 |
| U-7 | 限流（R18） | 同 item 1s 内 60 次 Progress → 出站 ≤ 1 次（`PlaybackRateLimitPerItem=1`） |
| U-8 | 重试队列 | 模拟出站失败 ×3 → 队列 3 条；恢复后按指数退避（2s/4s/8s）补发且顺序不乱；队列满 `EventQueueMax` → 丢最老 |
| U-9 | DTO 序列化 | `EventDto` 序列化后再反序列化逐字段相等；`item.id` 是 N 格式小写；`occurredAt` ISO 8601 UTC |
| U-10 | ID 转换陷阱回归 | `GetItemById(hexString).InternalId` 正确；`Convert.ToInt64(hex,16)` 断言**不存在于** relay 代码（grep 断言） |
| U-11 | 容器过滤 | `ItemUpdated(Folder)` / `(UserView)` → 0 事件；Movie/Series/Season/Episode → 正常 |
| U-12 | RefreshContext peek 不消费 | relay 读完 context 后，回填链再取仍拿得到（`TryPeek` 语义），证明消费权未被子程序破坏 |
| U-13 | **抑制命中不上报但入 pending** | 窗口内 `metadata.update` → 0 出站、pendingManualEdit +1、WriteLedger 不变（WriteLedger 只由 Suppress 自增） |
| U-13b | **pending 边界（E-2 补充）** | ① 容量：塞 `MaxPending+100` 条 → 表大小恒 ≤ MaxPending（LRU），最老被淘汰时产生 `Warn(pending-overflow)`；② 滞留：注入 `EnqueuedAt = 25h 前` 的条目 → 扫描周期后该条被丢弃 + `Warn(pending-expired)`；③ 24h 内的条目不被误丢 |
| U-14 | `EnableEventRelayAdvanced=false` | 6–9 类订阅在但出站 0 条、日志一条 `Debug(advanced off)` |
| U-15 | `EventToken` 现读 | 模拟轮换（改配置实例的 token）→ 下一条出站请求带新值（无缓存） |

**测试基建**：事件源管理器用接口 mock（`ISessionManager` 等在测试里手写 stub 类，不引 Moq——T01/T02 的先例是无外部 mock 依赖，保持）。

---

## 8. 真机验收清单（A/B/C 分组，对齐 t02-acceptance-checklist 格式）

> **窗口纪律（照抄 T02）**：未收到 team-lead 放行信号前不 `docker restart emby`、不放文件。连接 `plink`/`pscp` 到 `192.168.50.18`（容器 `emby`+`vicetk`）。**时区陷阱**：宿主 UTC、容器 CST 差 8h——grep 日志时间戳一律用容器内 `date` 先校准。

### A 组：VICETK 新二进制部署前后都能验（插件侧自证）

| # | 项 | 命令 | 预期 | 判定 |
|---|---|---|---|---|
| A1 | 启动装配 | `docker exec emby sh -c 'grep -a "Link:" /config/logs/embyserver.txt \| tail -20'` | 出现 `Link: 事件通道已启用 播放/评分=on 高级=off 队列=2000`；无异常栈 | 该行出现且无 `Error` = PASS |
| A2 | U-1~U-15 全绿 | `dotnet test --filter "FullyQualifiedName~Events"` | 15/15 passed | 全绿 = PASS（这是 A 组的主判定，真机只验环境交互） |
| A3 | 订阅点存活（H16 自查落地） | `curl -H "X-Emby-Token: …" -H "X-Link-Token: …" http://localhost:8096/emby/…/harmony/status`（走插件 status 端点，取 `apiProbes`） | 4 个事件管理器 probe 全 `ok:true`（4.8.5/4.10 签名核对结果） | 任一 `false` → 该事件面功能禁用 + Warn，**不阻塞其他事件面**（降级不炸纪律） |
| A4 | 单 DLL 不破坏 | `ls /config/plugins/` | 只有 `Emby.Plugin.Link.dll` | 同 T02 验收 6 |
| A5 | Emby 健康 | `curl -o /dev/null -w '%{http_code}' …/System/Info` | `200`；`grep -ac "ERROR" emyserver.txt` 不高于基线 | 同 T02 验收 8 |

### B 组：VICETK 部署后（`link_events.go` 端点就位）

| # | 项 | 命令/动作 | 预期 | 判定 |
|---|---|---|---|---|
| B1 | **播放全链路**（T02 卡验收 1 的同款，扩展断言） | Emby 里播一集到结束 | VICETK 日志依次出现 `playback.start` → `playback.halfway`（恰一次，≥50%）→ `playback.stop(playedToCompletion=true)`；三个事件的 `item.id` 一致 | 三条齐全 + halfway 只一条 = PASS |
| B2 | 暂停/继续 | 播放中暂停 3s 再继续 | `playback.pause` 后跟一条新的 `playback.start`；**没有**第二条 `halfway`（同 session 去重） | 边沿正确 = PASS |
| B3 | 评分 | 给一部电影打星 | VICETK 收到 `item.rate`，`data.rating` 正确；**播到一半产生的 `UserDataSaved` 不产生第二条 rate** | 恰一条 = PASS |
| B4 | **双保险：VICETK 中文化零误报**（§7.2 致命故障回归） | VICETK 对一部剧（≥20 演员）做演员中文化 | 插件日志 `Classify origin=Vicetk` ×N；**出站队列里 0 条** `metadata.update`/`image.update`；VICETK 侧该剧行为不变 | 0 误报 = PASS（**这是本包最重要的一条验收**） |
| B5 | 限流 | 脚本对同 item 1s 打 60 次进度（模拟快进） | VICETK 收到的该 item Progress QPS ≤ 1 | R18 生效 = PASS |
| B6 | 失败静默 + 自动恢复 | `docker stop vicetk` → 播放一部片 → `docker start vicetk` | 插件不崩；失败日志 60s 内 ≤1 条；VICETK 恢复后补发（`handled` 响应正常） | 不刷屏 + 续传 = PASS |
| B7 | 未知事件不 4xx | 手工 POST 一条 `{"event":"future.thing"}` 到 `/api/emby/events`（带 token） | `{"ok":true,"handled":"ignored"}`，HTTP 200 | 契约 §4 = PASS |
| B8 | 元数据类默认关 | 改一部片的元数据 | 插件日志 `advanced off`；VICETK 0 条 `metadata.update` | 裁决 E-1 = PASS |

### C 组：顺延（窗口不够不硬塞，理由同 T02 先例）

| # | 项 | 原因 | 顺延到 |
|---|---|---|---|
| — | 批量抑制 + 真实手动改动混入的复议闭环（§10.6 两档判定全链路） | 需要 suppress-batch 端点（T05）+ 窗口内人为操作，时序难控 | T05 窗口 |
| — | `user.policyupdated` / `collection.items.removed` 端到端 | VICETK 消费逻辑在 P4-1 | P4-1 |

### 挂起点（明确标注依赖）

| 挂起项 | 依赖 | 说明 |
|---|---|---|
| **U5：`PlaybackProgressEventArgs.IsPaused` 在 4.8.5 是否存在** | 编译期即可验证（SDK 里看得到）；**运行期 4.10 确认归入 T03 真机窗口 A3** | 若 4.8.5 没有：pause/继续改用 `PositionTicks` 停滞推断（精度降级，主文档 §17.1 已写） |
| **真机验证 ④（T02 侧）：IdsOrder + 内部直调 + TRC 分页** | T02 真机窗口 | **T03 的 B1–B3 播放验收不要与 T02 验证 ④ 同时跑**（播放会触发 `GetItemsResult` 直调链，干扰 T02 的观测）——窗口排期时错开 |
| `EventToken` 轮换后的 B 组复跑 | 任意一次 install 轮换 | 轮换后 B 组任选 2 条（B1+B7）复跑即视为 token 链路健康，不必全量重跑 |

---

## 9. 风险与纪律（从主文档带过来的，写进任务卡）

1. **R7（UA 判据失效）**：出站 UA 已由 T01 统一（`VICETK-Link/<version>`，H7）；插件排除表 5 项默认值不许减项。**反代会重写 UA**——所以 UA 只是第一道，显式抑制窗口是第二道，两道都在才算合规（D3 第 4 点）。
2. **R18（播放风暴）**：边沿检测 + 单 item QPS 限流 + halfway 去重，三件缺一不可（单测 U-3/4/7）。
3. **回调里不做重活**：所有 Emby 事件回调只 `Enqueue`，网络 IO 全在 `FlushLoop` 后台循环。
4. **不写死任何 token/url**：`EventToken` 现读配置；`VicetkUrl` 走 `LinkClient` 构造注入。
5. **判源逻辑单点**：relay 里出现第二份 UA/窗口判定代码 = 返工（§7.6）。
