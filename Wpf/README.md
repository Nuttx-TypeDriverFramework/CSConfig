# CSConfig 配置编辑器（Windows）

打开发布目录中的 `CSConfig.Wpf.exe` 即可启动编辑器。发布版需要 Windows 上的 .NET 10 桌面运行时。若从源码运行，请安装 .NET 10 SDK，在包含 CSConfig 工具的目录下执行：

```powershell
dotnet run --project Wpf/CSConfig.Wpf.csproj
```

## 宿主插件发现

`CSConfig.Wpf` 本身不绑定任何具体目标平台或宿主格式，而是通过 `CSConfig.Hosting` 定义的 `IHostAdapter` 插件接口动态加载宿主适配层：

1. 通过命令行 `--host <id|路径>` 显式指定宿主插件 ID、插件目录或程序集路径。
2. 通过环境变量 `CSCONFIG_HOST_PLUGIN` 指定插件 ID、目录或程序集路径。
3. 自动扫描程序集目录旁的 `hosts/*/*.dll` 或 `CSConfig.*.dll`。

当未加载宿主插件时，`CSConfig.Wpf.exe` 支持以只读快照视图浏览已保存的 `.csconfig` 配置文件（及同目录可选 `config-snapshot.json`）；无宿主插件的 `C# 计算示例` 交互运行由独立自检入口 `Wpf/Tests/HostChecks.csproj -- --standalone`（内部以 `new CatalogWindow(..., demo: true)` 启动）驱动。

## 配置文件与工作区

- 启动编辑器后点击首页的“打开配置文件…”，选择已有的 `.csconfig`。编辑时使用工具栏的“打开配置…”或 `Ctrl+O` 可切换文件。若当前编辑尚未保存，窗口会先询问是否放弃更改。
- 从已配置项目的 build 目录新建配置时，在首页点击“从已配置项目新建配置…”，选择该项目的 build 目录。编辑器从基线和默认值创建未命名文档，首次保存会询问文件名。
- 通过 `--workspace <目录>` 启动则绑定该工作区目录及宿主插件定义的默认配置文件（若打开后未做任何修改直接关闭，绝不创建或触碰默认配置文件）。
- “保存”（`Ctrl+S`）按字节级 Write-If-Changed 原子写入状态栏显示的当前文件；文件已存在且未修改时，“保存”按钮自动禁用（Dirty Gate）。“另存为…”（`Ctrl+Shift+S`）写入所选 `.csconfig` 后将其设为当前文件。
- 打开带项目身份的 `.csconfig` 文件时，若本机缺少对应注册包或定义不匹配，窗口会进入只读快照视图，显示问题原因并支持搜索已保存的用户值、有效值与规则来源，且可点击“重试自动恢复”。

```powershell
.\CSConfig.Wpf.exe "D:\Product A\build\selections.csconfig"
.\CSConfig.Wpf.exe --open-file "D:\Product A\build\debug.csconfig"
.\CSConfig.Wpf.exe --workspace "D:\Product A\build" --host <host-id>
```

### Windows 双击打开

在发布目录运行以下命令为当前用户注册 `.csconfig` 文件关联：

```powershell
.\FileAssociation.ps1 -EditorPath .\CSConfig.Wpf.exe
```

移除当前用户的 CSConfig 打开方式注册：

```powershell
.\FileAssociation.ps1 -Unregister
```

## 界面功能

- **配置选项**：
  - 支持按菜单层级或按源文件浏览，支持名称、提示、源文件路径及候选选项实时搜索（自动剥离当前宿主符号前缀）。
  - 选中配置项可编辑布尔、三态、整数、十六进制、字符串或单选组；对受硬件事实、外设依赖或配置规则锁定的只读项，详情区展示因果来源与控制项跳转按钮。
  - 可展开“查看 C# 声明”定位源码文件与行号；若当前宿主提供原始迁移映射，还可切换到迁移对照页签。
  - 支持复制显示名称、复制完整符号宏名（工具按钮、右键菜单及树内 `Ctrl+C`）。
- **硬件视图**：
  - 当加载的型号包含 `IHardwareFacts` 时，自动启用“硬件视图”页签，展示摘要信息（主板名、芯片、架构、控制台设备、指纹、预留驱动）、主板设备列表、设备别名（区分必需/可选）、衍生板差异列表，以及被硬件锁定的配置符号与来源；支持按符号/来源过滤，双击或点击“定位”直接跳转回对应配置选项。

## 独立 UI 自检

运行通用 WPF 无宿主依赖的独立自检（含树展开/折叠、虚拟化、双向联动死循环回滚、计算示例及硬件视图检查）：

```powershell
dotnet run --project Wpf/Tests/HostChecks.csproj -- --standalone
```
