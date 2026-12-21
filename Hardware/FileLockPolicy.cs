using CSConfig.Runtime;

namespace CSConfig.Hardware;

/// <summary>
/// Hardware-layer bridge exposing <see cref="CSConfigCache.IsLockContention"/> to
/// <c>CSConfig.Codegen</c> without introducing a forbidden direct <c>AssemblyRef</c>
/// from <c>CSConfig.Codegen</c> to <c>CSConfig.Config</c>.
/// </summary>
public static class FileLockPolicy
{
    public static bool IsLockContention(IOException ex) => CSConfigCache.IsLockContention(ex);
}
