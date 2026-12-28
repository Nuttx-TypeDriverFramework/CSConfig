using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace CSConfig.Hardware;

public sealed record DtbPartition(ulong Address, ulong Size, SourceRef? Source = null)
{
    /// <summary>
    /// True when the firmware boots exclusively from its compiled-in <c>g_os_default_dtb[]</c>
    /// without reserving an external Flash DTB partition.
    /// </summary>
    public bool IsEmbedded => Address == 0 && Size == 0;

    public static DtbPartition Flash(
        ulong address,
        ulong size,
        [CallerFilePath] string file = "",
        [CallerMemberName] string member = "") =>
        new(address, size, new SourceRef(file, member));

    public static DtbPartition Embedded(
        [CallerFilePath] string file = "",
        [CallerMemberName] string member = "") =>
        new(0, 0, new SourceRef(file, member));
}

public sealed record DriverSupport(
    DriverRef Driver,
    IReadOnlyList<string>? ExtraConfigSymbols = null,
    SourceRef? Source = null,
    IReadOnlyList<TransportMode>? RequestedTransports = null);

public sealed record FirmwareDecl
{
    public required DtbPartition Dtb { get; init; }
    public IReadOnlyList<DriverSupport> AlsoSupport { get; init; } = [];
    public IReadOnlyList<(string Alias, FamilyRef Family)> OptionalAliases { get; init; } = [];
    public IReadOnlyList<string> ManualHeapWindows { get; init; } = [];
}

public enum AliasOptionality : byte
{
    Unspecified = 0, // Used on DerivedBoard bindings
    Required = 1,    // MainBoard required firmware alias
    Optional = 2     // MainBoard optional firmware alias (FamilyRef inferred from target)
}

public sealed record AliasEntry(
    string Name,
    string Target,
    AliasOptionality Optionality,
    SourceRef? Source = null);

public static class Alias
{
    public static AliasEntry Required(
        string name,
        string target,
        [CallerFilePath] string file = "",
        [CallerMemberName] string member = "") =>
        new(name, target, AliasOptionality.Required, MakeSource(file, member));

    public static AliasEntry Optional(
        string name,
        string target,
        [CallerFilePath] string file = "",
        [CallerMemberName] string member = "") =>
        new(name, target, AliasOptionality.Optional, MakeSource(file, member));

    public static AliasEntry Bind(
        string name,
        string target,
        [CallerFilePath] string file = "",
        [CallerMemberName] string member = "") =>
        new(name, target, AliasOptionality.Unspecified, MakeSource(file, member));

    // Distinct *Self names eliminate the 2-arg footgun where Optional("a", "b")
    // would silently rename a -> b. No caller-info params (CS0231).
    public static AliasEntry[] RequiredSelf(params ReadOnlySpan<string> names) =>
        BuildSelf(names, AliasOptionality.Required);

    public static AliasEntry[] OptionalSelf(params ReadOnlySpan<string> names) =>
        BuildSelf(names, AliasOptionality.Optional);

    public static AliasEntry[] BindSelf(params ReadOnlySpan<string> names) =>
        BuildSelf(names, AliasOptionality.Unspecified);

    private static SourceRef? MakeSource(string file, string member) =>
        string.IsNullOrWhiteSpace(file)
            ? null
            : new SourceRef(file, string.IsNullOrWhiteSpace(member) ? nameof(BoardDefinition.Aliases) : member);

    private static AliasEntry[] BuildSelf(ReadOnlySpan<string> names, AliasOptionality optionality)
    {
        var result = new AliasEntry[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            string n = names[i];
            result[i] = new AliasEntry(n, n, optionality, Source: null);
        }
        return result;
    }
}

[CollectionBuilder(typeof(Aliases), nameof(Create))]
public sealed class Aliases : IReadOnlyList<AliasEntry>
{
    private readonly AliasEntry[] entries;
    private readonly Dictionary<string, AliasEntry> byName; // first non-null entry kept; nulls/duplicates caught by Validate()

    private Aliases(AliasEntry[] entries)
    {
        this.entries = entries;
        byName = new Dictionary<string, AliasEntry>(entries.Length, StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (e is not null && e.Name is not null)
                byName.TryAdd(e.Name, e);
        }
    }

    public static Aliases Empty { get; } = new([]);
    public static Aliases Create(ReadOnlySpan<AliasEntry> items) => new(items.ToArray());

    public int Count => entries.Length;
    public AliasEntry this[int index] => entries[index];
    public bool ContainsKey(string alias) => byName.ContainsKey(alias);

    public bool TryGetValue(string alias, [NotNullWhen(true)] out string? target)
    {
        if (byName.TryGetValue(alias, out var e) && e.Target is not null)
        {
            target = e.Target;
            return true;
        }
        target = null;
        return false;
    }

    public bool TryGetEntry(string alias, [NotNullWhen(true)] out AliasEntry? entry) =>
        byName.TryGetValue(alias, out entry);

