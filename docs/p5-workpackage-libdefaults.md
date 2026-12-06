# P5 工作包规格：63 项库默认配置落地（一期：手动触发 + 幂等重跑）

> **文档性质**：实现就绪工作包。工程师照此直接写代码。与 `t03-workpackage-events.md` / `t02-acceptance-checklist.md` 同目录同格式。
> **来源**：`115-station/docs/emby-lib-defaults-design.md`（rev3 定稿，38 行矩阵 + 5 裁决 + 33 单测 + 真机验收）+ `115-station/docs/link2-etk-parity-design.md` §16（Link 2.0 增量 delta）+ 本轮 team-lead 指令（触发方式分两期裁决）。
> **作者**：software-architect（高见远）；**状态**：rev1，待 team-lead 批准。
> **前置硬事实**：**P5 必须在 T02 部署之后执行**——63 项清单里写 `VICETK NFO` / `VICETK Images`，Provider 未注册时 `AvailableOptions` 里没有它们，写进去等于写「Emby 里不存在的名字」（静默忽略，零报错）。顺序不能反（主文档 §16.3）。

---

## 0. 一页速览

| 项 | 值 |
|---|---|
| 任务 ID | P5（一期） |
| 任务名 | 63 项库默认配置：模板层 + 手动批量/单库接口 + dry-run + 自检口径 |
| **本期做** | ① 模板层（38 行矩阵 + TypeOptions 按 Type 合并）② `POST /emby/libraries/apply-defaults`（手动触发、幂等重跑、dry_run 输出 diff、跑后 per-项 PASS/FAIL）③ `checkEmbyLib` / `embyLibSelfCheck` 口径更新 ④ 前端 ScrapeTab 卡片 |
| **本期不做**（二期，T05 之后） | 新建库自动应用（`embyLibDefaultsTick` 定时对账 + state 指纹 + `neverAuto`/drift 三分判定）。**但 state 的数据结构、`appliedFingerprint`、模板版本号在本期就定义并落库**——二期加 tick 时零迁移 |
| 依赖 | T02 部署（Provider 注册）；`embylibcreate.go` 现有 `embyLibClient` / `availOptions` / `embyLibCreateMu`；`embymetadatafix.go` 的 `embyVirtualFoldersRaw` |
| 触发裁决 | **team-lead 本轮定稿：两者都做、分两期**。一期 = 手动触发 + 幂等重跑（管理端点）；二期 = 新建库自动应用（监听 VirtualFolders 变更的对账 tick）。**本规格按一期写** |

---

## 1. 四条锚定硬事实（主文档已有，本规格只引用 + 给出代码级落点）

