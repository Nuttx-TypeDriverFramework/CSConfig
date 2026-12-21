using System.Runtime.CompilerServices;

namespace CSConfig.Hardware;

public sealed record FamilyRef(
    string Name,
    string ConfigSymbol,
    CType DeviceType,
    CType FamilyConfigType,
    string PublicHeader,
    string StorageHeader,
    CValue? ConfigSchema = null);

public enum TransportMode
{
    Poll = 0,
    Irq = 1,
    Dma = 2
}

public sealed record DriverRef(
    string Symbol,
    string Compatible,
    string Header,
    string ConfigSymbol,
    FamilyRef Family,
    CValue? ConfigSchema = null,
    ulong SupportedMasterMask = 0UL,
    bool SupportsPoll = true,
    bool SupportsIrq = true,
    bool SupportsDma = true,
    string? ModuleId = null)
{
    public CType ConfigType => new($"{Symbol}_config_t", Header);

    public bool SupportsTransport(TransportMode mode) => mode switch
    {
        TransportMode.Poll => SupportsPoll,
        TransportMode.Irq => SupportsIrq,
        TransportMode.Dma => SupportsDma,
        _ => false
    };
}

public enum ResourceKind
{
    Clock,
    Pin,
    Irq,
    Dma
}

public interface IPin
{
    string Name { get; }
}

public interface IProviderNode
{
    string Symbol { get; }
    string Header { get; }
    ResourceKind Kind { get; }
    CType ConfigType => new($"{Symbol}_config_t", Header);
    CValue? ConfigSchema => null;
}

public sealed record ResourceKey(string Domain, string Key);
public sealed record ResourceUse(IProviderNode Provider, CValue Config, IReadOnlyList<ResourceKey> Claims);
public sealed record StorageRequest(string Name, uint Bytes, uint Align, string? MemoryDomain = null)
{
    public static StorageRequest GetOrRebuild(
        ref StorageRequest? slot,
        string name,
        uint bytes,
        uint align,
        string? memoryDomain = null)
    {
        var cur = slot;
        if (cur is not null &&
            string.Equals(cur.Name, name, StringComparison.Ordinal) &&
            cur.Bytes == bytes &&
            cur.Align == align &&
            string.Equals(cur.MemoryDomain, memoryDomain, StringComparison.Ordinal))
        {
            return cur;
        }

        cur = new StorageRequest(name, bytes, align, memoryDomain);
        slot = cur;
        return cur;
    }
}
public sealed record SourceRef(string File, string Member)
{
    public SourceRef Normalize(string? sourceRootDirectory)
    {
        string file = string.IsNullOrWhiteSpace(File) ? "board.cs" : File;
        string member = string.IsNullOrWhiteSpace(Member) ? nameof(BoardDefinition) : Member;

        if (!string.IsNullOrWhiteSpace(sourceRootDirectory) && Path.IsPathRooted(file))
        {
            try
            {
                string rootFull = Path.GetFullPath(sourceRootDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string fileFull = Path.GetFullPath(file);
                var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (fileFull.Equals(rootFull, cmp) ||
                    fileFull.StartsWith(rootFull + Path.DirectorySeparatorChar, cmp) ||
                    fileFull.StartsWith(rootFull + Path.AltDirectorySeparatorChar, cmp))
                {
                    file = Path.GetRelativePath(rootFull, fileFull).Replace('\\', '/');
                }
            }
            catch
            {
                // Preserve original path if not a valid filesystem path.
            }
        }
        else if (file.Contains('\\'))
        {
            file = file.Replace('\\', '/');
        }

        return new SourceRef(file, member);
    }
}

public enum InitLevel
{
    SocCore = 10,
    SocInfra = 20,
    Bus = 30,
    External = 40,
    Filesystem = 50,
    Service = 60
}

public interface IDeviceNode
{
    string Name { get; }
    IDeviceNode? Parent { get; }
    FamilyRef Family { get; }
    DriverRef Driver { get; }
    SourceRef Source { get; }
    InitLevel Level { get; }
    IEnumerable<ResourceUse> Resources { get; }
    CValue HwConfig { get; }
    CValue FamilyConfig { get; }
    IEnumerable<StorageRequest> Storage { get; }
    bool SupportsAlias => Family is not null &&
        !string.Equals(Family.Name, "none", StringComparison.OrdinalIgnoreCase);
    void Validate(ValidationContext ctx);
}

public interface IHasChildDevices
{
    IEnumerable<IDeviceNode> ChildDevices { get; }
}

public sealed class NodeBindContext
{
    private readonly IReadOnlyDictionary<IDeviceNode, IDeviceNode> remap;
    private readonly ValidationContext diag;

    public NodeBindContext(
        IChip chip,
        IClockPlan? clock,
        IDeviceNode? assignedParent,
        IReadOnlyDictionary<IDeviceNode, IDeviceNode> remap,
        ValidationContext diag,
        bool isRemapOnly = false)
    {
        Chip = chip ?? throw new ArgumentNullException(nameof(chip));
        Clock = clock;
        AssignedParent = assignedParent;
        this.remap = remap ?? throw new ArgumentNullException(nameof(remap));
        this.diag = diag ?? throw new ArgumentNullException(nameof(diag));
        IsRemapOnly = isRemapOnly;
    }

    public IChip Chip { get; }
    public IClockPlan? Clock { get; }
    public IDeviceNode? AssignedParent { get; }

    /// <summary>
    /// True during post-family-compile <see cref="PlatformGraphBinder.RemapOnly"/> passes:
    /// nodes MUST preserve compiled family state and bound platform handles, updating ONLY
    /// <c>Parent</c> and non-parent device references via <see cref="Resolve{T}"/>.
    /// </summary>
    public bool IsRemapOnly { get; }

