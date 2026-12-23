using System.Text.Json;
using CSConfig.Hosting;
using Xunit;

namespace CSConfig.NativeLib.Tests;

public sealed class IcsElfMetadataTests
{
    private static IcsElfMetadata CreateSampleMetadata(
        string? board = "my-product-h723",
        IReadOnlyList<string>? modules = null,
        IcsElfDtbInfo? dtb = null) => new()
        {
            Version = IcsElfMetadata.CurrentVersion,
            Producer = "nuttx",
            Role = IcsElfMetadata.RoleApp,
            Board = board,
            Chip = new IcsElfChipInfo("STM32H723ZGT6", "stm32h7"),
            Modules = modules ?? ["ST.stm32h7", "Memory.w25qxx"],
            Target = new IcsElfTargetInfo("arm", "armv7e-m", "cortex-m7", IcsElfMetadata.FpuDouble, IcsElfMetadata.FloatAbiHard),
            Memory = new IcsElfMemoryInfo(
                Flash: new IcsElfMemoryRegion("0x08000000", "0x00100000"),
                Ram: new IcsElfMemoryRegion("0x24000000", "0x00050000")),
            Build = new IcsElfBuildInfo("Debug", "-Og", DebugInfo: true),
            Rtos = IcsElfMetadata.RtosNuttX,
            Dtb = dtb ?? new IcsElfDtbInfo("0x080E0000", "0x00010000")
        };

    [Fact]
    public void Serialize_MatchesExactBlueprintSchema_AndRoundTripsDeterministically()
    {
        var metadata = CreateSampleMetadata();
        string json = IcsElfMetadata.Serialize(metadata);
        string json2 = IcsElfMetadata.Serialize(metadata);
        Assert.Equal(json, json2);
        Assert.EndsWith("\n", json);
        Assert.DoesNotContain("\r\n", json);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // Exact top-level schema keys: single 'version' (no schemaVersion), no file paths.
        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.False(root.TryGetProperty("schemaVersion", out _));
        Assert.False(root.TryGetProperty("elf", out _));
        Assert.False(root.TryGetProperty("socModuleRoot", out _));
        Assert.Equal("nuttx", root.GetProperty("producer").GetString());
        Assert.Equal("app", root.GetProperty("role").GetString());
        Assert.Equal("my-product-h723", root.GetProperty("board").GetString());

        var chip = root.GetProperty("chip");
        Assert.Equal("STM32H723ZGT6", chip.GetProperty("part").GetString());
        Assert.Equal("stm32h7", chip.GetProperty("family").GetString());
        Assert.False(chip.TryGetProperty("vendorPart", out _));
        Assert.False(chip.TryGetProperty("socModuleRoot", out _));
        Assert.False(chip.TryGetProperty("targetName", out _));

        string[] modules = root.GetProperty("modules").EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Equal(["ST.stm32h7", "Memory.w25qxx"], modules);

        var target = root.GetProperty("target");
        Assert.Equal("arm", target.GetProperty("arch").GetString());
        Assert.Equal("armv7e-m", target.GetProperty("isa").GetString());
        Assert.Equal("cortex-m7", target.GetProperty("cpu").GetString());
        Assert.Equal("dp", target.GetProperty("fpu").GetString());
        Assert.Equal("hard", target.GetProperty("floatAbi").GetString());

        var memory = root.GetProperty("memory");
        Assert.Equal("0x08000000", memory.GetProperty("flash").GetProperty("base").GetString());
        Assert.Equal("0x00100000", memory.GetProperty("flash").GetProperty("size").GetString());
        Assert.Equal("0x24000000", memory.GetProperty("ram").GetProperty("base").GetString());
        Assert.Equal("0x00050000", memory.GetProperty("ram").GetProperty("size").GetString());

        var build = root.GetProperty("build");
        Assert.Equal("Debug", build.GetProperty("configuration").GetString());
        Assert.Equal("-Og", build.GetProperty("optimization").GetString());
        Assert.True(build.GetProperty("debugInfo").GetBoolean());

        Assert.Equal("nuttx", root.GetProperty("rtos").GetString());

        var dtb = root.GetProperty("dtb");
        Assert.Equal("0x080E0000", dtb.GetProperty("address").GetString());
        Assert.Equal("0x00010000", dtb.GetProperty("size").GetString());

        var roundTripped = IcsElfMetadata.Deserialize(json);
        Assert.Equal(IcsElfMetadata.Serialize(roundTripped), json);
    }

    [Fact]
    public void Serialize_OmitsOptionalBoardModulesAndDtb_WhenAbsentOrEmpty()
    {
        var metadata = new IcsElfMetadata
        {
            Producer = "baremetal",
            Board = "   ",
            Chip = new IcsElfChipInfo("STM32F407VGT6", "stm32f4"),
            Modules = [],
            Target = new IcsElfTargetInfo("arm", "armv7e-m", "cortex-m4", IcsElfMetadata.FpuSingle, IcsElfMetadata.FloatAbiHard),
            Memory = new IcsElfMemoryInfo(
                Flash: new IcsElfMemoryRegion("0x08000000", "0x00100000"),
                Ram: new IcsElfMemoryRegion("0x20000000", "0x00020000")),
            Build = new IcsElfBuildInfo("Release", "-Os", DebugInfo: true),
            Rtos = IcsElfMetadata.RtosNone,
            Dtb = null
        };

        string json = IcsElfMetadata.Serialize(metadata);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("app", root.GetProperty("role").GetString());
        Assert.False(root.TryGetProperty("board", out _));
        Assert.False(root.TryGetProperty("modules", out _));
        Assert.False(root.TryGetProperty("dtb", out _));
    }

