# CHANGELOG — 变更记录（复盘文档）

> 每次修改、修复 bug、增减功能都必须在此追加一条记录（最新在上）。
> 格式：`## [日期] 类型: 标题` + 改了什么 / 为什么改 / 怎么验证 / 影响范围。
> 类型：feat（功能）/ fix（修复）/ refactor（重构）/ docs（文档）/ infra（部署/环境）。

---

## [2026-12-07] feat: 插件承接通知 Emby 更新（refresh-notify 通道）

**改了什么**
- 新增 `POST /api/link/refresh-notify` 端点（双头鉴权：`X-Emby-Token` + `X-Link-Token`，复制版 CheckToken）
- `Refresh/RefreshNotifyService` 编排：ResolveByPath → Classify → 刷新 → `MediaInfoRestoreService.Trigger` 回填
- added 门控：Movie/Episode（Leaf）刷单条目；Series/Season/Folder/null 刷所属 CollectionFolder 整库
- deleted 只删条目：`DeleteItem(DeleteFileLocation=false)`，绝不连磁盘目录一起删
- 库级刷新走 `IProviderManager.QueueRefresh` + `Recursive`（4.10 才有的属性，反射运行期设置），等价 HTTP `?Recursive=true`
- 刷新选项构造改 `new DirectoryService(IFileSystem)`（4.10 SimpleInjector 不注册 IDirectoryService）

**为什么改**
- 把「VICETK 通知 Emby 更新」从 VICETK 直连 Emby API 演进为插件在 Emby 进程内承接，删除场景从根上消除「Emby 连目录一起删」的历史坑

**怎么验证**
- `dotnet test` 126 全过
- 真机 4.10.2 联调：叶子新增回填（7 轨）、库级回填（整树递归）、删除只删条目（strm 文件仍在）、D-1 递归扫库（新增 strm 被扫进库）均验证通过

**影响范围**：VICETK 侧需配合部署（link_refresh/link_token + 挂载 `/opt/link-service/state.json:ro`）；直连 fallback 路径完整保留

---

## [2026-12-05] infra: VICETK 项目定位澄清 + fork 上游同步

**改了什么**
- 确认 VICETK = vic4728/115-station（fork of pancras-loe/115-station）的 custom 分支：主体 115-station + ETK 部分功能移植（约 20 个 vicetk*.go，internal/api/）+ 个人需求定制
- 同步上游 master（1c55c9f TG 机器人修复）→ custom（merge commit 7db4b0b），custom 现 ahead 109 / behind 0
- 用户级记忆 + DEV_ENV.md §0.1 写入项目拓扑与分支策略

**为什么改**
- 明确代码修改路径（fork 仓库 custom 分支 → 同步宿主机 → compose build），避免直接改宿主机拷贝导致漂移

**怎么验证**
- `gh api repos/vic4728/115-station/compare/master...custom` → ahead 109 / behind 0
- 宿主机 `/opt/115-station` 含 19 个 vicetk*.go（与 GitHub custom 分支一致）

**影响范围**：VICETK 后续所有定制开发的基准路径；上游更新同步方式（GitHub API merge，非 rebase）

---

## [2026-12-04] docs: 仓库描述中性化（移除第三方项目对照表述）

**改了什么**
- Emby.Plugin.Link：README/configPage.html/csproj Description/VicetkNfoProviderBase 注释，共 6 处
- link-service：link_service.py 注释/docstring/CLI description（24 处）+ README + docker-compose.yml（3 处）
- 对照性表述改中性："类 ETK 一键安装"→"一键自动部署"、"ETK 类后端"→"联动服务后端"等；VICETK 产品名保留

**为什么改**
- 用户红线：仓库描述不带对第三方项目的对照性表述（避免 PR 时归属混淆）

**怎么验证**
- 逐行上下文脚本复核（区分 VICETK 子串）：双仓库独立引用 = 0
- 插件 dotnet build 0 错误；PR #1/#2 CI 绿勾合入

**影响范围**：所有对外可见的文档与注释；红线已写入跨会话记忆

---