| # | 硬事实 | 代码级落点（已核实现有代码） |
|---|---|---|
| **F-P5-1** | **改库选项必须 `map[string]any` 接原始 JSON，只替换目标字段再整体 POST**——裁剪结构体会把其余 64 个字段清空 | `embyVirtualFoldersRaw()`（`embymetadatafix.go:201`）已存在，返回 `[]map[string]any`——**直接复用，不新写**。回写端点 `POST /Library/VirtualFolders/LibraryOptions?id={ItemId}`，body `{Id, LibraryOptions}`（`embylibcreate.go:755/814` 同款）。**禁止**用 `scrapeprovider.go:59` 的 `embyVirtualFolder` 结构体接批量回写的数据（它只有 8 个字段，TypeOptions 只剩 3 个——那就是被清空的 64 个字段的来源） |
| **F-P5-2** | **写保存器/抓取器名前必须先查 `AvailableOptions` 校验插件在**——硬写不存在的名字，Emby 会存下指向不存在插件的条目（谁都不干活，界面上看起来"已设置"，比空着更难查） | `embyLibClient.availOptions(typ)`（`embylibcreate.go:674`）已存在，带 `IsNewLibrary=true`。**两个名字都要验**：`VICETK NFO`（MetadataSavers + MetadataFetchers）与 `VICETK Images`（ImageFetchers）。验法沿用 `embySaverName()`（`embymetadatafix.go:251`）：按名字找、找不到返回空 → **400 零回写**。⚠️ `VICETK Images` 的精确注册名在 T04 代码里才能确认（T04 尚未实现，`VicetkNfoSaver.cs:39` 的 NFO 名是 `VICETK NFO` 可作锚点）——**规格按 `VICETK Images` 写，实现时以 `AvailableOptions` 实际返回为准做一次校准，校准结果写进本文件的变更记录** |
| **F-P5-3** | **`checkEmbyLib` 不读 `MetadataSavers`**，不会触发对账告警——P5 自带校验 | 已核实：`checkEmbyLib`（`scrapeprovider.go:128`）只读 `TypeOptions[].{Metadata,Image}Fetchers` + `DisabledLocalMetadataReaders`，全函数零 `MetadataSavers` 引用。**推论**：跑完 apply-defaults 后刮削页不会满屏黄条（无"重复拉取"误报），但也没有"保存器已配好"的正反馈——P5 的 per-项 PASS/FAIL 输出就是唯一的成功反馈，必须做全 |
| **F-P5-4** | **P5 必须在 T02 部署之后**（见本文件开头） | 执行门槛写死在接口里：`availOptions` 返回的 `MetadataSavers` 里找不到 `VICETK NFO` **或** 三个类型集（movies/tvshows/mixed）的 `TypeOptions[].ImageFetchers` 里都找不到 `VICETK Images` → **400 + 明确报"VICETK Provider 未注册（T02 未部署？）"，一个库都不改** |

---

## 2. 与 emby-lib-defaults-design.md rev3 的关系（不重写，只裁剪）

rev3 设计的是「三期全量」（模板 + 手动接口 + 自动 tick + 前端 + 自检）。P5 一期裁掉自动 tick 与其配套（`embyLibDefaultsTick` / `embylibdefaultstick.go` / `embylibdefaultsstate.go` 的 tick 逻辑 / `linklibrarydefaults.go` Phase B 预留路由），其余**照抄 rev3**：

| rev3 章节 | P5 一期处理 |
|---|---|
| §0 需求 + D1–D4 决策 | **照抄**（D4：`DownloadImagesInAdvance=false`） |
| 裁决 1 三层结构 | **只做第一层**（`apply-defaults` 手动）；第二层 tick 留接口缝（§4 state 结构本期落库）；第三层 Phase B 不做 |
| 裁决 2（Realtime 可选默认开）/ 3（off 库也套）/ 4（station 库开 TheMovieDb）/ 5（Image Capture 栏目错位） | **照抄** |
| §2 配置矩阵 38 行 | **照抄 + §3 的 Link 2.0 delta 改写**（见下） |
| §3.1–3.4 模板层 | **照抄**（`applyEmbyDefaults` / `mergeEmbyTypeOptions` / `embyOrderFetchers` 签名不变） |
| §3.5 接口 | **照抄**（`apply-defaults` + `defaults-settings`；后者一期只暴露 `enabled` 占位 + `run_now` 手动触发同义） |
| §3.6 前端 | **照抄** |
| §6 任务 T01/T02/T04/T05 | **照抄为本期工作包**；**T03（tick）整卡顺延二期** |
| §7 风险 R1–R16 | **照抄**；R11/R12/R13（tick 相关）标注「二期生效」 |
| §9 单测 33 条 | **裁剪**：25–30（tick）顺延二期，其余 27 条照抄为本期单测，另加 §7 的 4 条新增 |
| §10 共享知识 / §11 真机验收 | **照抄** + §8 的 delta 断言 + 全量 diff 终验 |

**为什么 state 结构本期就落库**（rev3 §1.2 的 `emby_lib_defaults` 键）：一期手动跑完后，`libs[ItemId].applied` 指纹必须写进 `setting.yaml`——这样二期加 tick 时，三分判定（unchanged/drifted/new）拿到的 state 与手动期连续，不存在「手动跑过的库被 tick 当新库重套一遍」的断层。写盘纪律照 rev3：`SaveSetting` 整文件重写（互斥+原子 rename），**只在 state 真变了才写**。

---

