# 配置作者示例

[CSConfig.cs](CSConfig.cs) 是普通的 C# 文件。菜单类 `ArithmeticMenu : Menu` 公开输入项、选项组和计算结果属性，与产品目录中的其它侧车模块使用同一套作者接口。这个例子在独立配置树中运行。

| 作者声明 | 编辑和导出时的行为 |
| --- | --- |
| `Config<int>`、`DefaultFrom` | 第一个输入默认为 2，第二个输入默认等于第一个加 1。将第一个改为 4 时，第二个自动取 5；用户可以把第二个覆盖为 8。 |
| `Choice<Operation>`、`Option`、`Default` | 加法、减法二选一，默认加法。枚举选项关联各自的配置符号。 |
| `Computed<int>` | 保持“结果等于所选运算作用于两个输入”的关系。例如 4 和 8 选择加法得到 12，选择减法得到 −4。输入变化后，窗口值与导出值同步更新。直接写结果会被拒绝。 |
| 普通 C# `if (enabled.Value) / else` | 开启时出现活动分支及结果，关闭时出现空闲分支。头文件只发出当前分支的有效值。 |
| `Require` | 打开计算时，两个输入都必须非负。违反规则时报告作者填写的原因，单次编辑会回退，已有头文件保持原样。 |

`Config<T>` 支持 bool、Tristate、int、Hex 和 string。直接持有选项时，使用 `first.Value` 读取强类型值。跨文件引用使用例如 `Symbols.Build2Pass.Value` 的具名属性，跨模块组合使用 `Include<OtherMenu>()`。特殊三态条件的 `.Raw` 运算保留模块值 m。计算结果使用 C# 的 `checked` 加减法。

PC 构建器负责保留声明分支的结构，并在配置改变时用当前值重新判断条件。将随配置变化的数值计算放进 `DefaultFrom`、`Computed` 或 `Require` 委托中。声明块中只放菜单和配置声明；带副作用的 I/O 不属于配置求值。无需在作者文件中指定源行号。

从本目录运行 `python test_sum.py` 可复验默认值跟随、显式覆盖、互斥选择、只读结果、依赖关闭及约束失败后的输出完整性。自行导出一份默认配置可运行以下命令。

```powershell
dotnet run --project ../../../Cli/CSConfig.Cli.csproj -- export-standalone --source authoring-example --output config.h
```
