using System.Security.Cryptography;

namespace CSConfig.Hardware;

public static class ClockHash
{
    public const int HashSize = 32;
    private const string DomainTag = "CSConfig.Hardware.ClockHash.v1";

    public static byte[] Compute(IPlatform mainPlatform)
    {
        ArgumentNullException.ThrowIfNull(mainPlatform);
        if (mainPlatform.Chip is null)
            throw new InvalidDataException("ClockHash:Chip OSCFG_TOPOLOGY: Platform Chip must not be null.");
        if (string.IsNullOrWhiteSpace(mainPlatform.Chip.Architecture))
            throw new InvalidDataException("ClockHash:Chip OSCFG_TOPOLOGY: Chip.Architecture must not be null or empty.");
        if (string.IsNullOrWhiteSpace(mainPlatform.Chip.Name))
            throw new InvalidDataException("ClockHash:Chip OSCFG_TOPOLOGY: Chip.Name must not be null or empty.");
        if (mainPlatform.Clock is null)
            throw new InvalidDataException("ClockHash:Clock OSCFG_TOPOLOGY: Platform Clock must not be null.");

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        CValueHasher.AppendStr(sha, DomainTag);
        CValueHasher.AppendStr(sha, mainPlatform.Chip.Architecture);
        CValueHasher.AppendStr(sha, mainPlatform.Chip.Name);
        CValueHasher.AppendU64(sha, mainPlatform.Clock.SystemClockHz);

        CValue? clockValue = mainPlatform.Clock.BuildFirmwareObject(
                mainPlatform.Devices ?? [],
                mainPlatform.Firmware?.AlsoSupport)?.Value
            ?? mainPlatform.Clock.Config;
        if (clockValue is null)
            throw new InvalidDataException("ClockHash:Clock OSCFG_CONFIG_MISSING: Clock configuration value must not be null.");
        CValueHasher.AppendCValue(sha, clockValue);

        return sha.GetHashAndReset();
    }
}
