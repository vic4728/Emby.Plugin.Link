# T02 真机验收清单（放行后照单执行）

> ⚠ **令牌形态铁律（T02 真机四形态实测）**：VICETK `/api/emby/mediaInfo` **只认 `?token=` query 参数**；
> `X-Link-Token` 头、`Authorization: Bearer` 头一律 `{"error":"token 无效"}` 拒绝（VICETK 侧日志 `✗ 拒绝请求：URL 未带 token`）。
> 任何直调该端点的代码（插件 `GetMediaInfoAsync` / Go 侧 / curl 取证）必须用 query 形态。
> 注意与**我们自己**的 `/api/link/*`（认 `X-Link-Token` 头）形态相反，两套端点各归各。

> 前置：本清单由 t01-skeleton 于 commit `4c81852` 后整理，rev2 按 team-lead 指示修订
> （Go 侧 `/api/emby/mediaInfo` 已由 p0-harmony 实现，等窗口部署；stub 方案已否决）。
> 环境约束：**未收到 team-lead 放行信号前，不 `docker restart emby`、不往 `/config/plugins/` 放任何文件。**
> 连接方式：`plink`/`pscp` 到 `192.168.50.18`（容器名 `emby` + `vicetk`；Emby API 直连 `http://192.168.50.18:8096`）。
> 时区陷阱（p1-search 提醒）：宿主 UTC，容器 CST，差 8h 且跨天——对日志 grep 时间戳时一律用容器内 `date` 确认。

---

## 窗口总流程（team-lead 统一窗口，Emby 只重启一次）

| # | 动作 | 谁 | 备注 |
|---|---|---|---|
| 1 | 清场：.bak 挪走 + 确认 P1b dll 已清 + /Plugins=20 | t01-skeleton | 本清单步骤 0 |
| 2 | 部署 T02 dll → `docker restart emby`（**唯一一次 Emby 重启**） | t01-skeleton（team-lead 发令） | Emby 重启同时触发全库重推 = p0 的 TG 修复验证现场 |
| 3 | 部署 VICETK 新二进制（mediaInfo 端点 + TG 修复）→ 重启 vicetk 容器 | p0-harmony | 与 Emby 无关随时可做，但**必须在第 5 步观察前完成** |
| 4 | 填 VicetkUrl 进插件配置（**端点就位后才填**） | t01-skeleton | 端点没就位别填，避免 fetch-failed 混进验收日志 |
| 5 | 8 项验收照单跑 + TG 去重现场观察 | t01-skeleton（TG 观察归 p0） | 双插件共用窗口互不干扰取证 |

---

## 窗口步骤 0：清场

```bash
# 0.1 挪走三个 .bak（不删）
plink root@192.168.50.18 "docker exec emby mkdir -p /config/plugins-backup && docker exec emby sh -c 'mv /config/plugins/*.bak /config/plugins/*.bak-* /config/plugins-backup/ 2>/dev/null; ls -la /config/plugins/ /config/plugins-backup/'"
```

- **预期**：`/config/plugins/` 只剩 `Emby.Plugin.Link.dll`（旧 1.3.0.0 T01 版）；
  `/config/plugins-backup/` 有 3 个 .bak。
- **判定**：目录列表如上即过。`.bak` 文件数 = 3。

```bash
# 0.2 确认 LinkP1bSearch.dll 已清 + GET /Plugins = 20
plink root@192.168.50.18 "curl -s -H 'X-Emby-Token: f01f88f42d1245838269d3912ea98a16' http://localhost:8096/Plugins | grep -c '<Name>'"
```

- **预期**：`20`
- **判定**：=20 才继续；≠20 停下报告 team-lead（说明有残留插件）。

---

## 窗口步骤 1：部署新 dll（窗口第 2 步，重启由 team-lead 统一发令）

```bash
# 1.1 传 dll（本地 bin/Debug → 容器）
pscp bin/Debug/Emby.Plugin.Link.dll root@192.168.50.18:/tmp/Emby.Plugin.Link.dll
plink root@192.168.50.18 "md5sum /tmp/Emby.Plugin.Link.dll"
md5sum bin/Debug/Emby.Plugin.Link.dll
```

- **预期**：两端 md5 都是 `3d807918d83a2cc0f39fe78be1247cc4`（**pscp 必须双端 md5 比对，T01 踩过「成功但没传上」**）。