## 3. Link 2.0 delta：38 行矩阵的改写（本规格的核心增量）

rev3 的 38 行矩阵是在「只有 NFO 保存器」的前提下定的。Link 2.0 新增图片 Provider 后，fetcher 数组按主文档 §16.2 改写（**这是 rev3 与本规格唯一的实质冲突点，以本规格为准**）：

| #（rev3 行号） | 字段 | rev3 值 | **P5 值（delta）** | 适用 | 理由（引用） |
|---|---|---|---|---|---|
| 11–14 | `Movie.MetadataFetchers` / `MetadataFetcherOrder[0]` | `["VICETK NFO","TheMovieDb"]` | **不变** | movies/mixed | U6：本地 NFO 优先 |
| 15/17/18/20/21/23 | `Series`/`Season`/`Episode` 的 `MetadataFetchers` | `["TheMovieDb"]` | **`["VICETK NFO","TheMovieDb"]`** | tvshows/mixed | **U6 已解**（主文档 §16.2）：读取器存在且 `Order=-100`，放首位只让本地 NFO 先读，无副作用。rev3 的 UNCLEAR-1 就此关闭 |
| 28 | `Series.ImageFetchers` | `["TheMovieDb"]` | **`["VICETK Images","TheMovieDb"]`** | tvshows/mixed | VICETK 图优先（确定性 vs 截帧） |
| 29 | `Season.ImageFetchers` | 同上 | 同上 | tvshows/mixed | 同上 |
| 30–32 | `Episode.ImageFetchers` | `["TheMovieDb","Image Capture"]` | **`["VICETK Images","TheMovieDb"]`** | tvshows/mixed | **去掉 `Image Capture`** |
| 33–35 | `Movie.ImageFetchers` | `["TheMovieDb","Image Capture"]` | **`["VICETK Images","TheMovieDb"]`** | movies/mixed | 同上 |
| 26/27/36 | `MetadataSavers` / `SaveLocalMetadata` | `["VICETK NFO"]` / `true` | **不变** | 全部 | F-P5-2 校验 `VICETK NFO` |
| 其余 G1/G3 行（1–10、24/25/37/38、5） | — | rev3 原值 | **不变** | — | — |

**为什么去掉 `Image Capture`**（主文档 §16.2 原文引用）：它是 Emby 内置「从视频截帧当背景图」抓取器；VICETK 图片策略的 `Backdrop` 有 `limit` 且 `PruneImages` 裁超额——截帧和 VICETK 背景图**互相挤占 Backdrop index 位**，结果「有时是 TMDB 背景、有时是随机截帧」。两者不能共存，选 `VICETK Images`（确定性）。

**`Image Capture` 的三个残留位置照 rev3 裁决 5 处理**：用户清单把它写在「元数据下载器」下是栏目错位——M（MetadataFetchers）里按白名单只写存在的（M 里没有 Image Capture → 静默跳过）；Series/Season 两侧都没有 → 每库一条（去重）warn：「Emby 的剧集/播出季没有 Image Capture 图像获取器，已跳过」。

**`*FetcherOrder` 生成规则不变**（rev3 §3.3）：`清单启用项（按清单序）++ 库原 order 剩余 ++ avail 剩余`，去重忽略大小写与前后空格。真机断言值更新为：
- movies/Movie → M=`[VICETK NFO,TheMovieDb]`，order=`[VICETK NFO,TheMovieDb,TheTVDB,The Open Movie Database]`；I=`[VICETK Images,TheMovieDb]`
- tvshows/Series → M=`[VICETK NFO,TheMovieDb]`；I=`[VICETK Images,TheMovieDb]`
- tvshows/Season → 同 Series
- tvshows/Episode → M 同上；I=`[VICETK Images,TheMovieDb]`

### 3.1 跨工作包契约（Q-1 裁决定稿，team-lead 批准升级为硬约束）