## [2026-12-04] infra: GitHub 仓库建立 + CI 流水线 + PR 工作流

**改了什么**
- 新建 vic4728/Emby.Plugin.Link（main）与 vic4728/link-service（main），基线提交含完整三段式描述
- 各加 `.github/workflows/ci.yml`：插件 dotnet build Release + DLL 产物校验；服务端 py_compile + find_free_port 冒烟
- README 增加"分支工作流说明"章节

**为什么改**
- 用户要求：功能走 PR 流程、main 干净、提交描述规范（改了什么/为什么改/怎么验证），便于后期 PR 给上游作者审核

**怎么验证**
- Actions 双仓库全绿（17s / 10s）；PR 全流程演练（feat 分支 → CI → merge → 删分支 → main 同步）

**影响范围**：后续所有功能开发的固定流程；注意 MCP token 无建仓权限，用 gh CLI

---

## [2026-12-04] feat: VICETK NFO 读取器+保存器（防覆写，v1.1.0.1）

**改了什么**
- 读取器：ILocalMetadataProvider 四子类（Movie/Series/Season/Episode），Order=-100 优先于官方 Nfo
- 保存器：IMetadataSaver 四子类——保护性写入策略：
  - NFO 已存在 + 非用户编辑（MetadataImport/Download）→ 拒绝写入（保 VICETK 中文数据）
  - 用户编辑（MetadataEdit）→ XmlDocument DOM 合并，仅改可编辑字段，actor/tmdbid/私有节点原样保留
  - NFO 不存在 → 全新 Kodi 格式（lockdata=true）
  - 原子写（tmp+move）+ .vicetk_bak 备份

**为什么改**
- VICETK 刮削的中文化元数据（write_nfo 落盘）会被 Emby 自动刷新刷洗回英文 TMDB 数据

**怎么验证**
- 三处下拉实测：读取器 ['VICETK NFO','Nfo']、保存器 ['Nfo','VICETK NFO']
- 防覆写：FullRefresh(ReplaceAllMetadata) 前后条目 NFO md5 一致（PASS）
- 编辑合并：API 改 Taglines 后 tagline 写入、plot/actor×15/tmdbid 全保留；还原测试通过
- 踩坑记录：IMetadataSaver 在 Controller.Library 命名空间；LibraryOptions 更新需 {Id, LibraryOptions:{}} 嵌套；DTO 编辑用 Taglines 数组；BaseItem 无 People 属性

**影响范围**：电影库已配 MetadataSavers=['VICETK NFO']；其他库需手动配置

---

## [2026-12-04] feat: VICETK NFO 元数据获取器（v1.0.2.0）

**改了什么**
- VicetkNfoProviderBase：NFO 定位（同名.nfo > movie.nfo/tvshow.nfo > Episode 按 SxxExx 匹配）+ XML 解析（plot CDATA/actor+tmdbid/uniqueid/genre/studio）+ 映射到 MetadataResult
- VicetkNfoRemoteProviderBase<TItem,TLookup>：IRemoteMetadataProvider 泛型基类 + 四个非泛型封闭子类
- Name="VICETK NFO"，Order=-100（排获取器首位）

**为什么改**
- 用户要求对齐 ETK 能力：媒体库"获取器"下拉出现插件选项；VICETK 无 HTTP 元数据 API，改读其落盘 NFO

**怎么验证**
- /Libraries/AvailableOptions 四类 TypeOptions 的 MetadataFetchers 均含 VICETK NFO（Movie 排首位）
- 超时空同居 FullRefresh 后条目 Overview 与 NFO plot 逐字一致
- 踩坑记录：①获取器只列 IRemoteMetadataProvider（Type=4），ILocalMetadataProvider 归读取器（Type=3）②宿主 AllConcreteTypes 过滤 !IsGenericType——泛型 Provider 不会被扫描，必须建非泛型封闭子类 ③4.8.5 SDK 无 ItemLookupInfo.Path，运行时反射读取

**影响范围**：NFO 命中的条目元数据来源从 TheMovieDb 变为 VICETK 中文数据

---