```bash
# 1.2 替换 + 重启（team-lead 发令后执行）
plink root@192.168.50.18 "docker cp /tmp/Emby.Plugin.Link.dll emby:/config/plugins/Emby.Plugin.Link.dll && docker restart emby"
# 等待启动完成（约 30-60s）：
plink root@192.168.50.18 "sleep 45; curl -s -o /dev/null -w '%{http_code}' -H 'X-Emby-Token: f01f88f42d1245838269d3912ea98a16' http://localhost:8096/System/Info"
```

- **预期**：`200`
- **判定**：200 = Emby 正常起来了（验收 8 的第一半，此时记下时间戳）。

```bash
# 1.3 启动日志体检（补丁 + 回填服务 + 插件加载）
plink root@192.168.50.18 "docker exec emby sh -c 'grep -a \"Link:\" /config/logs/embyserver.txt | tail -20'"
```

- **预期**（按顺序）：
  1. `Info Server: Loading ... Emby.Plugin.Link`（插件加载，第三方插件数 +1 但 .bak 已挪走所以 /Plugins 仍 20）
  2. `Link: 插件入口初始化完成，事件监听已启用`
  3. `Link: 配置就绪 版本=1.3.0.0 补丁开关=True ... 回填=VicetkUrl:<未配置，禁用> 降级写入=False`
  4. `Link: 回填服务已启动 并发=4 延迟=电影/分集 3s 根级 12s VicetkUrl=<未配置，整体禁用>`
  5. `0Harmony: 已加载 2.4.2.0 | 来源: 内嵌资源 | alc: Default`
  6. `RefreshItem: 补丁成功并已断言 (...) prefix=1 postfix=0`
  7. `All entry points have started`（Emby 正常启动完毕）
- **判定**：1-7 全出现 = 启动健康。第 4 行出现 = 验收 7（空转启动）的前半。

> 注：插件配置里的 VicetkUrl **在本步保持为空**（VICETK 新二进制还没部署）。
> 所以启动日志会显示 `回填=VicetkUrl:<未配置，禁用>`、`回填服务已启动 ... VicetkUrl=<未配置，整体禁用>`——这是预期形态，
> 说明「未配置 = 静默禁用」分支工作正常。步骤 3（VICETK 部署完成）后再填 VicetkUrl 并重启 Emby？——**不需要重启**：
> 回填服务每次 HandleCaptured 都实时读配置（GetVicetkUrl() 每次取 Plugin.Instance.Configuration），
> 填完配置即可生效，不占用第二次 Emby 重启。这是验收 4b 的入口。
>
> 本步能验的：H15 保护 + 口径防御 + 不自激 + 启动健康 + 单 DLL（验收 1/2/3/5/6/7/8 + 4a）。
> 「拿到 target → Apply」的完整自动链路等步骤 3 后补验（验收 4b/9/10）。

---

## 验收 1：H15 保护——4 条流不被 2 条覆盖（最关键）

**制造数据**：item 2848 现在库里有 4 条流（hevc/dts/PGSSUB/PGSSUB，T01 结束时已复位）。
先确认再动手：

```bash
# 1.1 读当前流数（应 = 4）
plink root@192.168.50.18 "curl -s -H 'X-Emby-Token: f01f88f42d1245838269d3912ea98a16' 'http://localhost:8096/Items?Ids=2848&Fields=MediaStreams' | grep -o 'Codec' | wc -l"
```

- 预期 `≥4`（Codec 字段每条流一个；若 <4 先用 T01 的复位 payload 恢复 4 条再继续）。

```bash
# 1.2 手动 POST 2 条（模拟「我们只探到 2 条」）
# payload 预先放在 /tmp/h15-fewer.json（Video+Audio 各 1 条，不带字幕）
plink root@192.168.50.18 "curl -s -X POST -H 'Content-Type: application/json' -H 'X-Emby-Token: f01f88f42d1245838269d3912ea98a16' -H 'X-Link-Token: <EventToken>' --data @/tmp/h15-fewer.json http://localhost:8096/api/link/mediaInfo?Path=<2848的Path>"
```

- **预期**：HTTP 200，但 `Status` 字段 = `skipped:downgrade-blocked`，`StreamCount=0`。
- **判定**（三条都满足才算过）：
  1. 响应 `Status=skipped:downgrade-blocked`
  2. 日志出现（格式固定便于 grep）：
     `[回填] ⚠ 流数下降/为空，跳过写入 itemId=2848 Reason=downgrade-blocked old=4[hevc,dts,PGSSUB,PGSSUB] new=2[hevc,dts]`
  3. 复查流数仍 = 4（**客户端仍能选到字幕**）：