> **`VICETK Images` 这个名字是 P5 与 T04 两个工作包之间的隐式契约**：P5 把它写进 Emby 的 `LibraryOptions`，T04 的图片 Provider 必须以**逐字相同的字符串**注册（`public string Name => "VICETK Images";`），否则 Emby 会存下一条指向不存在 Provider 的 fetcher 记录——**63 项写入静默失效且无任何报错**，正是 F-P5-2 说的坑。与 EventToken 轮换纪律（§4 出站契约）并列为本项目两大跨包契约。
>
> **硬约束（team-lead 派 T04 时会带到，此处登记为 P5 侧的依赖声明）**：T04 实现时 `Name` **逐字写死 `"VICETK Images"`、不做配置化**。P5 侧依赖声明：`embyTypeDesired` / `embyDefaultsMatrix` 里的 `"VICETK Images"` 字面量与该契约绑定；若未来 T04 因任何原因改名，**必须同步改本文件 §3 delta 表 + `embyTypeDesired` 常量 + `template_version` +1**，三处一起动。
>
> B7（真机校准）就是这条契约的验收：`AvailableOptions` 实际返回的名字与本规格写法不一致 → 停下按上面的「三处一起动」流程改，不许只改一边。

### 3.2 已裁定的四个歧义（Q-1~Q-4，全批，2026-12-06）

| # | 裁决 | 落点 |
|---|---|---|
| Q-1 | `VICETK Images` 逐字硬约束 → 升级为跨包契约 | **§3.1** |
| Q-2 | `EnablePlexIgnore=false` 显式写（4.10.2 有此字段，写了真实生效；显式关闭有自文档作用，verify 回读可确认） | §3 delta 表「其余 G1/G3 行不变」内含此行，无额外改动 |
| Q-3 | `AutoGenerateChapters=true` 与章节注入的竞争——**按 team-lead 强口径写进 T02 `MapChapters` 注释**：「Emby 自动章节生成与 MapChapters 注入存在竞争，生产路径必须保证 VICETK 注入是最后一次写（T02 回填在 Refresh 完成后触发，时序上满足）；若用户报告章节异常，先查写入顺序再查内容」 | 注释落在 T02 代码（`MediaInfo/MediaInfoApplier.cs` 的 `MapChapters`）；本规格只登记依赖，不复制全文 |
| Q-4 | 一期 `defaults-settings.enabled` **恒返回 `false`** + message「自动应用将在后续版本开放」+ 前端开关置灰 | §4.2（已按此写） |
| — | `template_version=2` 批准（rev3 模板是否真机跑过无法确证，按「可能跑过」保守假设；版本跳号无害，回滚兼容性 > 连续性） | §5（已按此写） |

---

## 4. 接口（一期全部）

### 4.1 `POST /emby/libraries/apply-defaults`（protected 组）

```jsonc
// 请求（rev3 §3.5 原样）
{ "library_ids": [],        // 空 = 全部影视库（movies/tvshows/""混合）；非空 = 只这几个 ItemId
  "include_off": true,      // D3 后 off 库本就套；false = off 库整库跳过（应急）
  "force_realtime": false,  // 统一写 EnableRealtimeMonitor（默认不动它——裁决 2）
  "station_fetchers": true, // false = 回退旧行为（本站刮的库不开 Emby 下载器）
  "dry_run": false }
// 响应
{ "ok": 4, "mode": "all",
  "failed":  [{ "name": "…", "error": "…" }],
  "skipped": [{ "name": "合集", "reason": "这类库（boxsets）不在清单范围内" }],
  "changes": [{ "name": "电影", "collection_type": "movies", "status": "updated",
                "fields": ["MetadataCountryCode","TypeOptions.Movie.MetadataFetchers","TypeOptions.Movie.ImageFetchers"] }],
  "drifted": [],             // 一期手动模式：drifted 也进 updates（用户点按钮就是要覆盖）；字段保留以兼容前端
  "verify":  [ ... ],        // ★ 新增：per-项 PASS/FAIL（见 §4.3）
  "message": "4 个库已按默认配置改好（3 个跳过）" }
```

