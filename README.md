# CSConfig

RTOS 无关的 C# 响应式软件配置引擎、强类型可执行设备树模型与宿主工具链（CLI / WPF）。  
An RTOS-agnostic C# reactive software configuration engine, strongly-typed executable device tree model, and host toolchain (CLI / WPF).

---

## 仓库结构 / Repository Layout

| 目录 / Directory | 说明 / Description | NuGet Package |
|---|---|---|
| `Config/` | 响应式软件配置引擎、C# 编写 DSL 与 Roslyn sidecar 编译器 / Reactive configuration engine, authoring DSL, and Roslyn sidecar compiler | `CSConfig.Config` |
| `Hardware/` | 强类型硬件/设备树模型、芯片/板级描述与 FDT 二进制编解码 / Strongly-typed hardware & device tree model, FDT binary encoder/decoder | `CSConfig.Hardware` |
| `Codegen/` | 代码生成公共工具与 Write-If-Changed 输出辅助 / Code generation utilities and Write-If-Changed helpers | `CSConfig.Codegen` |
| `Hosting/` | RTOS 无关宿主契约（`IHostAdapter` 等），供 CLI/WPF 与各 RTOS 宿主插件解耦协作 / RTOS-agnostic host adapter contracts (`IHostAdapter`, etc.) | `CSConfig.Hosting` |
| `AuthorCompiler/` | 独立编写期编译器工具 / Standalone authoring compiler tool | *(App / non-packable)* |
| `Cli/` | 基于 `System.CommandLine` 的命令行宿主（通过 `--host <adapter.dll>` 加载 RTOS 宿主插件） / Command-line host loading RTOS host plugins via `--host` | *(App / non-packable)* |
| `Wpf/` | 基于 WPF 的图形化配置与硬件拓扑编辑器 / WPF graphical configuration & hardware topology editor | *(App / non-packable)* |
| `Wpf/Tests/` | RTOS 无关的通用 WPF/宿主自检程序（`HostChecks`） / RTOS-agnostic WPF & host verification suite (`HostChecks`) | *(Test / non-packable)* |

RTOS 专属宿主适配（例如 NuttX）独立维护在各自仓库中（如 [`CSConfig.NuttX`](https://github.com/Nuttx-TypeDriverFramework/CSConfig.NuttX)），通过标准 NuGet 包引用 `CSConfig.*`。  
RTOS-specific host adapters (such as NuttX) live in separate repositories (e.g. [`CSConfig.NuttX`](https://github.com/Nuttx-TypeDriverFramework/CSConfig.NuttX)) and consume `CSConfig.*` as standard NuGet packages.

---

## 构建、测试与打包 / Build, Test, and Pack

需要 / Prerequisites: **.NET 10 SDK** (WPF projects require Windows).

```powershell
# Build the entire solution
dotnet build CSConfig.sln -c Release

# Run RTOS-agnostic WPF host checks
dotnet run --project Wpf/Tests/HostChecks.csproj -c Release -- --standalone

# Pack the 4 library NuGet packages (Config, Hardware, Codegen, Hosting)
dotnet pack CSConfig.sln -c Release -o artifacts/nupkg
```

可通过 `-p:Version=x.y.z` 覆盖默认版本号（`1.0.0`）。  
Override the default version (`1.0.0`) with `-p:Version=x.y.z`.