```bash
plink root@192.168.50.18 "curl -s -H 'X-Emby-Token: f01f88f42d1245838269d3912ea98a16' 'http://localhost:8096/Items?Ids=2848&Fields=MediaStreams' | grep -o 'PGSSUB' | wc -l"
```

     预期 `2`（两条 PGSSUB 还在）。

```bash
# 1.3 对照组：AllowStreamDowngrade=true 后同样的 2 条 → 写入
# （改配置：插件配置页或直接改 /config/plugins/Emby.Plugin.Link.xml 加 <AllowStreamDowngrade>true</AllowStreamDowngrade> 后重启）
# 重复 1.2 的 POST
```

- **预期**：`Status=ok`，`StreamCount=2`，日志 `[回填] ⚠ 流数下降但显式允许降级，继续写入 ... Reason=downgrade-allowed`。
- **判定**：写入成功且日志 Reason=downgrade-allowed。
- **对照完必须把开关改回 false + 复位 2848（见验收 7）**。

> 注意：`X-Link-Token` 用插件配置里的 EventToken；没配 EventToken 时不校验，可不带。
> `/api/link/*` 还要过 Emby 全局鉴权，**双头缺一不可**（T01 教训）。

---

## 验收 2：口径防御——/mnt/share1 开头的 probePath 被 Error 拒掉

```bash
# 2.1 用 2848 的 strm 路径伪装成 probePath POST
# payload：{"Path":"<2848真实Path>","ProbePath":"/mnt/share1/电影/x/x.strm"}
plink root@192.168.50.18 "curl -s -X POST -H 'Content-Type: application/json' -H 'X-Emby-Token: ...' -H 'X-Link-Token: ...' --data @/tmp/h15-wrongroot.json http://localhost:8096/api/link/mediaInfo"
```

- **预期**：HTTP 200，`Status=skipped:probe-path-wrong-root`，`StreamCount=0`。
- **日志预期**：`Link: probePath 是口径①（Emby strm 路径 /mnt/share1/...），该目录下只有 .strm 没有真实媒体文件，ffprobe 必然失败；正确口径是③（挂载真实文件，如 /mnt/cloudnas/…/x.mkv）`
- **判定**：Reason=probe-path-wrong-root 且日志明确指出口径错误（不是笼统的「探测失败」）。

---

## 验收 3：mode=none 不自激（ffprobe 请求次数零变化）

用 Emby Web 触发一次 item 2848 的「刷新元数据」（默认模式），观察：

```bash
# 3.1 刷新前记 ffprobe 相关日志行数
plink root@192.168.50.18 "docker exec emby sh -c 'grep -ac \"MediaInfo\" /config/logs/embyserver.txt'"
# 3.2 Web 里点刷新 → 等 15s → 再数
plink root@192.168.50.18 "docker exec emby sh -c 'grep -ac \"MediaInfo\" /config/logs/embyserver.txt'"
# 3.3 插件日志确认空转
plink root@192.168.50.18 "docker exec emby sh -c 'grep -a \"回填跳过\" /config/logs/embyserver.txt | tail -5'"
```

- **预期**：
  - `RefreshContext: itemId=2848, action=..., suppressed=False, ua=...`（补丁捕获正常）
  - 无 `[回填]` 开头的写入日志（VicetkUrl 未配置，HandleCaptured 在 VicetkUrl 检查处 return，连 item 查询都不做）
  - ffprobe/MediaInfo 日志行数与插件部署前同一场景持平（**不自激 = 插件不额外触发探测**）
- **判定**：出现 `RefreshContext` 且 5s 内无 `[回填] ✔ 写入轨道`（不自激），且回填相关日志为空（VicetkUrl 空 → 静默禁用）。
- 附带验证验收 7 前半：这一步证明 `EnableHarmonyPatches=true` 时回填服务空转不干扰刷新。

---

## 验收 4：3s / 12s 延迟与 4 槽并发

### 4a. 配置链路（VICETK 部署前即可验）

```bash
# 4.1 确认启动日志里的延迟参数（已在 1.3 第 4 行）
plink root@192.168.50.18 "docker exec emby sh -c 'grep -a \"回填服务已启动\" /config/logs/embyserver.txt'"
```

- **预期**：`并发=4 延迟=电影/分集 3s 根级 12s`
- **判定**：参数正确 = 配置链路通。

### 4b. 真实延迟观察（VICETK 部署 + 填 VicetkUrl 后解锁）