    /// <summary>Returns the bound/replaced clone when present in the board graph; otherwise returns <paramref name="node"/> unchanged.</summary>
    public T Resolve<T>(T node) where T : class, IDeviceNode =>
        remap.TryGetValue(node, out var bound) && bound is T typed ? typed : node;

    public T? ResolveOrNull<T>(T? node) where T : class, IDeviceNode =>
        node is null ? null : Resolve(node);

    public void Error(SourceRef source, string category, string description) =>
        diag.Error(source, category, description);
}

public interface IBindableDeviceNode : IDeviceNode
{
    /// <summary>Non-Parent device references held by this node, evaluated without touching HwConfig (must yield no nulls).</summary>
    IEnumerable<IDeviceNode> DeclaredReferences => [];

    /// <summary>
    /// Returns a NEW immutable node instance bound to <paramref name="ctx"/> without mutating <c>this</c>.
    /// When <c>!ctx.IsRemapOnly</c>, nodes implementing <see cref="IHasChildDevices"/> MUST clear their child
    /// collection and reset transient validation/compiled/solver state so binding is idempotent.
    /// When <c>ctx.IsRemapOnly</c>, nodes MUST preserve already-compiled state and remap references only.
    /// </summary>
    IDeviceNode Bind(NodeBindContext ctx);
}

/// <summary>
/// Abstract record root for declarative device nodes.
/// Enforces graph-node reference identity while retaining C# record 'with' immutability.
/// </summary>
public abstract record DeviceNode : IDeviceNode
{
    protected DeviceNode(string name, string callerFile, string callerMember, SourceRef? source = null)
    {
        Name = name;
        Source = source ?? new SourceRef(
            string.IsNullOrWhiteSpace(callerFile) ? "board.cs" : callerFile,
            string.IsNullOrWhiteSpace(callerMember)
                ? (string.IsNullOrWhiteSpace(name) ? nameof(BoardDefinition.Devices) : name)
                : callerMember);
    }

    public string Name { get; init; }
    public SourceRef Source { get; init; }

    // Protected backing hook + explicit IDeviceNode.Parent eliminates CS0546/CS8856/CS1715/CS0102:
    // root nodes never expose a spurious Parent property, while child records declare a strongly
    // typed `public TParent? Parent { get; init; }` and override `ParentNode => Parent;`.
    protected virtual IDeviceNode? ParentNode => null;
    IDeviceNode? IDeviceNode.Parent => ParentNode;

    public abstract FamilyRef Family { get; }
    public abstract DriverRef Driver { get; }
    public virtual InitLevel Level => InitLevel.Bus;
    public abstract IEnumerable<ResourceUse> Resources { get; }
    public abstract CValue HwConfig { get; }
    public abstract CValue FamilyConfig { get; }
    public virtual IEnumerable<StorageRequest> Storage => [];
    public abstract void Validate(ValidationContext ctx);

    // Reference identity prevents structural deduplication of distinct physical instances
    // and short-circuits derived record.Equals(T?) before recursing into Parent / references.
    public virtual bool Equals(DeviceNode? other) => ReferenceEquals(this, other);

    // Non-sealed (sealed triggers CS0239 on derived record synthesis); EVERY *NodeBase and concrete
    // record MUST declare `public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);`.
    public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);

    // C# 10+ sealed override suppresses PrintMembers synthesis so ToString() / debugger hover
    // never evaluates unbound HwConfig, mutates lazy Storage slots, or overflows on cyclic Parent.
    public sealed override string ToString() => $"{GetType().Name}({Name})";
}

public static class DeviceNodeBindingExtensions
{
    public static TNode Bind<TNode>(this TNode node, IChip chip, IClockPlan? clock = null)
        where TNode : class, IBindableDeviceNode
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(chip);

        var diag = new ValidationContext();
        var remap = new Dictionary<IDeviceNode, IDeviceNode>(ReferenceEqualityComparer.Instance);
        var ctx = new NodeBindContext(chip, clock, assignedParent: null, remap, diag, isRemapOnly: false);
        var bound = node.Bind(ctx);
        diag.ThrowIfErrors();
        if (bound is not TNode typed)
            throw new InvalidDataException($"Bind() on '{node.GetType().Name}' returned incompatible type '{bound?.GetType().Name ?? "<null>"}'.");
        return typed;
    }

    public static IReadOnlyList<IDeviceNode> BindGraph(
        this IEnumerable<IDeviceNode> devices,
        IChip chip,
        IClockPlan clock,
        ValidationContext? ctx = null)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(chip);
        ArgumentNullException.ThrowIfNull(clock);

        var diag = ctx ?? new ValidationContext();
        var bound = PlatformGraphBinder.Bind(devices, chip, clock, fallbackSourceFile: "board.cs", sourceRootDir: null, diag);
        if (ctx is null)
            diag.ThrowIfErrors();
        return bound ?? [];
    }

    public static TNode FromHere<TNode>(
        this TNode node,
        [CallerFilePath] string callerFile = "",
        [CallerMemberName] string callerMember = "")
        where TNode : DeviceNode
    {
        ArgumentNullException.ThrowIfNull(node);
        return node with
        {
            Source = new SourceRef(
                string.IsNullOrWhiteSpace(callerFile) ? "board.cs" : callerFile,
                string.IsNullOrWhiteSpace(callerMember)
                    ? (string.IsNullOrWhiteSpace(node.Name) ? nameof(BoardDefinition.Devices) : node.Name)
                    : callerMember)
        };
    }
}