**门槛与降级**（照 rev3 §3.5 零回写保护 + F-P5-2/4）：
1. `embyLibCreateMu.TryLock()` 失败 → 409「上一次建库/批量还没做完」。
2. `embyVirtualFoldersRaw` 失败 → 502，零回写。
3. `availOptions(mixed)` 失败 → 502，零回写。
4. `VICETK NFO` 不在 `MetadataSavers` **或** `VICETK Images` 不在任何类型集 → **400「VICETK Provider 未注册（T02 未部署？）」零回写**（F-P5-4）。
5. 单库 POST 失败 → 记 `failed`，其余库照常；**该库不写 state 条目**（重跑自然重试）。

### 4.2 `GET/POST /emby/libraries/defaults-settings`

一期只暴露 `enabled`（占位，读返回、写拒绝并提示「二期开放」）与 `run_now: true`（同步执行一轮全量 apply，等价于 `apply-defaults{library_ids:[]}`——给「现在检查一次」按钮用）。二期 tick 上线时 `enabled`/`interval_min` 才真实生效。

### 4.3 per-项 PASS/FAIL（`verify` 数组，本轮 team-lead 点名的新增）

对**每个实际回写过的库**，回读自检（复用一次 `embyVirtualFoldersRaw`，不逐库重复请求）：

```
per 库：受管字段（G1 15 个顶层键 + TypeOptions 4 类型 × 4 fetcher 字段 + G2s 2 键）逐项比对
  PASS：当前值 == 目标值
  FAIL：列出 {field, expected, actual}
```
`verify` 里任何一个 FAIL → 整体 `ok` 不减但 `message` 追加「N 个字段未生效（可能被 Emby 拒收），见 verify」→ HTTP 仍是 200（库级失败才影响 ok 计数）。FAIL 的字段同时记 `[Emby建库] ✗` 日志。

---

## 5. state 结构（一期落库，二期复用）

照 rev3 §1.2 原样，一期只用到 `libs[ItemId].applied` / `applied_at` / `template_version`；`enabled`/`interval_min` 字段先落（值为 `true`/`5`），二期 tick 直接读。**只存受管字段**（`appliedFingerprint`），不存整份 LibraryOptions（防 state 随 Emby 版本膨胀 + 防「用户改动」被误判成「我们写的」）。`template_version = 2`（**为什么不是 rev3 的 1**：fetcher 数组按 §3 delta 改写了，rev3 rev 的模板若曾在某测试机跑过，版本号必须 +1 才允许重套）。

---

## 6. 文件清单

| 文件 | 状态 | 内容 | 对应 rev3 |
|---|---|---|---|
| `internal/api/embylibdefaults.go` | **新** | 模板层：`embyDefaultsMatrix` / `embyTypeNames` / `embyTypeDesired` / `embyOrderFetchers` / `mergeEmbyTypeOptions` / `applyEmbyDefaults` / `appliedFingerprint` / `planLibraryDefaults`（一期手动模式：无 state 三分，全部按 updated 算，dry_run 输出 diff） | §3.1–3.4 |
| `internal/api/embylibdefaultsapi.go` | **新** | `EmbyLibApplyDefaults` / `EmbyLibDefaultsSettings` handler；门槛 1–5；verify 回读 | §3.5 + §4.3 |
| `internal/api/embylibdefaultsstate.go` | **新（本期只做读写）** | `emby_lib_defaults` 键读写 + `appliedFingerprint` 落盘；tick 的三分判定函数**签名先定义、实现留空返回 `ErrNotImplemented`**（二期填） | §1.2 |
| `internal/api/routes.go` | 改 | +2 protected 路由 | — |
| `internal/api/embylibcreate.go` | 改 | `buildEmbyLibOptionsEx` 接 `applyEmbyDefaults`（建库路径同一模板，`embyLibOptsReq` 加 `NoFetchers`）；删内联 `enabledOf` | §3.1 |
| `internal/api/scrapeprovider.go` | 改 | `checkEmbyLib` 口径：`VICETK NFO` 在 `TheMovieDb` 前 → 不报重复拉取；TMDB 缺 `VICETK NFO` → 报「本地 NFO 没有优先」 | rev3 T05 |
| `internal/api/embylibcreate.go`（自检函数） | 改 | `embyLibSelfCheck` 实时监视判定改「与期望值不符才报」 | rev3 T05 |
| `internal/api/embylibdefaults_test.go` 等 ×4 | **新** | §7 单测 | — |
| `webui/src/api/library.ts` / `mock.ts` | 改 | `embyLibApplyDefaults` / settings / mock 两条 | §3.6 |
| `webui/src/pages/scrape/ScrapeTab.vue` | 改 | `.emby-defaults` 卡片（清单摘要 + 3 控件 + 预览/应用 + 结果区含 verify 折叠） | §3.6 |
| `webui/src/components/accounts/MediaLibs.vue` | 改 | 一行 RouterLink | §3.6 |
| `webui/src/components/accounts/EmbyLibCreateDialog.vue` | 改 | 孤儿文件，`realtime` 默认 false→true（2 行） | §3.6 |