    [Fact]
    public void Validate_RejectsFilePathsAndInvalidAbiCombinations()
    {
        var withAbsolutePath = CreateSampleMetadata(modules: ["D:/Project/modules/ST.stm32h7"]);
        Assert.Throws<InvalidDataException>(() => IcsElfMetadata.Serialize(withAbsolutePath));

        var withRelativePath = CreateSampleMetadata(modules: ["../ST.stm32h7"]);
        Assert.Throws<InvalidDataException>(() => IcsElfMetadata.Serialize(withRelativePath));

        var withColonInBoard = CreateSampleMetadata(board: "ics-stm32h723zg:nsh");
        Assert.Throws<InvalidDataException>(() => IcsElfMetadata.Serialize(withColonInBoard));

        var invalidFpuAbi = CreateSampleMetadata() with
        {
            Target = new IcsElfTargetInfo("arm", "armv7e-m", "cortex-m7", IcsElfMetadata.FpuNone, IcsElfMetadata.FloatAbiHard)
        };
        Assert.Throws<InvalidDataException>(() => IcsElfMetadata.Serialize(invalidFpuAbi));

        Assert.Equal("elf-metadata.staging.json", IcsElfMetadata.StagingFileName);
        Assert.DoesNotContain(".icself", IcsElfMetadata.StagingFileName, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_RejectsWhitespaceHexZeroSizeOverflowAndInvalidModuleIds()
    {
        var whitespaceHexFlash = CreateSampleMetadata() with
        {
            Memory = new IcsElfMemoryInfo(
                Flash: new IcsElfMemoryRegion("0x 1000", "0x00100000"),
                Ram: new IcsElfMemoryRegion("0x24000000", "0x00050000"))
        };
        Assert.Throws<InvalidDataException>(() => IcsElfMetadata.Serialize(whitespaceHexFlash));

        // Direct Validate() also rejects leading/trailing whitespace and signs on hex fields.
        var trailingWhitespaceHex = CreateSampleMetadata() with
        {
            Memory = new IcsElfMemoryInfo(
                Flash: new IcsElfMemoryRegion("0x08000000 ", "0x00100000"),
                Ram: null)
        };
        Assert.Throws<InvalidDataException>(() => trailingWhitespaceHex.Validate());

        var signedHex = CreateSampleMetadata() with
        {
            Dtb = new IcsElfDtbInfo("0x+080E0000", "0x00010000")
        };
        Assert.Throws<InvalidDataException>(() => IcsElfMetadata.Serialize(signedHex));

        // Zero size rejected on Flash, Ram, and Dtb.
        var zeroFlashSize = CreateSampleMetadata() with
        {
            Memory = new IcsElfMemoryInfo(
                Flash: new IcsElfMemoryRegion("0x08000000", "0x0"),
                Ram: new IcsElfMemoryRegion("0x24000000", "0x00050000"))
        };
        Assert.Throws<InvalidDataException>(() => IcsElfMetadata.Serialize(zeroFlashSize));

        var zeroRamSize = CreateSampleMetadata() with
        {
            Memory = new IcsElfMemoryInfo(
                Flash: new IcsElfMemoryRegion("0x08000000", "0x00100000"),
                Ram: new IcsElfMemoryRegion("0x24000000", "0x0"))
        };
        Assert.Throws<InvalidDataException>(() => IcsElfMetadata.Serialize(zeroRamSize));

        var zeroDtbSize = CreateSampleMetadata(dtb: new IcsElfDtbInfo("0x080E0000", "0x0"));
        Assert.Throws<InvalidDataException>(() => IcsElfMetadata.Serialize(zeroDtbSize));

        // u64 address-space overflow rejected on Flash, Ram, and Dtb; exact ulong.MaxValue end succeeds.
        var flashOverflow = CreateSampleMetadata() with
        {
            Memory = new IcsElfMemoryInfo(
                Flash: new IcsElfMemoryRegion("0xFFFFFFFFFFFFFFF0", "0x10"),
                Ram: new IcsElfMemoryRegion("0x24000000", "0x00050000"))
        };
        Assert.Throws<InvalidDataException>(() => IcsElfMetadata.Serialize(flashOverflow));

        var ramOverflow = CreateSampleMetadata() with
        {
            Memory = new IcsElfMemoryInfo(
                Flash: new IcsElfMemoryRegion("0x08000000", "0x00100000"),
                Ram: new IcsElfMemoryRegion("0xFFFFFFFFFFFFFFFF", "0x1"))
        };
        Assert.Throws<InvalidDataException>(() => IcsElfMetadata.Serialize(ramOverflow));

        var dtbOverflow = CreateSampleMetadata(dtb: new IcsElfDtbInfo("0xFFFFFFFFFFFFFF00", "0x100"));
        Assert.Throws<InvalidDataException>(() => IcsElfMetadata.Serialize(dtbOverflow));

        var maxValidRange = CreateSampleMetadata() with
        {
            Memory = new IcsElfMemoryInfo(
                Flash: new IcsElfMemoryRegion("0xFFFFFFFFFFFFFFEF", "0x10"),
                Ram: new IcsElfMemoryRegion("0x24000000", "0x00050000"))
        };
        maxValidRange.Validate();

        // Module IDs must match ^[A-Za-z][A-Za-z0-9_.-]*$ and reject "..".
        foreach (string badModuleId in new[] { "123mod", "foo bar", "ST..stm32h7", "_leading", "-leading", ".leading" })
        {
            var badMod = CreateSampleMetadata(modules: [badModuleId]);
            Assert.Throws<InvalidDataException>(() => IcsElfMetadata.Serialize(badMod));
        }
    }

    [Fact]
    public void NativeLibHostAdapter_DoesNotImplementIElfMetadataProvider()
    {
        IHostAdapter adapter = new NativeLibHostAdapter();
        Assert.False(adapter is IElfMetadataProvider);
    }
}
