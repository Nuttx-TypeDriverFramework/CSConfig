using System.Text.Json.Serialization;

namespace CSConfig.Runtime;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PackageIdentity(string Id, string Version)
{
    internal bool IsComplete => !string.IsNullOrWhiteSpace(Id) && !Id.Contains('.') && !string.IsNullOrWhiteSpace(Version);
    public override string ToString() => $"{Id}@{Version}";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BoardSelection(string Id, string Profile)
{
    public override string ToString() => $"{Id}:{Profile}";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ProjectIdentity(
    PackageIdentity Kernel,
    PackageIdentity Apps,
    SortedDictionary<string, string>? Packages,
    BoardSelection Board,
    string[]? Features = null)
{
    public static bool TrySplitCanonicalId(string? id, out string packageId, out string slug)
    {
        packageId = "";
        slug = "";
        if (string.IsNullOrWhiteSpace(id))
            return false;
        int dot = id.IndexOf('.');
        if (dot <= 0 || dot == id.Length - 1 || id.IndexOf('.', dot + 1) >= 0)
            return false;
        packageId = id[..dot];
        slug = id[(dot + 1)..];
        return !string.IsNullOrWhiteSpace(packageId) && !string.IsNullOrWhiteSpace(slug);
    }

    public IEnumerable<(string Id, string Version)> AllPackages()
    {
        yield return (Kernel.Id, Kernel.Version);
        yield return (Apps.Id, Apps.Version);
        if (Packages != null)
        {
            foreach (var (id, ver) in Packages)
                yield return (id, ver);
        }
    }

    public void Validate()
    {
        if (Kernel?.IsComplete != true || Apps?.IsComplete != true || Board == null ||
            string.IsNullOrWhiteSpace(Board.Id) || string.IsNullOrWhiteSpace(Board.Profile))
            throw new InvalidDataException("Incomplete package or board identity in the project.");
        if (!TrySplitCanonicalId(Board.Id, out string boardPkg, out _))
            throw new InvalidDataException($"Invalid canonical board ID '{Board.Id}'. Expected '<PackageId>.<Name>'.");

        var pkgs = Packages ?? [];
        var allIds = new HashSet<string>(StringComparer.Ordinal) { Kernel.Id, Apps.Id };
        if (allIds.Count != 2)
            throw new InvalidDataException("Kernel and apps package IDs must be distinct.");

        foreach (var (pkgId, pkgVer) in pkgs)
        {
            if (string.IsNullOrWhiteSpace(pkgId) || pkgId.Contains('.') || string.IsNullOrWhiteSpace(pkgVer))
                throw new InvalidDataException($"Incomplete package entry '{pkgId}' in the project.");
            if (!allIds.Add(pkgId))
                throw new InvalidDataException($"Each selected package ID must have exactly one version (duplicate '{pkgId}').");
        }

        if (boardPkg != Kernel.Id && !pkgs.ContainsKey(boardPkg))
            throw new InvalidDataException($"Board '{Board.Id}' requires a selected package '{boardPkg}'.");

        if (Features != null)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string feature in Features)
            {
                if (!TrySplitCanonicalId(feature, out string featPkg, out _) ||
                    !pkgs.ContainsKey(featPkg) ||
                    !seen.Add(feature))
                    throw new InvalidDataException($"Invalid or unlocked feature '{feature}'.");
            }
        }
    }

    private static bool PackagesEqual(SortedDictionary<string, string>? a, SortedDictionary<string, string>? b)
    {
        int countA = a?.Count ?? 0;
        int countB = b?.Count ?? 0;
        if (countA != countB)
            return false;
        if (countA == 0)
            return true;
        foreach (var (key, val) in a!)
        {
            if (!b!.TryGetValue(key, out string? other) || !string.Equals(val, other, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    public bool Matches(ProjectIdentity? actual) =>
        actual != null &&
        Kernel == actual.Kernel &&
        Apps == actual.Apps &&
        Board == actual.Board &&
        PackagesEqual(Packages, actual.Packages) &&
        (Features ?? []).ToHashSet(StringComparer.Ordinal).SetEquals(actual.Features ?? []);

    public void RequireMatch(ProjectIdentity? actual)
    {
        Validate();
        if (!Matches(actual))
        {
            string pkgList = string.Join(", ", (Packages ?? []).Select(kv => $"{kv.Key}@{kv.Value}"));
            throw new InvalidDataException($"Configuration requires kernel {Kernel}, apps {Apps}, board {Board} and packages [{pkgList}].");
        }
    }
}

public sealed partial class ConvertedConfig
{
    public const string NoProjectInSnapshotMessage =
        "This configuration was saved without a registered project identity and can only be viewed. Create a new file from a configured registered project.";

    public ProjectIdentity? ProjectIdentity { get; set; }

    private void ValidateProjectIdentity(ProjectIdentity? saved)
    {
        if (saved == null && ProjectIdentity != null)
            throw new InvalidDataException(NoProjectInSnapshotMessage);
        saved?.RequireMatch(ProjectIdentity);
    }
}
