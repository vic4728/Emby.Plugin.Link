# 开发环境与工具链

本文件记录本机/本仓库做 Emby 插件开发、真机验证、内部实现探查所需的环境事实与工具，
避免每次都重新摸索（尤其是那些"踩过一次就知道"的坑）。

---

## 测试环境

| 项 | 值 |
| --- | --- |
| 测试机 | `192.168.50.18` |
| Emby | 4.10.2.0，Docker 容器名 `emby`（host 网络） |
| Web | `http://192.168.50.18:8096` |
| 插件目录 | 宿主机 `/opt/emby/config/plugins` ↔ 容器内 `/config/plugins` |
| 日志目录 | 宿主机 `/opt/emby/config/logs` ↔ 容器内 `/config/logs` |
| 日志文件 | `embyserver.txt`（**不是** `.log`；每次启动被截断重写，旧内容不留档） |
| 管理 API Key | 请求头 `X-Emby-Token: <APIKEY>` |

**两个必须记住的坑：**

1. **每次 `docker restart emby` 会截断 `embyserver.txt`。** 要留证必须在重启**前**先
   `cp /opt/emby/config/logs/embyserver.txt /tmp/<名字>.txt`。
2. **宿主机 `/tmp` ≠ 容器 `/tmp`。** 插件的运行时配置文件**绝不能**放 `/tmp`：
   从宿主机写进去，容器读不到，插件会静默回落到默认值，排查起来极其费时。
   要放就放 `/opt/emby/config/`（容器内 `/config/`，已 bind mount），或用
   `docker exec emby sh -c '...'` 在容器内写。

---

## 构建环境

| 项 | 值 |
| --- | --- |
| .NET SDK | 10.0.301 |
| 插件 TFM | `netstandard2.0`（`LangVersion 8.0`） |
| Emby 运行时 | 自包含 .NET 8.0.28（`/system/EmbyServer.runtimeconfig.json`） |
| 单 DLL 交付 | `bin/Release/` 下除 `.deps.json` 外只能有 `Emby.Plugin.Link.dll` 一个文件 |

**`netstandard2.0` + C# 8 的硬限制（写完必须自查）：**

- 不能用：`record` / `init` / `??=` / `is not` / target-typed `new()` / 关系模式
- 不能用：`Span<T>` / `Memory<T>`（`System.Memory` 是 `ExcludeAssets="runtime"`，只有编译期引用）
- `AssemblyLoadContext` 只能**反射**调用（`netstandard2.0` 不引用 `System.Runtime.Loader`）
- 可用：`var` / 字符串插值 / `nameof` / `?.` / 局部函数 / `out var` / 元组

---

## 工具

| 工具 | 位置 | 用途 |
| --- | --- | --- |
| `ilprobe`（离线只读 IL 反汇编器） | [`tools/ilprobe/`](tools/ilprobe/README.md) | 查 Emby 内部方法到底调了什么（如 `ItemRefreshService.Post` 是否自调 `QueueRefresh`）。**只读，不改 Emby 的 IL** |
| 离线 Emby 程序集副本 | 仓库根 `tools_api.dll` / `tools_ctrl410.dll` / `tools_impl.dll` | 分别对应容器内 `/system/Emby.Api.dll` / `MediaBrowser.Controller.dll` / `Emby.Server.Implementations.dll`，供 ilprobe 与编译期 `<Reference>` 使用 |

> `tools/` 目录下是独立工具工程，不参与插件构建。主工程 `Emby.Plugin.Link.csproj` 里用
> `<Compile Remove="tools\**\*.cs" />` 显式排除（与 `tests/` 同理），否则 MSBuild 的
> 默认 `**/*.cs` 通配会把工具源码编译进插件，直接导致编译失败。

### 常用验证命令

