using System.Diagnostics;
using System.Text.Json;
using CSConfig.Hosting;
using CSConfig.NativeLib;
using Xunit;

namespace CSConfig.NativeLib.Tests;

public sealed class NativeLibHostTests
{
    private static string ResolveNativeLibDll()
    {
        string path = typeof(NativeLibHostAdapter).Assembly.Location;
        Assert.True(File.Exists(path), $"Expected CSConfig.NativeLib.dll at '{path}'.");
        return path;
    }

    private static string ResolveCliDll()
    {
        string baseDir = AppContext.BaseDirectory;
        string direct = Path.Combine(baseDir, "CSConfig.Cli.dll");
        if (File.Exists(direct) && File.Exists(Path.Combine(baseDir, "CSConfig.Cli.runtimeconfig.json")))
            return direct;

        for (var dir = new DirectoryInfo(baseDir); dir != null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "Cli", "CSConfig.Cli.csproj")))
                continue;
            foreach (string cfg in new[] { "Debug", "Release" })
            {
                string candidate = Path.Combine(dir.FullName, "Cli", "bin", cfg, "net10.0", "CSConfig.Cli.dll");
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        throw new FileNotFoundException("Cannot locate CSConfig.Cli.dll.");
    }

    private static (int ExitCode, string StdOut, string StdErr) RunCli(params string[] args)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add(ResolveCliDll());
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet process.");
        string stdOut = proc.StandardOutput.ReadToEnd();
        string stdErr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdOut, stdErr);
    }

    [Fact]
    public void HostPluginLoader_DiscoversNativeLibAdapter_AndExposesExpectedMetadata()
    {
        var adapter = HostPluginLoader.LoadFromAssemblyPath(ResolveNativeLibDll());
        Assert.Equal("nativelib", adapter.Metadata.Id);
        Assert.Equal("ICS C Static Library", adapter.Metadata.DisplayName);
        Assert.Equal("CSConfig / C Static Library", adapter.Metadata.BannerTitle);
        Assert.Equal("default.csconfig", adapter.Metadata.DefaultUserConfigFileName);
        Assert.Equal("ics_lib_config.h", adapter.Metadata.DefaultHeaderFileName);
        Assert.Equal(".config", adapter.Metadata.DefaultResolvedConfigName);
        Assert.Null(adapter.Hardware.LoadFromWorkspace(null!));
    }

    [Fact]
    public void BareMetal_ConfigureAndSyncBuild_EmitsM4FpuO2HeaderConfigAndCmake()
    {
        var tempDir = Directory.CreateTempSubdirectory("csconfig-nativelib-baremetal-");
        try
        {
            string projectDir = Path.Combine(tempDir.FullName, "MyNativeMath");
            string wsDir = Path.Combine(tempDir.FullName, "build");
            Directory.CreateDirectory(projectDir);

            string defaultConfig = Path.Combine(projectDir, "default.csconfig");
            string inputsPath = Path.Combine(tempDir.FullName, "csconfig-inputs.json");
            File.WriteAllText(inputsPath, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                hostKind = "nativelib",
                project = new
                {
                    name = "MyNativeMath",
                    projectFile = Path.Combine(projectDir, "CMakeLists.txt"),
                    projectDir,
                    defaultConfig,
                    boardSupportPackage = ""
                },
                modules = Array.Empty<object>()
            }));

            string hostDll = ResolveNativeLibDll();

            // 1. configure-selected creates workspace and default.csconfig
            var cfg = RunCli("--host", hostDll, "configure-selected", "--workspace", wsDir, "--inputs", inputsPath);
            Assert.True(cfg.ExitCode == 0, $"configure-selected failed:\nSTDOUT:\n{cfg.StdOut}\nSTDERR:\n{cfg.StdErr}");
            Assert.True(File.Exists(defaultConfig), "default.csconfig should be created if missing.");
            Assert.True(File.Exists(Path.Combine(wsDir, "csconfig-workspace.json")));

            // 2. Apply user edits (-O2, extra cflag, extra defines) via save-user
            string editsPath = Path.Combine(tempDir.FullName, "edits.json");
            File.WriteAllText(editsPath, """
                {
                  "ICS_OPT_O2": true,
                  "ICS_EXTRA_CFLAGS": "-Wall -Wextra",
                  "ICS_EXTRA_DEFINES": "MATH_FAST=1;-DMATH_SIMD"
                }
                """);
            var save = RunCli("--host", hostDll, "save-user", "--workspace", wsDir, "--output", defaultConfig, "--edits", editsPath);
            Assert.True(save.ExitCode == 0, $"save-user failed:\nSTDOUT:\n{save.StdOut}\nSTDERR:\n{save.StdErr}");

            // 3. sync-build emits include/ics_lib_config.h, .config, csconfig.cmake, and stamp
            string stampPath = Path.Combine(wsDir, "csconfig.stamp");
            var sync = RunCli("--host", hostDll, "sync-build", "--workspace", wsDir, "--stamp", stampPath);
            Assert.True(sync.ExitCode == 0, $"sync-build failed:\nSTDOUT:\n{sync.StdOut}\nSTDERR:\n{sync.StdErr}");

            string headerPath = Path.Combine(wsDir, "include", "ics_lib_config.h");
            string dotConfigPath = Path.Combine(wsDir, ".config");
            string cmakePath = Path.Combine(wsDir, "csconfig.cmake");
            string nuttxCompatPath = Path.Combine(wsDir, "include", "nuttx", "config.h");

            Assert.True(File.Exists(headerPath));
            Assert.True(File.Exists(dotConfigPath));
            Assert.True(File.Exists(cmakePath));
            Assert.True(File.Exists(stampPath));
            Assert.False(File.Exists(nuttxCompatPath), "nuttx/config.h must not be emitted when no kernel module is referenced.");
            Assert.False(File.Exists(IcsElfMetadata.GetStagingFilePath(wsDir)), "NativeLib static libraries must not emit elf-metadata.staging.json.");

            string header = File.ReadAllText(headerPath);
            Assert.Contains("#define CONFIG_ICS_ARCH_CORTEX_M4 1", header);
            Assert.Contains("#define CONFIG_ICS_ARCH_FPU_ENABLE 1", header);
            Assert.Contains("#define CONFIG_ICS_FPU_FPV4_SP_D16 1", header);
            Assert.Contains("#define CONFIG_ICS_FLOAT_ABI_HARD 1", header);
            Assert.Contains("#define CONFIG_ICS_OPT_O2 1", header);
            Assert.Contains("#define CONFIG_ICS_DEBUG_SYMBOLS 1", header);
            Assert.Contains("#define CONFIG_ICS_C_STD_11 1", header);
            Assert.DoesNotContain("ICS_LIB_INHERIT_BOARD_ABI", header);

            string dotConfig = File.ReadAllText(dotConfigPath);
            Assert.Contains("CONFIG_ICS_ARCH_CORTEX_M4=y", dotConfig);
            Assert.Contains("CONFIG_ICS_OPT_O2=y", dotConfig);
            Assert.DoesNotContain("ICS_LIB_INHERIT_BOARD_ABI", dotConfig);

            string cmake = File.ReadAllText(cmakePath);
            Assert.Contains("set(ICS_CSCONFIG_CPU_FLAGS \"-mcpu=cortex-m4\" \"-mthumb\" \"-mfpu=fpv4-sp-d16\" \"-mfloat-abi=hard\")", cmake);
            Assert.Contains("\"-O2\"", cmake);
            Assert.Contains("\"-g\"", cmake);
            Assert.Contains("\"-fno-short-enums\"", cmake);
            Assert.Contains("\"-funwind-tables\"", cmake);
            Assert.Contains("\"-fno-asynchronous-unwind-tables\"", cmake);
            Assert.Contains("\"-fno-omit-frame-pointer\"", cmake);
            Assert.Contains("\"-fno-optimize-sibling-calls\"", cmake);
            Assert.Contains("\"-ffunction-sections\"", cmake);
            Assert.Contains("\"-fdata-sections\"", cmake);
            Assert.Contains("\"-fno-common\"", cmake);
            Assert.Contains("\"-fno-stack-protector\"", cmake);
            Assert.Contains("\"-fno-strict-aliasing\"", cmake);
            Assert.Contains("\"-Wall\" \"-Wextra\"", cmake);
            Assert.Contains("set(ICS_CSCONFIG_COMPILE_DEFINITIONS \"MATH_FAST=1\" \"MATH_SIMD\")", cmake);
            Assert.Contains($"set(ICS_CSCONFIG_INCLUDE_DIRS \"{Path.Combine(wsDir, "include").Replace('\\', '/')}\")", cmake);
            Assert.Contains("set(ICS_CSCONFIG_C_STANDARD \"11\")", cmake);

            // 4. Idempotent sync-build keeps stamp identical; changing config updates stamp
            string firstStamp = File.ReadAllText(stampPath).Trim();
            var sync2 = RunCli("--host", hostDll, "sync-build", "--workspace", wsDir, "--stamp", stampPath);
            Assert.Equal(0, sync2.ExitCode);
            Assert.Equal(firstStamp, File.ReadAllText(stampPath).Trim());

            File.WriteAllText(editsPath, """{"ICS_OPT_OS": true, "ICS_C_STD_17": true}""");
            Assert.Equal(0, RunCli("--host", hostDll, "save-user", "--workspace", wsDir, "--output", defaultConfig, "--edits", editsPath).ExitCode);
            Assert.Equal(0, RunCli("--host", hostDll, "sync-build", "--workspace", wsDir, "--stamp", stampPath).ExitCode);
            Assert.NotEqual(firstStamp, File.ReadAllText(stampPath).Trim());

            string updatedCmake = File.ReadAllText(cmakePath);
            Assert.Contains("\"-Os\"", updatedCmake);
            Assert.Contains("set(ICS_CSCONFIG_C_STANDARD \"17\")", updatedCmake);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void BoardBound_WithModulesAndKernel_InheritsM7BoardFlagsAndMountsModuleCsConfig()
    {
        var tempDir = Directory.CreateTempSubdirectory("csconfig-nativelib-board-");
        try
        {
            string projectDir = Path.Combine(tempDir.FullName, "SensorLib");
            string wsDir = Path.Combine(tempDir.FullName, "build");
            string boardDir = Path.Combine(tempDir.FullName, "runtimes", "stm32h743-aot-base");
            string boardIncDir = Path.Combine(boardDir, "include");
            string halModRoot = Path.Combine(tempDir.FullName, "mods", "Acme.dsp");
            string halIncDir = Path.Combine(halModRoot, "include");
            string halCsConfig = Path.Combine(halModRoot, "CSConfig.cs");
            string kernelRoot = Path.Combine(tempDir.FullName, "mods", "NuttX.kernel");
            string kernelIncDir = Path.Combine(kernelRoot, "include");
            string kernelCsConfig = Path.Combine(kernelRoot, "CSConfig.cs");

            Directory.CreateDirectory(projectDir);
            Directory.CreateDirectory(boardIncDir);
            Directory.CreateDirectory(halIncDir);
            Directory.CreateDirectory(kernelIncDir);

            // Board manifest (Cortex-M7, unified module.icsmod format)
            File.WriteAllText(Path.Combine(boardDir, "module.icsmod"), """
                {
                  "id": "ICS.Board.stm32h743-aot-base",
                  "kind": "runtime-board",
                  "version": "1.0.0",
                  "displayName": "ICS stm32h743-aot-base",
                  "description": "Prebuilt NuttX + .NET 10 NativeAOT runtime board package for STM32H743XIH6.",
                  "runtimeBoard": {
                    "board": "stm32h743-aot-base",
                    "runtimeAbi": "net10-ics-1",
                    "arch": {
                      "targetArch": "arm",
                      "cpuFlags": [
                        "-mcpu=cortex-m7",
                        "-mthumb",
                        "-mfpu=fpv5-d16",
                        "-mfloat-abi=hard"
                      ],
                      "defines": [
                        "STM32H7",
                        "STM32H743xx"
                      ]
                    }
                  }
                }
                """);

            // Standalone referenced module CSConfig.cs
            File.WriteAllText(halCsConfig, """
                using CSConfig.Runtime;

                namespace Acme.Dsp.ConfigDescriptions;

                internal sealed class DspMenu : Menu
                {
                    public Config<bool> EnableFft { get; }
                    public Config<int> FftSize { get; }

                    internal DspMenu() : base("Acme DSP Library")
                    {
                        EnableFft = this.Config("ACME_DSP_FFT", "Enable FFT kernels", true);
                        FftSize = this.Config("ACME_DSP_FFT_SIZE", "Default FFT size", 256);
                    }
                }
                """);

            // Project-local CSConfig.cs
            File.WriteAllText(Path.Combine(projectDir, "CSConfig.cs"), """
                using CSConfig.Runtime;

                namespace SensorLib.ConfigDescriptions;

                internal sealed class SensorLibMenu : Menu
                {
                    public Config<int> SampleRateHz { get; }

                    internal SensorLibMenu() : base("SensorLib Options")
                    {
                        SampleRateHz = this.Config("SENSORLIB_SAMPLE_RATE_HZ", "Sample Rate (Hz)", 1000);
                    }
                }
                """);

            // Kernel CSConfig.cs that would fail standalone if mounted (intentionally references unmounted NuttX symbols)
            File.WriteAllText(kernelCsConfig, """
                using CSConfig.Runtime;
                namespace NuttX.Kernel.BrokenStandalone;
                internal sealed class KernelRoot : Menu
                {
                    internal KernelRoot()
                    {
                        if (Symbols.NonExistentKernelOnlySymbol.Value)
                            this.Config("KERNEL_ONLY_OPT", "Kernel Only", true);
                    }
                }
                """);

            string defaultConfig = Path.Combine(projectDir, "default.csconfig");
            string inputsPath = Path.Combine(tempDir.FullName, "csconfig-inputs.json");
            File.WriteAllText(inputsPath, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                hostKind = "nativelib",
                project = new
                {
                    name = "SensorLib",
                    projectFile = Path.Combine(projectDir, "CMakeLists.txt"),
                    projectDir,
                    defaultConfig,
                    boardSupportPackage = boardDir
                },
                modules = new object[]
                {
                    new
                    {
                        id = "Acme.dsp",
                        kind = "service",
                        version = "1.0.0",
                        root = halModRoot,
                        nativeDir = halModRoot,
                        includeDir = halIncDir,
                        csconfig = halCsConfig
                    },
                    new
                    {
                        id = "NuttX.kernel",
                        kind = "kernel",
                        version = "12.0.0",
                        root = kernelRoot,
                        nativeDir = kernelRoot,
                        includeDir = kernelIncDir,
                        csconfig = kernelCsConfig
                    }
                }
            }));

            string hostDll = ResolveNativeLibDll();

            var cfg = RunCli("--host", hostDll, "configure-selected", "--workspace", wsDir, "--inputs", inputsPath);
            Assert.True(cfg.ExitCode == 0, $"configure-selected failed:\nSTDOUT:\n{cfg.StdOut}\nSTDERR:\n{cfg.StdErr}");

            string stampPath = Path.Combine(wsDir, "csconfig.stamp");
            var sync = RunCli("--host", hostDll, "sync-build", "--workspace", wsDir, "--stamp", stampPath);
            Assert.True(sync.ExitCode == 0, $"sync-build failed:\nSTDOUT:\n{sync.StdOut}\nSTDERR:\n{sync.StdErr}");

            // Verify default.csconfig created for a board-bound project has empty values
            string defaultConfigText = File.ReadAllText(defaultConfig);
            using (var doc = JsonDocument.Parse(defaultConfigText))
            {
                Assert.True(doc.RootElement.TryGetProperty("values", out var valuesElem));
                Assert.Equal(JsonValueKind.Object, valuesElem.ValueKind);
                Assert.Empty(valuesElem.EnumerateObject());
            }

            // Verify board-bound workspace rejects edits to removed ICS_LIB_INHERIT_BOARD_ABI and omitted ICS_ARCH_* symbols
            string badAbiEdit = Path.Combine(tempDir.FullName, "bad-abi-edit.json");
            File.WriteAllText(badAbiEdit, """{"ICS_LIB_INHERIT_BOARD_ABI": false}""");
            var rejectToggle = RunCli("--host", hostDll, "save-user", "--workspace", wsDir, "--output", defaultConfig, "--edits", badAbiEdit);
            Assert.NotEqual(0, rejectToggle.ExitCode);

            string badArchEdit = Path.Combine(tempDir.FullName, "bad-arch-edit.json");
            File.WriteAllText(badArchEdit, """{"ICS_ARCH_CORTEX_M33": true}""");
            var rejectArch = RunCli("--host", hostDll, "save-user", "--workspace", wsDir, "--output", defaultConfig, "--edits", badArchEdit);
            Assert.NotEqual(0, rejectArch.ExitCode);

            // Verify header includes compiler, module, and project symbols, and NOT board-ABI toggle, arch, or kernel symbols
            string header = File.ReadAllText(Path.Combine(wsDir, "include", "ics_lib_config.h"));
            Assert.Contains("#define CONFIG_ICS_OPT_OG 1", header);
            Assert.Contains("#define CONFIG_ICS_C_STD_11 1", header);
            Assert.Contains("#define CONFIG_ACME_DSP_FFT 1", header);
            Assert.Contains("#define CONFIG_ACME_DSP_FFT_SIZE 256", header);
            Assert.Contains("#define CONFIG_SENSORLIB_SAMPLE_RATE_HZ 1000", header);
            Assert.DoesNotContain("ICS_LIB_INHERIT_BOARD_ABI", header);
            Assert.DoesNotContain("CONFIG_ICS_ARCH_", header);
            Assert.DoesNotContain("CONFIG_ICS_FPU_", header);
            Assert.DoesNotContain("CONFIG_ICS_FLOAT_ABI_", header);
            Assert.DoesNotContain("CONFIG_KERNEL_ONLY_OPT", header);

            string dotConfig = File.ReadAllText(Path.Combine(wsDir, ".config"));
            Assert.DoesNotContain("ICS_LIB_INHERIT_BOARD_ABI", dotConfig);
            Assert.DoesNotContain("CONFIG_ICS_ARCH_", dotConfig);

            // Verify NuttX compatibility header was emitted
            string nuttxCompatPath = Path.Combine(wsDir, "include", "nuttx", "config.h");
            Assert.True(File.Exists(nuttxCompatPath));
            Assert.Equal("#pragma once\n#include <ics_lib_config.h>\n", File.ReadAllText(nuttxCompatPath));

            // Verify csconfig.cmake unconditionally emits M7 board flags, defines, compiler defaults, and all include dirs
            string cmake = File.ReadAllText(Path.Combine(wsDir, "csconfig.cmake"));
            Assert.Contains("set(ICS_CSCONFIG_CPU_FLAGS \"-mcpu=cortex-m7\" \"-mthumb\" \"-mfpu=fpv5-d16\" \"-mfloat-abi=hard\")", cmake);
            Assert.Contains("set(ICS_CSCONFIG_COMPILE_OPTIONS \"-mcpu=cortex-m7\" \"-mthumb\" \"-mfpu=fpv5-d16\" \"-mfloat-abi=hard\" \"-Og\"", cmake);
            Assert.Contains("set(ICS_CSCONFIG_COMPILE_DEFINITIONS \"STM32H7\" \"STM32H743xx\")", cmake);
            Assert.Contains("set(ICS_CSCONFIG_C_STANDARD \"11\")", cmake);
            Assert.Contains(Path.Combine(wsDir, "include").Replace('\\', '/'), cmake);
            Assert.Contains(boardIncDir.Replace('\\', '/'), cmake);
            Assert.Contains(halIncDir.Replace('\\', '/'), cmake);
            Assert.Contains(kernelIncDir.Replace('\\', '/'), cmake);

            // Verify compiler/C-standard/extra-define/module edits merge cleanly alongside board cpuFlags & defines
            string editsPath = Path.Combine(tempDir.FullName, "compiler-edits.json");
            File.WriteAllText(editsPath, """
                {
                  "ICS_OPT_O2": true,
                  "ICS_C_STD_17": true,
                  "ICS_EXTRA_DEFINES": "SENSOR_FAST=1;-DSTM32H7",
                  "ACME_DSP_FFT_SIZE": 512
                }
                """);
            Assert.Equal(0, RunCli("--host", hostDll, "save-user", "--workspace", wsDir, "--output", defaultConfig, "--edits", editsPath).ExitCode);
            Assert.Equal(0, RunCli("--host", hostDll, "sync-build", "--workspace", wsDir, "--stamp", stampPath).ExitCode);

            string updatedCmake = File.ReadAllText(Path.Combine(wsDir, "csconfig.cmake"));
            Assert.Contains("set(ICS_CSCONFIG_CPU_FLAGS \"-mcpu=cortex-m7\" \"-mthumb\" \"-mfpu=fpv5-d16\" \"-mfloat-abi=hard\")", updatedCmake);
            Assert.Contains("set(ICS_CSCONFIG_COMPILE_OPTIONS \"-mcpu=cortex-m7\" \"-mthumb\" \"-mfpu=fpv5-d16\" \"-mfloat-abi=hard\" \"-O2\"", updatedCmake);
            Assert.Contains("set(ICS_CSCONFIG_COMPILE_DEFINITIONS \"STM32H7\" \"STM32H743xx\" \"SENSOR_FAST=1\")", updatedCmake);
            Assert.Contains("set(ICS_CSCONFIG_C_STANDARD \"17\")", updatedCmake);

            string updatedHeader = File.ReadAllText(Path.Combine(wsDir, "include", "ics_lib_config.h"));
            Assert.Contains("#define CONFIG_ACME_DSP_FFT_SIZE 512", updatedHeader);
            Assert.Contains("#define CONFIG_ICS_OPT_O2 1", updatedHeader);
            Assert.Contains("#define CONFIG_ICS_C_STD_17 1", updatedHeader);
            Assert.DoesNotContain("ICS_LIB_INHERIT_BOARD_ABI", updatedHeader);
            Assert.DoesNotContain("CONFIG_ICS_ARCH_", updatedHeader);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void BoardBound_Catalog_OmitsTargetArchMenuAndBoardAbiToggle()
    {
        var tempDir = Directory.CreateTempSubdirectory("csconfig-nativelib-board-menu-");
        try
        {
            string projectDir = Path.Combine(tempDir.FullName, "BoardOnlyLib");
            string wsDir = Path.Combine(tempDir.FullName, "build");
            string boardDir = Path.Combine(tempDir.FullName, "runtimes", "stm32h743-aot-base");
            Directory.CreateDirectory(projectDir);
            Directory.CreateDirectory(boardDir);

            File.WriteAllText(Path.Combine(boardDir, "module.icsmod"), """
                {
                  "id": "ICS.Board.stm32h743-aot-base",
                  "kind": "runtime-board",
                  "version": "1.0.0",
                  "displayName": "ICS stm32h743-aot-base",
                  "description": "Prebuilt NuttX + .NET 10 NativeAOT runtime board package for STM32H743XIH6.",
                  "runtimeBoard": {
                    "board": "stm32h743-aot-base",
                    "runtimeAbi": "net10-ics-1",
                    "arch": {
                      "targetArch": "arm",
                      "cpuFlags": ["-mcpu=cortex-m7", "-mthumb", "-mfpu=fpv5-d16", "-mfloat-abi=hard"],
                      "defines": ["STM32H7", "STM32H743xx"]
                    }
                  }
                }
                """);

            string defaultConfig = Path.Combine(projectDir, "default.csconfig");
            File.WriteAllText(defaultConfig, """
                {
                  "kind": "product",
                  "values": {}
                }
                """);

            string inputsPath = Path.Combine(tempDir.FullName, "csconfig-inputs.json");
            File.WriteAllText(inputsPath, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                hostKind = "nativelib",
                project = new
                {
                    name = "BoardOnlyLib",
                    projectDir,
                    defaultConfig,
                    boardSupportPackage = boardDir
                },
                modules = Array.Empty<object>()
            }));

            var workspace = NativeLibWorkspace.ConfigureSelected(wsDir, inputsPath);
            var model = workspace.LoadModel(out var loadWarnings);
            Assert.Empty(loadWarnings);

            Assert.DoesNotContain(model.Roots, node => node.Prompt == "Target Architecture & ABI");
            Assert.Contains(model.Roots, node => node.Prompt == "Compiler & Build Options");
            Assert.False(model.TryGetSymbolState("ICS_LIB_INHERIT_BOARD_ABI", out _, out _, out _));
            Assert.False(model.TryGetSymbolState("ICS_ARCH_CPU", out _, out _, out _));
            Assert.False(model.TryGetSymbolState("ICS_ARCH_CORTEX_M4", out _, out _, out _));
            Assert.False(model.TryGetSymbolState("ICS_ARCH_FPU_ENABLE", out _, out _, out _));
            Assert.False(model.TryGetSymbolState("ICS_ARCH_CUSTOM", out _, out _, out _));
            Assert.True(model.TryGetSymbolState("ICS_OPT_OG", out string optVal, out bool optEmitted, out _));
            Assert.True(optEmitted);
            Assert.Equal("y", optVal);

            NativeLibConfigExporter.Instance.Export(model, new ConfigExportOptions(
                HeaderPath: workspace.HeaderFile,
                ResolvedConfigPath: workspace.ResolvedConfigFile));

            string cmake = File.ReadAllText(Path.Combine(wsDir, "csconfig.cmake"));
            Assert.Contains("set(ICS_CSCONFIG_CPU_FLAGS \"-mcpu=cortex-m7\" \"-mthumb\" \"-mfpu=fpv5-d16\" \"-mfloat-abi=hard\")", cmake);
            Assert.Contains("set(ICS_CSCONFIG_COMPILE_DEFINITIONS \"STM32H7\" \"STM32H743xx\")", cmake);
            Assert.Contains("set(ICS_CSCONFIG_C_STANDARD \"11\")", cmake);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void CustomCpuFlags_AndNonStandaloneModuleFallback_WorkCleanly()
    {
        var tempDir = Directory.CreateTempSubdirectory("csconfig-nativelib-custom-");
        try
        {
            string projectDir = Path.Combine(tempDir.FullName, "CustomLib");
            string wsDir = Path.Combine(tempDir.FullName, "build");
            string coupledModRoot = Path.Combine(tempDir.FullName, "mods", "LVGL.lvgl");
            string coupledIncDir = Path.Combine(coupledModRoot, "include");
            string coupledCsConfig = Path.Combine(coupledModRoot, "CSConfig.cs");

            Directory.CreateDirectory(projectDir);
            Directory.CreateDirectory(coupledIncDir);

            // Simulate a NuttX-coupled non-kernel module referencing undeclared kernel Symbols.*
            File.WriteAllText(coupledCsConfig, """
                using CSConfig.Runtime;
                namespace Lvgl.CoupledTest;
                internal sealed class CoupledMenu : Menu
                {
                    internal CoupledMenu()
                    {
                        if (Symbols.TypedDriverFramework.Value)
                            this.Config("COUPLED_OPT", "Coupled Option", false);
                    }
                }
                """);

            string defaultConfig = Path.Combine(projectDir, "default.csconfig");
            string inputsPath = Path.Combine(tempDir.FullName, "csconfig-inputs.json");
            File.WriteAllText(inputsPath, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                hostKind = "nativelib",
                project = new
                {
                    name = "CustomLib",
                    projectDir,
                    defaultConfig
                },
                modules = new object[]
                {
                    new
                    {
                        id = "LVGL.lvgl",
                        kind = "service",
                        version = "9.6.1",
                        root = coupledModRoot,
                        includeDir = coupledIncDir,
                        csconfig = coupledCsConfig
                    }
                }
            }));

            string hostDll = ResolveNativeLibDll();

            var cfg = RunCli("--host", hostDll, "configure-selected", "--workspace", wsDir, "--inputs", inputsPath);
            Assert.True(cfg.ExitCode == 0, $"configure-selected failed:\nSTDOUT:\n{cfg.StdOut}\nSTDERR:\n{cfg.StdErr}");
            Assert.Contains("Skipping CSConfig.cs for module 'LVGL.lvgl'", cfg.StdErr);

            // Switch to ICS_ARCH_CUSTOM with custom flags
            string editsPath = Path.Combine(tempDir.FullName, "custom-edits.json");
            File.WriteAllText(editsPath, """
                {
                  "ICS_ARCH_CUSTOM": true,
                  "ICS_ARCH_CUSTOM_FLAGS": "-march=rv32imac -mabi=ilp32",
                  "ICS_C_STD_99": true,
                  "ICS_DEBUG_SYMBOLS": false,
                  "ICS_UNWIND_TABLES": false,
                  "ICS_SECTIONS_GC": false
                }
                """);
            Assert.Equal(0, RunCli("--host", hostDll, "save-user", "--workspace", wsDir, "--output", defaultConfig, "--edits", editsPath).ExitCode);

            string stampPath = Path.Combine(wsDir, "csconfig.stamp");
            var sync = RunCli("--host", hostDll, "sync-build", "--workspace", wsDir, "--stamp", stampPath);
            Assert.True(sync.ExitCode == 0, $"sync-build failed:\nSTDOUT:\n{sync.StdOut}\nSTDERR:\n{sync.StdErr}");

            string cmake = File.ReadAllText(Path.Combine(wsDir, "csconfig.cmake"));
            Assert.Contains("set(ICS_CSCONFIG_CPU_FLAGS \"-march=rv32imac\" \"-mabi=ilp32\")", cmake);
            Assert.Contains("set(ICS_CSCONFIG_COMPILE_OPTIONS \"-march=rv32imac\" \"-mabi=ilp32\" \"-Og\" \"-fno-short-enums\")", cmake);
            Assert.Contains(coupledIncDir.Replace('\\', '/'), cmake);
            Assert.Contains("set(ICS_CSCONFIG_C_STANDARD \"99\")", cmake);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void BareMetal_NoFpuCores_DefaultFpuDisabled()
    {
        var tempDir = Directory.CreateTempSubdirectory("csconfig-nativelib-m0plus-");
        try
        {
            string projectDir = Path.Combine(tempDir.FullName, "TinyLib");
            string wsDir = Path.Combine(tempDir.FullName, "build");
            Directory.CreateDirectory(projectDir);

            string defaultConfig = Path.Combine(projectDir, "default.csconfig");
            string inputsPath = Path.Combine(tempDir.FullName, "csconfig-inputs.json");
            File.WriteAllText(inputsPath, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                hostKind = "nativelib",
                project = new
                {
                    name = "TinyLib",
                    projectDir,
                    defaultConfig
                }
            }));

            string hostDll = ResolveNativeLibDll();
            Assert.Equal(0, RunCli("--host", hostDll, "configure-selected", "--workspace", wsDir, "--inputs", inputsPath).ExitCode);

            string editsPath = Path.Combine(tempDir.FullName, "m0-edits.json");
            File.WriteAllText(editsPath, """{"ICS_ARCH_CORTEX_M0PLUS": true}""");
            Assert.Equal(0, RunCli("--host", hostDll, "save-user", "--workspace", wsDir, "--output", defaultConfig, "--edits", editsPath).ExitCode);

            string stampPath = Path.Combine(wsDir, "csconfig.stamp");
            Assert.Equal(0, RunCli("--host", hostDll, "sync-build", "--workspace", wsDir, "--stamp", stampPath).ExitCode);

            string cmake = File.ReadAllText(Path.Combine(wsDir, "csconfig.cmake"));
            Assert.Contains("set(ICS_CSCONFIG_CPU_FLAGS \"-mcpu=cortex-m0plus\" \"-mthumb\")", cmake);
            Assert.DoesNotContain("-mfpu=", cmake);
            Assert.DoesNotContain("-mfloat-abi=", cmake);

            // Verify bare-metal workspace exposes Target Architecture & ABI (ICS_ARCH_*) cleanly without ICS_LIB_INHERIT_BOARD_ABI
            var workspace = NativeLibWorkspace.Open(wsDir);
            var loadedModel = workspace.LoadModel(out var loadWarnings);
            Assert.Empty(loadWarnings);
            Assert.Contains(loadedModel.Roots, node => node.Prompt == "Target Architecture & ABI");
            Assert.Contains(loadedModel.Roots, node => node.Prompt == "Compiler & Build Options");
            Assert.True(loadedModel.TryGetSymbolState("ICS_ARCH_CORTEX_M0PLUS", out string m0Val, out bool m0Emitted, out _));
            Assert.True(m0Emitted);
            Assert.Equal("y", m0Val);
            Assert.False(loadedModel.TryGetSymbolState("ICS_LIB_INHERIT_BOARD_ABI", out _, out _, out _));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void CliCommands_ExportHeader_SaveBaseline_ExportStandalone_AndHostById_Work()
    {
        var tempDir = Directory.CreateTempSubdirectory("csconfig-nativelib-cmds-");
        try
        {
            string projectDir = Path.Combine(tempDir.FullName, "CmdLib");
            string wsDir = Path.Combine(tempDir.FullName, "build");
            Directory.CreateDirectory(projectDir);

            string inputsPath = Path.Combine(tempDir.FullName, "csconfig-inputs.json");
            File.WriteAllText(inputsPath, JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                hostKind = "nativelib",
                project = new { name = "CmdLib", projectDir }
            }));

            // Host selector by ID ("nativelib") works when plugin DLL is in CLI base directory
            var cfg = RunCli("--host", "nativelib", "configure-selected", "--workspace", wsDir, "--inputs", inputsPath);
            Assert.True(cfg.ExitCode == 0, $"configure-selected by id failed:\n{cfg.StdErr}");

            var exp = RunCli("--host", "nativelib", "export-header", "--workspace", wsDir);
            Assert.True(exp.ExitCode == 0, $"export-header failed:\n{exp.StdErr}");
            Assert.True(File.Exists(Path.Combine(wsDir, "include", "ics_lib_config.h")));
            Assert.True(File.Exists(Path.Combine(wsDir, ".config")));
            Assert.True(File.Exists(Path.Combine(wsDir, "csconfig.cmake")));

            string baselinePath = Path.Combine(tempDir.FullName, "saved-baseline.csconfig");
            string editsPath = Path.Combine(tempDir.FullName, "edits.json");
            File.WriteAllText(editsPath, """{"ICS_OPT_O3": true}""");
            var saveBase = RunCli("--host", "nativelib", "save-baseline", "--workspace", wsDir, "--output", baselinePath, "--edits", editsPath);
            Assert.True(saveBase.ExitCode == 0, $"save-baseline failed:\n{saveBase.StdErr}");
            Assert.True(File.Exists(baselinePath));

            string standaloneHeader = Path.Combine(tempDir.FullName, "standalone.h");
            var standalone = RunCli("--host", "nativelib", "export-standalone", "--output", standaloneHeader, "--baseline", baselinePath);
            Assert.True(standalone.ExitCode == 0, $"export-standalone failed:\n{standalone.StdErr}");
            Assert.Contains("#define CONFIG_ICS_OPT_O3 1", File.ReadAllText(standaloneHeader));
            Assert.False(File.Exists(Path.Combine(tempDir.FullName, "csconfig.cmake")), "export-standalone should not emit csconfig.cmake.");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void RuntimeBoardManifest_RejectsNonRuntimeBoardAndLegacySchemas_AndSupportsCaseInsensitiveKindAndIdFallback()
    {
        var tempDir = Directory.CreateTempSubdirectory("csconfig-nativelib-manifest-neg-");
        try
        {
            string projectDir = Path.Combine(tempDir.FullName, "NegLib");
            Directory.CreateDirectory(projectDir);
            string defaultConfig = Path.Combine(projectDir, "default.csconfig");

            string WriteInputs(string name, string boardDir)
            {
                string inputsPath = Path.Combine(tempDir.FullName, $"inputs-{name}.json");
                File.WriteAllText(inputsPath, JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    hostKind = "nativelib",
                    project = new
                    {
                        name = "NegLib",
                        projectDir,
                        defaultConfig,
                        boardSupportPackage = boardDir
                    },
                    modules = Array.Empty<object>()
                }));
                return inputsPath;
            }

            // 1. Non-runtime-board module.icsmod (e.g. kind: "service") must be rejected cleanly
            string serviceDir = Path.Combine(tempDir.FullName, "service-mod");
            Directory.CreateDirectory(serviceDir);
            File.WriteAllText(Path.Combine(serviceDir, "module.icsmod"), """
                {
                  "id": "Acme.Dsp",
                  "kind": "service",
                  "version": "1.0.0",
                  "displayName": "Acme DSP"
                }
                """);
            string serviceInputs = WriteInputs("service", serviceDir);
            var serviceEx = Assert.Throws<InvalidDataException>(() =>
                NativeLibWorkspace.ConfigureSelected(Path.Combine(tempDir.FullName, "ws-service"), serviceInputs));
            Assert.Contains("runtime-board", serviceEx.Message);

            var cliRes = RunCli("--host", ResolveNativeLibDll(), "configure-selected",
                "--workspace", Path.Combine(tempDir.FullName, "ws-service-cli"),
                "--inputs", serviceInputs);
            Assert.NotEqual(0, cliRes.ExitCode);
            Assert.Contains("runtime-board", cliRes.StdErr);

            // 2. module.icsmod with kind: "runtime-board" but missing runtimeBoard payload (flat legacy fields) must be rejected
            string flatDir = Path.Combine(tempDir.FullName, "flat-mod");
            Directory.CreateDirectory(flatDir);
            File.WriteAllText(Path.Combine(flatDir, "module.icsmod"), """
                {
                  "id": "ICS.Board.legacy-flat",
                  "kind": "runtime-board",
                  "version": "1.0.0",
                  "board": "legacy-flat",
                  "arch": {
                    "cpuFlags": ["-mcpu=cortex-m7", "-mthumb"],
                    "defines": ["STM32H7"]
                  }
                }
                """);
            var flatEx = Assert.Throws<InvalidDataException>(() =>
                NativeLibWorkspace.ConfigureSelected(Path.Combine(tempDir.FullName, "ws-flat"), WriteInputs("flat", flatDir)));
            Assert.Contains("runtimeBoard", flatEx.Message);

            // 3. Legacy runtime-board.icsboard without module.icsmod is ignored (Delete First: no fallback)
            string legacyDir = Path.Combine(tempDir.FullName, "legacy-icsboard");
            Directory.CreateDirectory(legacyDir);
            File.WriteAllText(Path.Combine(legacyDir, "runtime-board.icsboard"), """
                {
                  "schemaVersion": 1,
                  "id": "ICS.legacy.Runtime",
                  "board": "legacy-board",
                  "arch": {
                    "cpuFlags": ["-mcpu=cortex-m7", "-mthumb"],
                    "defines": ["STM32H7"]
                  }
                }
                """);
            var legacyWs = NativeLibWorkspace.ConfigureSelected(Path.Combine(tempDir.FullName, "ws-legacy"), WriteInputs("legacy", legacyDir));
            var legacyModel = legacyWs.LoadModel(out _);
            Assert.Equal("NegLib", legacyWs.Profile);
            Assert.Contains(legacyModel.Roots, node => node.Prompt == "Target Architecture & ABI");

            // 4. Case-insensitive kind ("RUNTIME-BOARD") and board fallback to top-level id work cleanly
            string thirdPartyDir = Path.Combine(tempDir.FullName, "third-party-board");
            Directory.CreateDirectory(thirdPartyDir);
            File.WriteAllText(Path.Combine(thirdPartyDir, "module.icsmod"), """
                {
                  "id": "Acme.Board.custom-m7",
                  "kind": "RUNTIME-BOARD",
                  "version": "2.0.0",
                  "displayName": "Acme Custom M7",
                  "runtimeBoard": {
                    "runtimeAbi": "net10-ics-1",
                    "arch": {
                      "cpuFlags": ["-mcpu=cortex-m7", "-mthumb", "-mfpu=fpv5-d16", "-mfloat-abi=hard"],
                      "defines": ["ACME_CUSTOM_M7"]
                    }
                  }
                }
                """);
            string thirdPartyWsDir = Path.Combine(tempDir.FullName, "ws-third-party");
            var thirdPartyWs = NativeLibWorkspace.ConfigureSelected(thirdPartyWsDir, WriteInputs("thirdparty", thirdPartyDir));
            Assert.Equal("NegLib (Acme.Board.custom-m7)", thirdPartyWs.Profile);
            var thirdPartyModel = thirdPartyWs.LoadModel(out var warnings);
            Assert.Empty(warnings);
            Assert.DoesNotContain(thirdPartyModel.Roots, node => node.Prompt == "Target Architecture & ABI");
            NativeLibConfigExporter.Instance.Export(thirdPartyModel, new ConfigExportOptions(
                HeaderPath: thirdPartyWs.HeaderFile,
                ResolvedConfigPath: thirdPartyWs.ResolvedConfigFile));
            string thirdPartyCmake = File.ReadAllText(Path.Combine(thirdPartyWsDir, "csconfig.cmake"));
            Assert.Contains("set(ICS_CSCONFIG_CPU_FLAGS \"-mcpu=cortex-m7\" \"-mthumb\" \"-mfpu=fpv5-d16\" \"-mfloat-abi=hard\")", thirdPartyCmake);
            Assert.Contains("set(ICS_CSCONFIG_COMPILE_DEFINITIONS \"ACME_CUSTOM_M7\")", thirdPartyCmake);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }
}