**明确不新增**：`embylibdefaultstick.go`（二期）；`linklibrarydefaults.go`（二期/Phase B）。

---

## 7. 单测清单（rev3 §9 的 27 条 + 新增 4 条）

**照抄 rev3 §9**：`applyEmbyDefaults` 1–8（8：`Realtime=nil` 时输出不含该键——一期定死这个语义并断言）；`mergeEmbyTypeOptions` 9–12（9 的 ImageOptions 深比较、12 movies 塞 Series 不崩）；`embyOrderFetchers` 13–15；`planLibraryDefaults` 16–24（16–24 在一期手动模式下全部成立，`drifted` 相关两条改为「手动模式 drifted 进 updates」）；`checkEmbyLib` 31–33。

**新增（Link 2.0 delta 与一期接口）**：

| # | 测试 | 断言 |
|---|---|---|
| N-1 | **delta 矩阵**：movies/tvshows 全类型 × M/I 数组逐值断言 | 全部等于 §3 delta 表；**任何数组不含 `"Image Capture"`**；`VICETK Images` 在 `TheMovieDb` 之前 |
| N-2 | **门槛 F-P5-4**：mock avail 无 `VICETK Images` → 400，POST 计数为 0；无 `VICETK NFO` → 同 | 零回写（假 Emby 请求计数断言，t02 先例） |
| N-3 | **map[string]any 纪律**：输入含 30 个白名单外字段（含 `PathInfos`、`ImageOptions` 嵌套）→ 输出键集合 ⊇ 输入集合且非受管字段 deep-equal | 这是「64 字段清空」事故的回归测试 |
| N-4 | **verify 回读**：mock Emby 回写后返回的 JSON 里把一个受管字段改成错值 → verify 里该字段 FAIL + expected/actual 正确 + message 提示 N 个未生效 |

命令：`go test ./internal/api/ -run 'EmbyDefaults|BuildEmbyLibOptions|CheckEmbyLib'` 全绿。

---

## 8. 真机验收清单（A/B/C 分组）

> **前置**：T02 dll 已部署且 Provider 已注册（`AvailableOptions` 里能看到两个 VICETK 名字）；窗口纪律同 t02（未放行不重启、plink/pscp 到 192.168.50.18、容器 UTC/CST 差 8h）。

### A 组：不依赖 VICETK 部署状态即可预验（模板层 + 静态）

| # | 项 | 命令/动作 | 预期 | 判定 |
|---|---|---|---|---|
| A1 | 单测全绿 | `go test ./internal/api/ -run 'EmbyDefaults\|BuildEmbyLibOptions\|CheckEmbyLib'` | 全 PASS（含 N-1~N-4） | 全绿 = PASS |
| A2 | 建库路径同模板 | 本地起假 Emby（t02 的 httptest 先例）走一次 `embyLibCreate` 流程 | 新库 LibraryOptions 与 `applyEmbyDefaults` 输出逐字节一致 | 一致 = PASS |
| A3 | `pnpm -C webui build` | — | 无 TS 错误；卡片可点通 mock 全流程 | 通过 = PASS |

### B 组：真机核心（窗口内，T02 部署后）

