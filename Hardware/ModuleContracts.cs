using System.Runtime.CompilerServices;

namespace CSConfig.Hardware;

/// <summary>
/// Associates a hardware node type or service module node type with its canonical
/// CSConfig module identifier (e.g. <c>ST.stm32h7</c>, <c>Memory.at24cxx</c>, <c>LVGL.lvgl</c>).
/// Intentionally type-scoped (never assembly-scoped) so single-assembly shell-package builds
/// never collide on CS0579.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = true)]
public sealed class CSConfigModuleAttribute : Attribute
{
    public CSConfigModuleAttribute(string moduleId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleId);
        ModuleId = moduleId.Trim();
    }

    public string ModuleId { get; }
}

/// <summary>
/// Base contract for software/system modules explicitly instantiated in a board
/// resource tree via <c>new</c> (D22: instantiate to enable).
/// </summary>
public interface IModuleNode
{
    string ModuleId { get; }
    SourceRef? Source { get; }
}

/// <summary>
/// Kernel module node bound to a single <see cref="IChip"/> instance.
/// A board resource tree must bind at most one kernel node and it must match the board's chip.
/// </summary>
public interface IKernelModuleNode : IModuleNode
{
    IChip Chip { get; }
}

/// <summary>
/// Software/service module node that depends on a single <see cref="IKernelModuleNode"/>.
/// </summary>
public interface IServiceModuleNode : IModuleNode
{
    IKernelModuleNode Kernel { get; }

    /// <summary>
    /// Hardware device nodes referenced by this service module (e.g. display/touch).
    /// Every referenced device must be declared in the owning board's <c>Devices</c> graph.
    /// </summary>
    IEnumerable<IDeviceNode> ReferencedDevices => [];
}