    public bool IsOptional(string alias) =>
        byName.TryGetValue(alias, out var e) && e.Optionality == AliasOptionality.Optional;

    /// <summary>Iterates raw <c>entries</c> (preserving duplicates for callers checking duplicate keys).</summary>
    public IEnumerable<KeyValuePair<string, string>> Pairs
    {
        get
        {
            foreach (var e in entries)
            {
                if (e is not null)
                    yield return new KeyValuePair<string, string>(e.Name, e.Target);
            }
        }
    }

    /// <summary>Strips Optionality and Source so inherited derived-board errors report against the derived board.</summary>
    public Aliases ToBindings() => new(
        entries.Select(static e => e is null ? null! : e with { Optionality = AliasOptionality.Unspecified, Source = null }).ToArray());

    public IEnumerator<AliasEntry> GetEnumerator() => ((IEnumerable<AliasEntry>)entries).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => entries.GetEnumerator();
}

/// <summary>Marker contract for host-defined runtime policies attached to <see cref="Chosen"/>.</summary>
public interface IChosenPolicy
{
    SourceRef? Source { get; }
}

public sealed record Chosen
{
    public string? Console { get; init; }
    public IReadOnlyList<IChosenPolicy> Policies { get; init; } = [];
    public SourceRef? Source { get; init; }
}

public abstract class BoardDefinition
{
    private readonly object snapshotLock = new();
    private (IDeviceNode[]? Roots, Dictionary<string, IDeviceNode> ByName, HashSet<string> Ambiguous)? cachedSnapshot;
    private bool modulesSnapshotCached;
    private IModuleNode[]? cachedModulesSnapshot;

    public virtual string Name => GetType().Name;
    public abstract IChip Chip { get; }
    public abstract IClockPlan Clock { get; }
    public abstract IEnumerable<IDeviceNode> Devices { get; }
    public virtual IEnumerable<IModuleNode> Modules => [];
    public virtual Aliases Aliases => Aliases.Empty;
    public virtual Chosen Chosen => new();
    public virtual IReadOnlyList<MemoryWindow> ExternalMemoryWindows => [];
    public abstract FirmwareDecl Firmware { get; }

    /// <summary>
    /// Evaluates <see cref="Devices"/> at most once per <see cref="BoardDefinition"/> instance
    /// (exceptions are NOT cached) and indexes both top-level and nested child nodes in pre-order.
    /// Returns the raw, unbound top-level array (or <c>null</c> when <see cref="Devices"/> returned
    /// <c>null</c>, preserving fail-closed validation) without mutating any node.
    /// </summary>
    public IReadOnlyList<IDeviceNode>? GetDeclaredDevices() => EnsureSnapshot().Roots;

    /// <summary>
    /// Evaluates <see cref="Modules"/> at most once per <see cref="BoardDefinition"/> instance
    /// (exceptions are NOT cached) and returns the raw module array (or <c>null</c> when
    /// <see cref="Modules"/> returned <c>null</c>, preserving fail-closed validation).
    /// </summary>
    public IReadOnlyList<IModuleNode>? GetDeclaredModules()
    {
        lock (snapshotLock)
        {
            if (modulesSnapshotCached)
                return cachedModulesSnapshot;

            var raw = Modules;
            IModuleNode[]? snapshot = raw is null ? null : raw.ToArray();
            cachedModulesSnapshot = snapshot;
            modulesSnapshotCached = true;
            return snapshot;
        }
    }

    private (IDeviceNode[]? Roots, Dictionary<string, IDeviceNode> ByName, HashSet<string> Ambiguous) EnsureSnapshot()
    {
        lock (snapshotLock)
        {
            if (cachedSnapshot is { } snap)
                return snap;

            var raw = Devices;
            IDeviceNode[]? roots = raw is null ? null : raw.ToArray();
            var byName = new Dictionary<string, IDeviceNode>(StringComparer.Ordinal);
            var ambiguous = new HashSet<string>(StringComparer.Ordinal);
            var visited = new HashSet<IDeviceNode>(ReferenceEqualityComparer.Instance);

            void Visit(IDeviceNode? node)
            {
                if (node is null || !visited.Add(node))
                    return; // Guards null entries and cyclic IHasChildDevices against StackOverflowException.

                if (node.Name is { Length: > 0 } n && !byName.TryAdd(n, node))
                    ambiguous.Add(n); // Never throw ArgumentException here; let Validate() emit OSCFG_TOPOLOGY.

                if (node is IHasChildDevices container && container.ChildDevices is { } children)
                {
                    foreach (var child in children)
                        Visit(child);
                }
            }

            if (roots is not null)
            {
                foreach (var r in roots)
                    Visit(r);
            }

            snap = (roots, byName, ambiguous);
            cachedSnapshot = snap;
            return snap;
        }
    }