| # | 项 | 命令/动作 | 预期 | 判定 |
|---|---|---|---|---|
| B1 | **门槛生效（F-P5-4 反向）** | 部署 apply-defaults 但**先不部署 T02 dll**（或临时禁用插件）→ POST apply-defaults | **400**「VICETK Provider 未注册（T02 未部署？）」，`GET /Library/VirtualFolders` 前后 diff 为空 | 400 + 零变化 = PASS |
| B2 | dry-run diff | 部署 T02 后：`POST apply-defaults {"dry_run":true}` | `changes` 列出全部影视库与字段（含 `TypeOptions.*.ImageFetchers`），零 POST（vicetk/emby 侧日志无 `/Library/VirtualFolders/LibraryOptions` 写入） | 列表合理 + 零写 = PASS |
| B3 | 实跑 + **全量 diff 终验（本轮点名的最终证明）** | `POST apply-defaults` 实跑 → 跑前/跑后各存一份 `GET /Library/VirtualFolders` 原始 JSON → `diff` | **除 63 项受管字段外，其余字段逐字节零变化**：`PathInfos`、`ContentType`、`TypeOptions[].ImageOptions`、Person/BoxSet TypeOptions、字幕组、歌词组、续播组、白名单外全部键。用 `jq` 逐库 diff（脚本见下） | 零非受管 diff = PASS（**这是 map[string]any 纪律的最终证明，任何一条 diff 都算 FAIL**） |
| B4 | per-项 verify 全 PASS | 同 B3 响应的 `verify` 数组 | 全部 PASS，无 FAIL 字段 | 全 PASS = PASS |
| B5 | 幂等重跑 | 再 POST 一次（不带 dry_run） | `ok:0`，`changes` 全 `unchanged`（值相同不发 POST——vicetk 日志确认零写入请求） | 第二次 ok=0 = PASS |
| B6 | off 库也套（D3） | 挑一个 scrape=off 的库 | `MetadataSavers=["VICETK NFO"]` + `SaveLocalMetadata=true` + 响应含一条 off warn 文案 | 按裁决 3 = PASS |
| B7 | 强类型名字校准 | `GET /Libraries/AvailableOptions?IsNewLibrary=true` | `VICETK NFO` 精确（有空格）出现在 MetadataSavers；图片 Provider 名与本规格写法一致——**不一致则改 `embyTypeDesired` 常量并升 template_version**，改完重跑 B3 | 名字一致 = PASS |
| B8 | 单库指定 | `library_ids:["<一个库的 ItemId>"]` | 只有该库被改，其余库 `GET` diff 为空 | 只动指定库 = PASS |

```bash
# B3 的 diff 脚本（在能跑 jq 的宿主机上）
plink root@192.168.50.18 "curl -s -H 'X-Emby-Token: …' http://localhost:8096/Library/VirtualFolders" > before.json
# …… 实跑 apply-defaults ……
plink root@192.168.50.18 "curl -s -H 'X-Emby-Token: …' http://localhost:8096/Library/VirtualFolders" > after.json
# 非受管字段零变化：先删掉受管键再 diff（受管键清单 = §3 delta 表 + rev3 G1/G2s 15 键）
jq 'del(.[].LibraryOptions.PreferredMetadataLanguage, .[].LibraryOptions.MetadataCountryCode, …)' before.json > b.json
jq 'del(…同参数…)' after.json > a.json
diff b.json a.json && echo "非受管字段零变化 ✓"
```

### C 组：rev3 §11 顺延项（二期或运营期）

| # | 项 | 原因 |
|---|---|---|
| — | 自动采纳三连（新建空库被套 / 改语言报 drifted 不覆盖 / 删库清 state） | tick 在二期 |
| — | R3 实测（VICETK NFO 保护跳过 vs 合并）与 R12 回环 grep | 需要真实播放/识别流量，窗口时间不够；随运营期日志巡检 |
| — | U6 前提验证（3 部有 NFO 剧集 `Overview/Genres/Studios/People` 不变空） | **需要 T02+T04 全链路跑通后的真实刮削**，单独安排（主文档 §14 P5 行已挂） |