```bash
# 4.2 填 VicetkUrl（用 VICETK 实际地址；填完不用重启 Emby，实时生效）
# 插件配置页填，或直接改 /config/plugins/configuration/Emby.Plugin.Link.xml 后等下次刷新触发
# 4.3 对一个分集（Episode）Web 点「刷新元数据」→ 盯日志时间戳
plink root@192.168.50.18 "docker exec emby sh -c 'grep -a \"RefreshContext\|\[回填\]\" /config/logs/embyserver.txt | tail -10'"
```

- **预期**（分集）：
  - `RefreshContext: itemId=X, ...`（T+0s）
  - 约 3s 后：`[回填] itemId=X ... mode=probe|cached|none ...`（3s 延迟生效的现场证据）
- 对剧集根（Series）重复一次：`RefreshContext`（T+0）→ 约 12s 后出现根级整树日志 `回填：根级整树 rootId=X 子项=N`。
- **判定**：分集 ~3s、根级 ~12s（±1s 容忍），且根级能看到子项逐个处理。
- **失败特征**：立即出现 `[回填]`（延迟没生效）或永不出现（事件没进 HandleCaptured）——分别对应两种不同 bug，按时间戳区分。

### 4c. mode=none 完整链路（同 4b 前置）

选一个 VICETK 明确没有缓存的条目（Go 侧会返回 `{"mode":"none"}`）：

- **预期**：`[回填] itemId=X name=... mode=none reason=mode-none ...` + Debug 行 `回填跳过：mode=none，P3 交给 Emby 自身`，且**没有任何 ffprobe / 写入动作**。
- **判定**：出现 mode=none 跳过日志 + 该条目 5s 内无 `[回填] ✔ 写入轨道` + Emby 侧无新增探测日志（不自激）。

### 4d. cached 端到端（同 4b 前置）

选一个 VICETK 已有 mediainfo 缓存但挂载未命中（会返回 mode=cached）的条目：

- **预期**：`[回填] ✔ 写入轨道 ... mode=cached Reason=first-write|ok`，流数与 VICETK 缓存一致，字幕轨不丢（H15 对 cached 同样生效）。
- **判定**：写入成功且 Read-back 一致；若 cached 轨道数 < 库里现有，必须出现 downgrade-blocked 而不是覆盖。
- **额外检查（坑 13：MapStreams 唯一映射处）**：同一条片先用 cached 回填、再手动 ffprobe 直探，两边字幕轨都在——证明 DTO 映射没有第二份漂移。

---

## 验收 5：日志口径复查（Reason 全部出现在预期位置）

```bash
# 5.1 grep 所有 [回填] 行
plink root@192.168.50.18 "docker exec emby sh -c 'grep -a \"\[回填\]\" /config/logs/embyserver.txt'"
```

- **判定**：每行都能归到下面之一，且新旧流 Type 分布都打出来了：
  - `✔ 写入轨道 ... Reason=first-write|ok|downgrade-allowed`
  - `⚠ 流数下降/为空，跳过写入 ... Reason=empty|downgrade-blocked`
  - 无裸 `old=4 new=2`（没带分布的）格式。
- 同时 `grep -a "skipped:" ` 确认 API 响应侧的 Status 形态一致。

---

## 验收 6：GET /Plugins = 20 + 无 0Harmony.dll 外泄

```bash
plink root@192.168.50.18 "curl -s -H 'X-Emby-Token: ...' http://localhost:8096/Plugins | grep -c '<Name>'"
plink root@192.168.50.18 "docker exec emby sh -c 'ls /config/plugins/ && ls /config/transcoding-temp 2>/dev/null | grep -i harmony; true'"
```

- **判定**：`/Plugins` = 20；`/config/plugins/` 只有 `Emby.Plugin.Link.dll` 一个文件（无 0Harmony.dll / 无 .bak / 无 LinkP1bSearch.dll）。

---

## 验收 7：item 2848 复位 + 客户端可选字幕

```bash
# 7.1 复位 4 条流（用 T01 验收时留的复位 payload /tmp/item2848-restore.json——4 条 + RunTimeTicks 81945620000）
# 注意：复位前确认 AllowStreamDowngrade 已改回 false
plink root@192.168.50.18 "curl -s -X POST -H 'Content-Type: application/json' -H 'X-Emby-Token: ...' -H 'X-Link-Token: ...' --data @/tmp/item2848-restore.json http://localhost:8096/api/link/mediaInfo"
# 7.2 复查
plink root@192.168.50.18 "curl -s -H 'X-Emby-Token: ...' 'http://localhost:8096/Items?Ids=2848&Fields=MediaStreams,RunTimeTicks' | grep -o 'PGSSUB' | wc -l"
```

