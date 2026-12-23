using System.Text;
using CSConfig.Runtime;

namespace CSConfig.NativeLib;

internal static class NativeLibConfigCatalog
{
    public const string RootSource = "@nativelib/root";

    private enum CpuCore
    {
        CortexM0Plus,
        CortexM3,
        CortexM4,
        CortexM7,
        CortexM23,
        CortexM33,
        CortexM55,
        Custom
    }

    private enum FpuType
    {
        FpV4SpD16,
        FpV5SpD16,
        FpV5D16
    }

    private enum FloatAbi
    {
        Hard,
        SoftFp
    }

    private enum OptLevel
    {
        Og,
        O0,
        O2,
        O3,
        Os
    }

    private enum CStandard
    {
        C11,
        C17,
        C99
    }

    public static ConfigModule CreateRootModule(bool hasRuntimeBoardManifest, string? boardDisplayName = null)
    {
        string inheritHelp = hasRuntimeBoardManifest
            ? $"Inherit CPU/FPU/ABI flags and preprocessor defines directly from the bound runtime-board.icsboard ({boardDisplayName ?? "board runtime"})."
            : "Inherit CPU/FPU/ABI flags from a bound runtime-board.icsboard. No boardSupportPackage with runtime-board.icsboard is currently bound.";

        return new ConfigModule(RootSource, root =>
        {
            root.Title("ICS C Static Library Configuration");

            root.Menu("Target Architecture & ABI", archMenu =>
            {
                var inheritBoardAbi = archMenu.Config(
                        "ICS_LIB_INHERIT_BOARD_ABI",
                        "Inherit CPU/FPU/ABI flags from bound runtime-board.icsboard",
                        hasRuntimeBoardManifest)
                    .Help(inheritHelp);

                archMenu.Require(
                    () => !inheritBoardAbi.Value || hasRuntimeBoardManifest,
                    "ICS_LIB_INHERIT_BOARD_ABI requires a bound boardSupportPackage containing runtime-board.icsboard.");

                AuthorBranches.If(archMenu, () => !inheritBoardAbi.Value, () =>
                {
                    var cpu = archMenu.Choice<CpuCore>("ICS_ARCH_CPU", choice =>
                    {
                        choice.Prompt("Target CPU Core");
                        choice.Default(CpuCore.CortexM4);
                        choice.Option(CpuCore.CortexM0Plus, "ICS_ARCH_CORTEX_M0PLUS", "Cortex-M0+");
                        choice.Option(CpuCore.CortexM3, "ICS_ARCH_CORTEX_M3", "Cortex-M3");
                        choice.Option(CpuCore.CortexM4, "ICS_ARCH_CORTEX_M4", "Cortex-M4");
                        choice.Option(CpuCore.CortexM7, "ICS_ARCH_CORTEX_M7", "Cortex-M7");
                        choice.Option(CpuCore.CortexM23, "ICS_ARCH_CORTEX_M23", "Cortex-M23");
                        choice.Option(CpuCore.CortexM33, "ICS_ARCH_CORTEX_M33", "Cortex-M33");
                        choice.Option(CpuCore.CortexM55, "ICS_ARCH_CORTEX_M55", "Cortex-M55");
                        choice.Option(CpuCore.Custom, "ICS_ARCH_CUSTOM", "Custom Flags");
                        choice.Help("Select the target ARM Cortex-M CPU core or choose Custom Flags to enter raw architecture flags.");
                    });

                    AuthorBranches.If(archMenu, () => !cpu.Is(CpuCore.Custom), () =>
                    {
                        var fpuEnable = archMenu.Config<bool>("ICS_ARCH_FPU_ENABLE")
                            .Prompt("Enable Hardware FPU")
                            .DefaultFrom(() =>
                                cpu.Is(CpuCore.CortexM4) ||
                                cpu.Is(CpuCore.CortexM7) ||
                                cpu.Is(CpuCore.CortexM33) ||
                                cpu.Is(CpuCore.CortexM55))
                            .Help("Enable hardware floating-point unit (-mfpu and -mfloat-abi). Enabled by default on Cortex-M4/M7/M33/M55.");

                        AuthorBranches.If(archMenu, () => fpuEnable.Value, () =>
                        {
                            archMenu.Choice<FpuType>("ICS_ARCH_FPU_TYPE", choice =>
                            {
                                choice.Prompt("FPU Type");
                                choice.Default(FpuType.FpV5D16, () => cpu.Is(CpuCore.CortexM7));
                                choice.Default(FpuType.FpV5SpD16, () => cpu.Is(CpuCore.CortexM33) || cpu.Is(CpuCore.CortexM55));
                                choice.Default(FpuType.FpV4SpD16);
                                choice.Option(FpuType.FpV4SpD16, "ICS_FPU_FPV4_SP_D16", "fpv4-sp-d16");
                                choice.Option(FpuType.FpV5SpD16, "ICS_FPU_FPV5_SP_D16", "fpv5-sp-d16");
                                choice.Option(FpuType.FpV5D16, "ICS_FPU_FPV5_D16", "fpv5-d16");
                                choice.Help("Hardware FPU architecture passed via -mfpu=...");
                            });

                            archMenu.Choice<FloatAbi>("ICS_ARCH_FLOAT_ABI", choice =>
                            {
                                choice.Prompt("Float ABI");
                                choice.Default(FloatAbi.Hard);
                                choice.Option(FloatAbi.Hard, "ICS_FLOAT_ABI_HARD", "hard");
                                choice.Option(FloatAbi.SoftFp, "ICS_FLOAT_ABI_SOFTFP", "softfp");
                                choice.Help("Floating-point calling convention passed via -mfloat-abi=...");
                            });
                        });
                    });

                    AuthorBranches.If(archMenu, () => cpu.Is(CpuCore.Custom), () =>
                    {
                        archMenu.Config("ICS_ARCH_CUSTOM_FLAGS", "Custom CPU/FPU/ABI Flags", "-mcpu=cortex-m4 -mthumb")
                            .Help("Space- or semicolon-separated architecture flags passed directly to the compiler.");
                    });
                });
            });

            root.Menu("Compiler & Build Options", buildMenu =>
            {
                buildMenu.Choice<OptLevel>("ICS_OPT_LEVEL", choice =>
                {
                    choice.Prompt("Optimization Level");
                    choice.Default(OptLevel.Og);
                    choice.Option(OptLevel.Og, "ICS_OPT_OG", "-Og (Debug)");
                    choice.Option(OptLevel.O0, "ICS_OPT_O0", "-O0 (None)");
                    choice.Option(OptLevel.O2, "ICS_OPT_O2", "-O2 (Speed)");
                    choice.Option(OptLevel.O3, "ICS_OPT_O3", "-O3 (Aggressive)");
                    choice.Option(OptLevel.Os, "ICS_OPT_OS", "-Os (Size)");
                    choice.Help("GCC optimization flag for compiling static library object files.");
                });

                buildMenu.Config("ICS_DEBUG_SYMBOLS", "Generate Debug Symbols (-g)", true)
                    .Help("Emit DWARF debug information (-g).");

                buildMenu.Config("ICS_ABI_NO_SHORT_ENUMS", "Disable Short Enums (-fno-short-enums)", true)
                    .Help("Keep enum width ABI-compatible with ARM EABI and .NET NativeAOT (-fno-short-enums).");

                buildMenu.Config("ICS_UNWIND_TABLES", "Emit Unwind Tables & Frame Pointers", true)
                    .Help("Emit -funwind-tables, -fno-asynchronous-unwind-tables, -fno-omit-frame-pointer, and -fno-optimize-sibling-calls.");

                buildMenu.Config("ICS_SECTIONS_GC", "Enable Section GC & Embedded Codegen Flags", true)
                    .Help("Emit -ffunction-sections, -fdata-sections, -fno-common, -fno-stack-protector, and -fno-strict-aliasing.");

                buildMenu.Choice<CStandard>("ICS_C_STANDARD", choice =>
                {
                    choice.Prompt("C Language Standard");
                    choice.Default(CStandard.C11);
                    choice.Option(CStandard.C11, "ICS_C_STD_11", "C11 (11)");
                    choice.Option(CStandard.C17, "ICS_C_STD_17", "C17 (17)");
                    choice.Option(CStandard.C99, "ICS_C_STD_99", "C99 (99)");
                    choice.Help("Value assigned to ICS_CSCONFIG_C_STANDARD / CMAKE_C_STANDARD.");
                });

                buildMenu.Config("ICS_EXTRA_CFLAGS", "Extra Compiler Flags", "")
                    .Help("Additional space- or semicolon-separated compiler flags appended to ICS_CSCONFIG_COMPILE_OPTIONS.");

                buildMenu.Config("ICS_EXTRA_DEFINES", "Extra Preprocessor Defines", "")
                    .Help("Additional space- or semicolon-separated preprocessor definitions (e.g. MY_FLAG=1 USE_FAST_PATH).");
            });
        });
    }