---

## 9. 需 team-lead 裁决的歧义条目

| # | 条目 | 现状 | 我的建议 |
|---|---|---|---|
| **Q-1** | **`VICETK Images` 的精确注册名** | T04（图片 Provider）尚未实现，C# 里没有 `Name` 可核；主文档写 `VICETK Images`（有空格）。若 T04 实现时用了别的写法（如 `VICETK Images` vs `VICETK-Images`），63 项写入会静默失效（F-P5-2） | 规格按 `VICETK Images` 写死 + **B7 校准步骤**（真机对照 `AvailableOptions` 实际返回，不一致改常量并升版本）。给 T04 实现者加一条硬约束：`Name => "VICETK Images"` 逐字，不做配置化 |
| **Q-2** | **`EnablePlexIgnore`（矩阵 #8）** | rev3 注明「4.8.x 无此字段，写了被忽略」；运行期是 4.10.2（有此字段）。写入无副作用，但**写入即改变行为**（开启 .plexignore 支持），与清单「关闭」意图相反 | 按清单写 `false`（显式关）；若 4.10 默认就是 false 则 `unchanged`。**不列为歧义也可**——但既然 rev3 标注过版本差异，明确一下更稳 |
| **Q-3** | **`AutoGenerateChapters`（矩阵 #38）** | rev3 说「只生成章节标记，不抽帧」；但主文档 T02 链路里 VICETK 会注入自己的 chapters（§6.3 章节注入）。Emby 自动生成的章节标记 vs VICETK 注入的章节，两者会在 `item.Chapters` 上竞争 | 维持 rev3 原值 `true`（清单明说「开启」）；VICETK 注入章节时 H15 逻辑不适用（那是媒体流），但建议在 T02 的 `MapChapters` 注释里补一句「Emby 自动章节可能与注入共存，以最后一次写入为准」——不改行为，只留排查线索 |
| **Q-4** | **一期 `defaults-settings` 的 `enabled` 占位** | rev3 默认 `true`；但一期 tick 不存在，「enabled=true」对用户是谎言（界面写着自动、实际没有自动） | 一期响应里 `enabled` 恒返回 `false` + `message: "自动应用将在后续版本开放"`；前端开关置灰。避免「开了开关没效果」的工单 |

---

## 10. 风险（从 rev3 带 4 条一期相关的，其余见 rev3 §7）

| # | 风险 | 应对 |
|---|---|---|
| R-P5-1 | 63 项写入把用户手工调过的库打回去（rev3 R1） | 一期手动模式就是「用户点了按钮」= 显式授权覆盖；`dry_run` + `changes[].fields` 字段级透明 + B3 全量 diff |
| R-P5-2 | Provider 名静默失效（rev3 R6 的 Link 2.0 变体） | F-P5-4 双名字门槛（400 零回写）+ B7 校准 |
| R-P5-3 | 二期 tick 上线时把手动期跑过的库当新库重套 | §5：一期就落 `applied` 指纹 + `template_version=2`；二期 tick 读同一份 state，三分判定无缝衔接 |
| R-P5-4 | `Image Capture` 去除后老库仍开着它（本次只管"按清单设好"的库） | apply-defaults 覆盖的就是存量库（`include_off` 语义）；跑完 B3 即可确认全部影视库的 `ImageFetchers` 不含它——写进 B3 的判定 |

---

## 11. rev3 单测与验收的映射表（给实现者的速查）

| 本规格 | rev3 出处 | 改动 |
|---|---|---|
| §2 裁剪表 | §0–§3.6 | 只裁 tick |
| §3 delta 表 | §2 矩阵 38 行 | fetcher 数组按 §16.2 |
| §4.3 verify | （新增） | team-lead 本轮点名 |
| §5 state | §1.2 | 原样，版本号 1→2 |
| §6 文件清单 | §6 任务 T01/T02/T04/T05 | T03 顺延 |
| §7 单测 | §9 的 1–24 + 31–33 | +N-1~N-4 |
| §8 验收 | §11 | +B3 全量 diff / B7 校准 / C 组顺延 |