- **判定**：流数=4（含 2 PGSSUB）、RunTimeTicks=81945620000、`Status=ok`（4≥4 走 Reason=ok）。
- **日志预期**：`✔ 写入轨道 itemId=2848 Reason=ok old=2[hevc,dts] new=4[...]`（对照组写完后的 old 是 2）。

---

## 验收 8：Emby 健康

```bash
plink root@192.168.50.18 "curl -s -o /dev/null -w '%{http_code}\n' -H 'X-Emby-Token: ...' http://localhost:8096/System/Info"
plink root@192.168.50.18 "curl -s -o /dev/null -w '%{http_code}\n' -H 'X-Emby-Token: ...' http://localhost:8096/Plugins"
plink root@192.168.50.18 "docker exec emby sh -c 'grep -ac \"Error.*Link\" /config/logs/embyserver.txt'"
```

- **判定**：`/System/Info` 200、`/Plugins` 200；`Error.*Link` 行数 = 启动健康基线（重启后应为 0，或只有已知无害行——逐条贴出来由 team-lead 判）。

---

## 收尾（窗口最后一步）

1. `/tmp/h15-fewer.json`、`/tmp/h15-wrongroot.json`、`/tmp/Emby.Plugin.Link.dll` 删掉（临时证据不入库）。
2. `embyserver.txt` 里本次验收段 `cp` 一份到 `/tmp/embyserver.t02-<phase>.txt`（与 T01 证据命名一致，**不动 p1-search 的三个文件**）。
3. VicetkUrl 保留在配置里（真实出口已就位，留着是正常运营态；如果 team-lead 要求撤，改回空即可）。
4. 向 team-lead 回：8+3 项逐条 PASS/FAIL + 关键日志原文（验收 1 的三条判定、验收 2 的 Error 日志、验收 3 的 RefreshContext 行、验收 4b 的延迟时间戳）+ 最终 dll md5 + Emby 健康。
5. p0-harmony 侧同步观察：全库重推的 library.new 是否被新台账拦下、TG 不再重复发卡（那是他的验收，我只是同一窗口不干扰；若日志里出现大批量 `RefreshContext ... suppressed=False` 洪峰，是他的场景，我记录但不判定）。

---

## 验收总表（rev2：两栏分层）

### A. 本轮必验（VICETK 部署前后都能验，窗口主线）

| # | 项 | 判定核心 |
|---|---|---|
| 1 | H15 少流保护 4→2 不写入 | Status=skipped:downgrade-blocked + 日志带两边分布 + PGSSUB 仍在；对照组 downgrade-allowed |
| 2 | 口径防御 /mnt/share1 | Status=skipped:probe-path-wrong-root + Error 指出口径① |
| 3 | 不自激 | RefreshContext 出现 + 5s 内无写入 + 探测日志持平 |
| 4a | 3s/12s/4 槽配置链路 | 启动日志参数行 |
| 5 | 日志口径 | Reason 全部落位 + 分布齐全 |
| 6 | /Plugins=20 + 单 DLL | 无 0Harmony.dll 外泄 + 无残留插件 |
| 7 | 2848 复位 | 4 条流 + RunTimeTicks 81945620000 |
| 8 | Emby 健康 | /System/Info 200 + Error 基线 |
| — | TG 去重现场观察（p0 的验收，同窗口） | 全库重推 library.new 被台账拦下、TG 不重复发卡（我只记录不判定） |

### B. 视 VICETK 部署解锁（步骤 3 完成后照原口径补验）

| # | 项 | 判定核心 |
|---|---|---|
| 4b | 3s/12s 真实延迟 | 分集 ~3s、根级 ~12s ±1s，根级见整树日志 |
| 4c | mode=none 完整链路 | mode=none 跳过 + 零自激探测 |
| 4d | cached 端到端 | 写入成功 + 字幕不丢 + cached/ffprobe 双路字幕一致 |

### C. 仍顺延（窗口内时间不够，不硬塞）

| # | 项 | 原因 | 顺延到 |
|---|---|---|---|
| — | 4 槽并发压测 | 需要批量条目 + 稳定挂载，窗口内塞不下会挤占 p0 的观察 | Go 侧合体运营期 |
| — | late-wins 取消前一次 | 需要同一 item 两条快速连续刷新打到真实出口，观察窗口难控 | 同上 |

> B 组对应的代码路径在单测/静态检查里已覆盖（StreamWriteDecision 9 例 + HandleCaptured 分支纯逻辑）；
> C 组属于「量」的验证而非「对错」的验证，风险面已被 A/B 覆盖。