    internal static IReadOnlyList<string> ComputeCpuFlags(
        ConvertedConfig model,
        RuntimeBoardManifest? boardManifest)
    {
        if (IsYes(model, "ICS_LIB_INHERIT_BOARD_ABI") && boardManifest != null)
            return boardManifest.CpuFlags;

        if (IsYes(model, "ICS_ARCH_CUSTOM"))
            return SplitTokens(ReadString(model, "ICS_ARCH_CUSTOM_FLAGS"));

        var flags = new List<string>(4);
        string? mcpu =
            IsYes(model, "ICS_ARCH_CORTEX_M0PLUS") ? "cortex-m0plus" :
            IsYes(model, "ICS_ARCH_CORTEX_M3") ? "cortex-m3" :
            IsYes(model, "ICS_ARCH_CORTEX_M4") ? "cortex-m4" :
            IsYes(model, "ICS_ARCH_CORTEX_M7") ? "cortex-m7" :
            IsYes(model, "ICS_ARCH_CORTEX_M23") ? "cortex-m23" :
            IsYes(model, "ICS_ARCH_CORTEX_M33") ? "cortex-m33" :
            IsYes(model, "ICS_ARCH_CORTEX_M55") ? "cortex-m55" :
            null;

        if (mcpu != null)
        {
            flags.Add("-mcpu=" + mcpu);
            flags.Add("-mthumb");
        }

        if (IsYes(model, "ICS_ARCH_FPU_ENABLE"))
        {
            string? fpu =
                IsYes(model, "ICS_FPU_FPV4_SP_D16") ? "fpv4-sp-d16" :
                IsYes(model, "ICS_FPU_FPV5_SP_D16") ? "fpv5-sp-d16" :
                IsYes(model, "ICS_FPU_FPV5_D16") ? "fpv5-d16" :
                null;
            if (fpu != null)
                flags.Add("-mfpu=" + fpu);

            string? floatAbi =
                IsYes(model, "ICS_FLOAT_ABI_HARD") ? "hard" :
                IsYes(model, "ICS_FLOAT_ABI_SOFTFP") ? "softfp" :
                null;
            if (floatAbi != null)
                flags.Add("-mfloat-abi=" + floatAbi);
        }

        return flags;
    }