    public IDeviceNode Device(
        string name,
        [CallerFilePath] string file = "",
        [CallerMemberName] string member = "")
    {
        string srcFile = string.IsNullOrWhiteSpace(file) ? GetType().Name : file;
        string srcMember = string.IsNullOrWhiteSpace(member) ? nameof(Devices) : member;
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidDataException($"{srcFile}:{srcMember} OSCFG_TOPOLOGY: Device name must not be empty.");

        var snap = EnsureSnapshot();
        if (snap.Ambiguous.Contains(name))
            throw new InvalidDataException($"{srcFile}:{srcMember} OSCFG_TOPOLOGY: Device name '{name}' is ambiguous on board '{Name}'.");

        if (snap.ByName.TryGetValue(name, out var match))
            return match;

        throw new InvalidDataException($"{srcFile}:{srcMember} OSCFG_TOPOLOGY: Device '{name}' was not found on board '{Name}'.");
    }

    public TDevice Device<TDevice>(
        string name,
        [CallerFilePath] string file = "",
        [CallerMemberName] string member = "") where TDevice : class, IDeviceNode
    {
        var dev = Device(name, file, member);
        if (dev is TDevice typed)
            return typed;

        string srcFile = string.IsNullOrWhiteSpace(file) ? GetType().Name : file;
        string srcMember = string.IsNullOrWhiteSpace(member) ? nameof(Devices) : member;
        throw new InvalidDataException(
            $"{srcFile}:{srcMember} OSCFG_TOPOLOGY: Device '{name}' on board '{Name}' has type '{dev.GetType().Name}', expected '{typeof(TDevice).Name}'.");
    }

    public static bool HasShadowedFirmware(Type boardType) =>
        HasShadowedMember(boardType, nameof(Firmware));

    public static bool HasShadowedClock(Type boardType) =>
        HasShadowedMember(boardType, nameof(Clock));

    public static bool IsDerivedBoardType(Type boardType)
    {
        ArgumentNullException.ThrowIfNull(boardType);
        for (Type? cur = boardType.BaseType; cur != null && cur != typeof(object); cur = cur.BaseType)
        {
            if (cur.IsGenericType && cur.GetGenericTypeDefinition() == typeof(DerivedBoard<>))
                return true;
        }
        return false;
    }

    private static bool HasShadowedMember(Type boardType, string memberName)
    {
        ArgumentNullException.ThrowIfNull(boardType);
        bool isDerived = IsDerivedBoardType(boardType);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        for (Type? current = boardType;
             current != null && current != typeof(BoardDefinition) && current != typeof(object);
             current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(DerivedBoard<>))
                break;

            var prop = current.GetProperty(memberName, flags);
            if (prop != null)
            {
                var getter = prop.GetMethod;
                if (getter == null || getter.IsStatic || getter.GetBaseDefinition().DeclaringType != typeof(BoardDefinition))
                    return true;
            }

            if (isDerived && current.GetField(memberName, flags) != null)
                return true;
        }
        return false;
    }

    public static void ValidateDerivedContract(Type boardType, ValidationContext? ctx = null, SourceRef? source = null)
    {
        ArgumentNullException.ThrowIfNull(boardType);
        const string category = "OSCFG_TOPOLOGY";
        string baseFile = source?.File is { Length: > 0 } sf ? sf : boardType.Name;
        var errors = new List<string>();

        if (HasShadowedFirmware(boardType))
        {
            var fwSource = new SourceRef(baseFile, nameof(Firmware));
            string description = $"Derived board '{boardType.Name}' must not shadow or redefine {nameof(Firmware)}.";
            if (ctx != null)
                ctx.Error(fwSource, category, description);
            else
                errors.Add($"{fwSource.File}:{fwSource.Member} {category}: {description}");
        }

        if (HasShadowedClock(boardType))
        {
            var clkSource = new SourceRef(baseFile, nameof(Clock));
            string description = $"Derived board '{boardType.Name}' must not shadow or redefine {nameof(Clock)}.";
            if (ctx != null)
                ctx.Error(clkSource, category, description);
            else
                errors.Add($"{clkSource.File}:{clkSource.Member} {category}: {description}");
        }

        if (errors.Count > 0)
            throw new InvalidDataException(string.Join(Environment.NewLine, errors));
    }
}

public abstract class DerivedBoard<TBase> : BoardDefinition where TBase : BoardDefinition, new()
{
    private readonly Lazy<TBase> baseBoard = new(() => new TBase());

    protected DerivedBoard()
    {
        ValidateDerivedContract(GetType());
    }

    protected TBase Base => baseBoard.Value;

    public override IChip Chip => Base.Chip;
    public sealed override IClockPlan Clock => Base.Clock;
    public override IEnumerable<IDeviceNode> Devices => Base.GetDeclaredDevices()!;
    public override IEnumerable<IModuleNode> Modules => Base.GetDeclaredModules()!;
    public override Aliases Aliases => Base.Aliases.ToBindings();
    public override Chosen Chosen => Base.Chosen;
    public override IReadOnlyList<MemoryWindow> ExternalMemoryWindows => Base.ExternalMemoryWindows;
    public sealed override FirmwareDecl Firmware => Base.Firmware;
}