## [2026-12-04] fix: 配置页加载失败两连（v1.0.0.2）

**改了什么**
- 修复 404：页面 Name 改为第三方惯例 "Link/configPage"（整体含斜杠字符串）
- 修复 prototype 报错：config.js 重写为 AMD 模块（define(['baseView',...]) 返回继承 BaseView 的 View 构造函数）；configPage.html 按官方结构重写（data-controller="__plugin/Link/configPageJs"、.content-primary、inputContainer 类）

**为什么改**
- 反编译确认：服务端按 PageInfo.Name 全字符串匹配不解析斜杠；4.x 前端要求 AMD+BaseView 继承

**怎么验证**
- 用户报错 URL（6086 多站点代理）返回 200 + HTML；ping 1.0.0.2 通过

**影响范围**：配置页命名与脚本规范已固化（后续页面照此模式）

---

## [2026-12-04] infra: link-service 迁移 Compose 部署（零手动部署定型）

**改了什么**
- 服务器形态三连演进：本机 systemd 版（Windows 5257）→ SSH 部署 → **Compose 容器版（Emby 宿主机 192.168.50.18:/opt/link-service）**
- docker-compose.yml：python:3.12-slim + host 网络 + 挂载 docker.sock/Emby 配置/VICETK 配置(ro)
- 修复 Docker Socket 大归档 PUT ConnectionReset：分块发送（64KB memoryview）+ shutdown(SHUT_WR)
- systemd 版 disable 停用

**为什么改**
- 用户确认 VICETK 与 Emby 同主机 → link-service 应同宿主机部署，docker.sock 通道零凭据零 SSH

**怎么验证**
- 容器内 docker.sock 部署单测通过；全新状态（删 DLL+重启）→ docker exec 一条 install 命令完整恢复
- reconcile 113 条转发 113/113，VICETK 入库事件累计 467 条

**影响范围**：运维入口变为 docker compose/docker exec；开发机仅改码+pscp 同步

---

## [2026-12-04] feat: 端口自动同步 + 双令牌模型（link-service）

**改了什么**
- serve 端口被占自动顺延（+1..+20），实际端口写 state.json（service_port）；install 读它生成 ServerUrl，三方端口一致
- 双令牌：push_token（=插件 ApiKey，出站校验）/ event_token（=插件 EventToken，入站回调）分离，服务端两者都接受
- VICETK token 三级获取：SSH 反查 users.db > 同机直读 setting.yaml（emby-notify 段）> 无
- 事件映射修正：VICETK 只识别入库类——Added/Updated/Reconcile→item.add，Removed→item.deleted

**为什么改**
- 端口/令牌硬编码导致换部署环境即失效；VICETK 401 拒收 item.updated

**怎么验证**
- 占用 5257 启动第二实例自动切 5258 并写 state；reconcile 全链路转发成功

**影响范围**：换端口/换 IP 部署零配置改动

---

## [2026-12-04] feat: 插件初版上线（事件推送 + 对账 + 回调控制）

**改了什么**
- 监听 Added/Updated/Removed 去抖合并推送 {ServerUrl}/api/link/events（200条/批）
- 计划任务 reconcile 全量对账；回调 /api/link/{ping,libraries,refresh,reconcile}
- 配置页 + DLL 一键安装骨架

**为什么改**
- 替代 Webhook 方案，实现 Emby→VICETK 可靠事件通道（Webhook 无重试/无对账）

**怎么验证**
- MockEmby 端到端测试 + 真实环境 reconcile 113 条全量转发成功

**影响范围**：项目奠基版本 1.0.0.0

---

## 复盘索引（按主题）

| 主题 | 相关记录 |
|------|----------|
| Emby 插件元数据体系 | 2026-12-04 feat ×2（获取器/读取器保存器） |
| Emby 插件 UI 规范 | 2026-12-04 fix（配置页两连） |
| 部署形态演进 | 2026-12-04 infra ×2（Compose 定型/端口令牌） |
| 仓库与流程 | 2026-12-04 infra（GitHub+CI）、2026-12-05 infra（定位澄清） |