```bash
# 构建插件（必须 0 error，且 bin/Release 里只有一个 dll）
dotnet build -c Release

# 部署 + 重启 + 等就绪
pscp -batch -hostkey "<HOSTKEY>" -pw "<PW>" bin/Release/Emby.Plugin.Link.dll \
     root@192.168.50.18:/opt/emby/config/plugins/
plink -batch -hostkey "<HOSTKEY>" -pw "<PW>" root@192.168.50.18 "docker restart emby"
curl -s -o /dev/null -w "%{http_code}\n" http://192.168.50.18:8096/System/Info/Public

# 看插件是否被加载、日志里有无自定义诊断前缀
plink ... "grep -n '<诊断前缀>' /opt/emby/config/logs/embyserver.txt"

# 确认插件已卸载（清理后必须做）
curl -s -H "X-Emby-Token: <APIKEY>" http://192.168.50.18:8096/Plugins
```

---

## 插件运行时环境事实（实测，勿再重复验证）

- 插件由 Emby 用 `Assembly.Load(byte[])` 装载，跑在**隔离的 individual ALC** 里，
  且 `Assembly.Location` 为空 → **不能**用 `Assembly.Location` 定位自身文件（读嵌入资源可行）。
- `Emby.Api` / `0Harmony` 都在 `Default` ALC。
- `Emby.Api.dll`、`Emby.Server.Implementations.dll` 都是**纯 IL**（COR 头 `Flags=0x1`、
  `ManagedNativeHeader RVA=0`，非 ReadyToRun）→ Harmony detour 走常规 JIT 路径。
- `Harmony.DEBUG = true` 在 0Harmony 2.4.2 下**会抛异常**
  （`ArgumentException: The value cannot be an empty string. (Parameter 'path')`，
  因为内部 `FileLog.logPath` 默认空串）→ 生产代码一律不要开。
- 强类型 `using HarmonyLib;` 代码必须放在**独立的 `[MethodImpl(MethodImplOptions.NoInlining)]` 方法**里，
  在 0Harmony 装载完成后再调用；否则 JIT 阶段就可能因解析不到 `HarmonyLib` 而失败。
- 0Harmony 只能走 `AssemblyLoadContext.Default.LoadFromStream` 装载（同一 ALC 自动按身份去重）；
  **绝不要自建 ALC**，跨 ALC 会因 MonoMod 泛型约束报 `TypeLoadException`。

---

## 入站端点（refresh-notify）与 4.10 两个坑（2026-12-07 实测）

- 插件承接「通知 Emby 更新」端点：`POST /api/link/refresh-notify`（另有 `/plugin/link/refresh-notify` 登录态备用）。
  调用方必须**双头**：`X-Emby-Token: <api_key>`（过 Emby 4.10 全局鉴权，只带 `X-Link-Token` 会 401）+
  `X-Link-Token: <插件 EventToken>`（过插件自身 `CheckToken`）。
  EventToken 权威来源 = link-service `/opt/link-service/state.json` 的 `event_token` 字段（VICETK 只读挂载读取）。
- **坑 1：4.10 SimpleInjector 不注册 `IDirectoryService`。** `HostingHost.Resolve<IDirectoryService>()` 会抛
  `ActivationException`。构造 `MetadataRefreshOptions` 要 `new DirectoryService(HostingHost.Resolve<IFileSystem>())` 直构
  （对齐 Emby 核心 `ItemRefreshService.QueueRefresh`），不要走 DI。
- **坑 2：`MetadataRefreshOptions.Recursive` 是 4.10 才有的属性**（4.8.5 编译期 SDK 没有，直接写编译不过）。
  库级刷新要递归扫库（等价 HTTP `?Recursive=true`）时，用反射运行期 `SetValue("Recursive", true)`；
  进程内 `RefreshFullItem(CollectionFolder)` **不递归**，必须走 `IProviderManager.QueueRefresh` + Recursive 才能扫进新文件。

---

## 文档索引

| 文件 | 内容 |
| --- | --- |
| [`README.md`](README.md) | 插件功能与使用说明 |
| [`CHANGELOG.md`](CHANGELOG.md) | 版本变更记录 |
| [`tools/ilprobe/README.md`](tools/ilprobe/README.md) | IL 探针用法与离线程序集对照表 |