    internal static IReadOnlyList<string> ComputeCompileOptions(
        ConvertedConfig model,
        IReadOnlyList<string> cpuFlags)
    {
        var options = new List<string>(cpuFlags.Count + 16);
        options.AddRange(cpuFlags);

        string optFlag =
            IsYes(model, "ICS_OPT_O0") ? "-O0" :
            IsYes(model, "ICS_OPT_O2") ? "-O2" :
            IsYes(model, "ICS_OPT_O3") ? "-O3" :
            IsYes(model, "ICS_OPT_OS") ? "-Os" :
            "-Og";
        options.Add(optFlag);

        if (IsYes(model, "ICS_DEBUG_SYMBOLS"))
            options.Add("-g");

        if (IsYes(model, "ICS_ABI_NO_SHORT_ENUMS"))
            options.Add("-fno-short-enums");

        if (IsYes(model, "ICS_UNWIND_TABLES"))
        {
            options.Add("-funwind-tables");
            options.Add("-fno-asynchronous-unwind-tables");
            options.Add("-fno-omit-frame-pointer");
            options.Add("-fno-optimize-sibling-calls");
        }

        if (IsYes(model, "ICS_SECTIONS_GC"))
        {
            options.Add("-ffunction-sections");
            options.Add("-fdata-sections");
            options.Add("-fno-common");
            options.Add("-fno-stack-protector");
            options.Add("-fno-strict-aliasing");
        }

        options.AddRange(SplitTokens(ReadString(model, "ICS_EXTRA_CFLAGS")));
        return options;
    }

    internal static IReadOnlyList<string> ComputeCompileDefinitions(
        ConvertedConfig model,
        RuntimeBoardManifest? boardManifest)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddDefine(string raw)
        {
            string normalized = raw.StartsWith("-D", StringComparison.Ordinal) && raw.Length > 2
                ? raw[2..]
                : raw;
            if (normalized.Length > 0 && seen.Add(normalized))
                result.Add(normalized);
        }

        if (IsYes(model, "ICS_LIB_INHERIT_BOARD_ABI") && boardManifest != null)
        {
            foreach (string def in boardManifest.Defines)
                AddDefine(def);
        }

        foreach (string def in SplitTokens(ReadString(model, "ICS_EXTRA_DEFINES")))
            AddDefine(def);

        return result;
    }

    internal static string ComputeCStandard(ConvertedConfig model) =>
        IsYes(model, "ICS_C_STD_17") ? "17" :
        IsYes(model, "ICS_C_STD_99") ? "99" :
        "11";

    internal static IReadOnlyList<string> SplitTokens(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        var tokens = new List<string>();
        var current = new StringBuilder();
        char quote = '\0';

        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < raw.Length && (raw[i + 1] == quote || raw[i + 1] == '\\'))
                {
                    current.Append(raw[++i]);
                }
                else if (c == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(c);
                }
                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
                continue;
            }

            if (char.IsWhiteSpace(c) || c == ';')
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }

            current.Append(c);
        }

        if (current.Length > 0)
            tokens.Add(current.ToString());

        return tokens;
    }

    private static bool IsYes(ConvertedConfig model, string symbol) =>
        model.TryGetSymbolState(symbol, out string value, out bool emitted, out _) &&
        emitted &&
        string.Equals(value, "y", StringComparison.Ordinal);

    private static string ReadString(ConvertedConfig model, string symbol) =>
        model.TryGetSymbolState(symbol, out string value, out bool emitted, out _) && emitted
            ? value
            : "";
}
