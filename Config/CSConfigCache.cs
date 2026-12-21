using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace CSConfig.Runtime;

public readonly record struct CachedDllPair(string LoadPath, string PureIlPath);

public static class CSConfigCache
{
    public static string? ActiveWorkspaceCacheDir { get; set; }
    public static string Root => ResolveRoot();

    private static readonly string ReadyToRunHostIdentity = ComputeReadyToRunHostIdentity();
    private static readonly Lazy<(string? Crossgen2Exe, string SharedNetCoreDir)> LocalR2R = new(DiscoverLocalCrossgen2);

    internal static IComparer<string?> VersionNameComparer { get; } =
        Comparer<string?>.Create((left, right) => ParseVersionSortKey(left).CompareTo(ParseVersionSortKey(right)));

    public static string GetReadyToRunHostIdentity() => ReadyToRunHostIdentity;

    private static string ComputeReadyToRunHostIdentity()
    {
        string os = OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsLinux() ? "linux"
            : OperatingSystem.IsMacOS() ? "osx"
            : "other";
        string arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        string coreLibMvid = typeof(object).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..12];
        return $"{os}-{arch}-{coreLibMvid}";
    }

    public static string GetDllPath(string category, string sha256, bool enableReadyToRun)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(category);
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);
        return enableReadyToRun
            ? Path.Combine(Root, category, "r2r-" + GetReadyToRunHostIdentity(), sha256 + ".dll")
            : Path.Combine(Root, category, sha256 + ".dll");
    }

    public static string ResolveRoot()
    {
        string? env = Environment.GetEnvironmentVariable("CSCONFIG_CACHE_DIR");
        if (!string.IsNullOrWhiteSpace(env))
            return Path.GetFullPath(env);

        string baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            string hostRoot = Path.GetFullPath(Path.Combine(baseDir, "..", "..", ".."));
            if (File.Exists(Path.Combine(hostRoot, "stamp.ok")))
                return Path.GetFullPath(Path.Combine(hostRoot, "..", "cache"));
        }

        if (!string.IsNullOrWhiteSpace(ActiveWorkspaceCacheDir))
            return Path.GetFullPath(ActiveWorkspaceCacheDir);

        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            string hostRoot = Path.GetFullPath(Path.Combine(baseDir, "..", "..", ".."));
            bool isSourceProjectDir = Directory.Exists(hostRoot) &&
                Directory.EnumerateFiles(hostRoot, "*.csproj").Any();
            if (!isSourceProjectDir && Directory.Exists(Path.Combine(hostRoot, "obj")))
                return Path.Combine(hostRoot, "cache");
            if (!isSourceProjectDir)
                return Path.Combine(baseDir, ".csconfig-cache");
        }

        return Path.Combine(Path.GetTempPath(), "csconfig-standalone-cache");
    }

    public static string GetOrBuildDll(
        string category,
        string sha256,
        Action<Stream> emitPeStream,
        bool enableReadyToRun = false,
        IEnumerable<string>? extraR2RReferences = null)
    {
        ArgumentNullException.ThrowIfNull(emitPeStream);

        string dllPath = GetDllPath(category, sha256, enableReadyToRun);
        if (File.Exists(dllPath))
            return dllPath;

        string dir = Path.GetDirectoryName(dllPath)!;
        Directory.CreateDirectory(dir);
        string lockPath = GetCategoryLockPath(category, sha256);
        using var lockStream = AcquireFileLock(lockPath);

        if (File.Exists(dllPath))
            return dllPath;

        string tmpToken = Guid.NewGuid().ToString("N");
        string tmpIlPath = Path.Combine(dir, "." + tmpToken + ".il.dll");
        string tmpR2RPath = Path.Combine(dir, "." + tmpToken + ".r2r.dll");
        try
        {
            WriteEmittedPeToFile(emitPeStream, tmpIlPath);

            string publishSource = tmpIlPath;
            if (enableReadyToRun && TryCompileReadyToRun(tmpIlPath, tmpR2RPath, extraR2RReferences))
                publishSource = tmpR2RPath;

            File.Move(publishSource, dllPath, overwrite: true);
        }
        finally
        {
            TryDelete(tmpIlPath);
            TryDelete(tmpR2RPath);
        }

        return dllPath;
    }

    public static CachedDllPair GetOrBuildDllPair(
        string category,
        string sha256,
        Action<Stream> emitPeStream,
        bool enableReadyToRun = false,
        IEnumerable<string>? extraR2RReferences = null)
    {
        ArgumentNullException.ThrowIfNull(emitPeStream);

        string ilPath = GetDllPath(category, sha256, enableReadyToRun: false);
        if (!enableReadyToRun)
        {
            string built = GetOrBuildDll(category, sha256, emitPeStream, enableReadyToRun: false);
            return new CachedDllPair(built, built);
        }

        string r2rPath = GetDllPath(category, sha256, enableReadyToRun: true);
        if (File.Exists(ilPath) && File.Exists(r2rPath))
            return new CachedDllPair(r2rPath, ilPath);

        string ilDir = Path.GetDirectoryName(ilPath)!;
        string r2rDir = Path.GetDirectoryName(r2rPath)!;
        Directory.CreateDirectory(ilDir);
        Directory.CreateDirectory(r2rDir);

        string lockPath = GetCategoryLockPath(category, sha256);
        using var lockStream = AcquireFileLock(lockPath);

        if (File.Exists(ilPath) && File.Exists(r2rPath))
            return new CachedDllPair(r2rPath, ilPath);

        string tmpToken = Guid.NewGuid().ToString("N");
        string tmpIlPath = Path.Combine(ilDir, "." + tmpToken + ".il.dll");
        string tmpR2RPath = Path.Combine(r2rDir, "." + tmpToken + ".r2r.dll");
        try
        {
            if (!File.Exists(ilPath))
            {
                WriteEmittedPeToFile(emitPeStream, tmpIlPath);
                File.Move(tmpIlPath, ilPath, overwrite: true);
            }

            if (!File.Exists(r2rPath))
            {
                if (!TryCompileReadyToRun(ilPath, tmpR2RPath, extraR2RReferences))
                    File.Copy(ilPath, tmpR2RPath, overwrite: true);

                File.Move(tmpR2RPath, r2rPath, overwrite: true);
            }
        }
        finally
        {
            TryDelete(tmpIlPath);
            TryDelete(tmpR2RPath);
        }

        return new CachedDllPair(r2rPath, ilPath);
    }

    private static string GetCategoryLockPath(string category, string sha256)
    {
        string categoryRoot = Path.GetDirectoryName(GetDllPath(category, sha256, enableReadyToRun: false))!;
        Directory.CreateDirectory(categoryRoot);
        return Path.Combine(categoryRoot, "." + sha256 + ".lock");
    }

    private static void WriteEmittedPeToFile(Action<Stream> emitPeStream, string targetPath)
    {
        using var ms = new MemoryStream();
        emitPeStream(ms);
        using var file = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        ms.Position = 0;
        ms.CopyTo(file);
        file.Flush();
    }

    private static bool TryCompileReadyToRun(string ilPath, string outPath, IEnumerable<string>? extraReferences)
    {
        var (crossgen2, sharedFxDir) = LocalR2R.Value;
        if (crossgen2 == null || !Directory.Exists(sharedFxDir))
            return false;

        string runtimeDll = typeof(IMenu).Assembly.Location;
        if (string.IsNullOrWhiteSpace(runtimeDll) || !File.Exists(runtimeDll))
            return false;

        try
        {
            var psi = new ProcessStartInfo(crossgen2)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add(ilPath);
            psi.ArgumentList.Add("-O");
            psi.ArgumentList.Add("--compilebubblegenerics");
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(outPath);
            psi.ArgumentList.Add("-r");
            psi.ArgumentList.Add(runtimeDll);
            psi.ArgumentList.Add("-r");
            psi.ArgumentList.Add(Path.Combine(sharedFxDir, "*.dll"));
            if (extraReferences != null)
            {
                foreach (string extra in extraReferences)
                {
                    if (!string.IsNullOrWhiteSpace(extra) && File.Exists(extra))
                    {
                        psi.ArgumentList.Add("-r");
                        psi.ArgumentList.Add(extra);
                    }
                }
            }

            using var proc = Process.Start(psi);
            if (proc == null) return false;
            Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> errTask = proc.StandardError.ReadToEndAsync();
            proc.WaitForExit();
            try { Task.WaitAll(outTask, errTask); }
            catch { }
            return proc.ExitCode == 0 && File.Exists(outPath);
        }
        catch
        {
            return false;
        }
    }

    private static (string? Crossgen2Exe, string SharedNetCoreDir) DiscoverLocalCrossgen2()
    {
        try
        {
            string sharedFxDir = Path.GetDirectoryName(typeof(object).Assembly.Location) ?? "";
            string fxVersion = Path.GetFileName(sharedFxDir);
            string rid = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 when OperatingSystem.IsWindows() => "win-x64",
                Architecture.Arm64 when OperatingSystem.IsWindows() => "win-arm64",
                Architecture.X64 when OperatingSystem.IsLinux() => "linux-x64",
                Architecture.Arm64 when OperatingSystem.IsLinux() => "linux-arm64",
                Architecture.X64 when OperatingSystem.IsMacOS() => "osx-x64",
                Architecture.Arm64 when OperatingSystem.IsMacOS() => "osx-arm64",
                _ => ""
            };
            if (rid.Length == 0 || fxVersion.Length == 0)
                return (null, sharedFxDir);

            string exeName = OperatingSystem.IsWindows() ? "crossgen2.exe" : "crossgen2";
            string? envNuget = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
            string nugetRoot = !string.IsNullOrWhiteSpace(envNuget)
                ? envNuget.Trim()
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
            string pkgDir = Path.Combine(nugetRoot, "microsoft.netcore.app.crossgen2." + rid);
            if (!Directory.Exists(pkgDir))
                return (null, sharedFxDir);

            string exact = Path.Combine(pkgDir, fxVersion, "tools", exeName);
            if (File.Exists(exact))
                return (exact, sharedFxDir);

            string majorPrefix = fxVersion.Split('.')[0] + ".";
            string? fallback = Directory.GetDirectories(pkgDir)
                .Where(d => Path.GetFileName(d).StartsWith(majorPrefix, StringComparison.Ordinal))
                .OrderByDescending(Path.GetFileName, VersionNameComparer)
                .Select(d => Path.Combine(d, "tools", exeName))
                .FirstOrDefault(File.Exists);
            return (fallback, sharedFxDir);
        }
        catch
        {
            return (null, "");
        }
    }

    internal readonly record struct VersionSortKey(
        bool HasNumericVersion,
        int Major,
        int Minor,
        int Build,
        int Revision,
        bool IsStable,
        string PreRelease,
        string RawName) : IComparable<VersionSortKey>
    {
        public int CompareTo(VersionSortKey other)
        {
            int cmp = HasNumericVersion.CompareTo(other.HasNumericVersion);
            if (cmp != 0)
                return cmp;

            if (HasNumericVersion)
            {
                cmp = Major.CompareTo(other.Major);
                if (cmp != 0) return cmp;
                cmp = Minor.CompareTo(other.Minor);
                if (cmp != 0) return cmp;
                cmp = Build.CompareTo(other.Build);
                if (cmp != 0) return cmp;
                cmp = Revision.CompareTo(other.Revision);
                if (cmp != 0) return cmp;
                cmp = IsStable.CompareTo(other.IsStable);
                if (cmp != 0) return cmp;
                cmp = ComparePreRelease(PreRelease, other.PreRelease);
                if (cmp != 0) return cmp;
            }

            return StringComparer.Ordinal.Compare(RawName, other.RawName);
        }
    }

    internal static VersionSortKey ParseVersionSortKey(string? name)
    {
        string raw = name ?? "";
        int plusIdx = raw.IndexOf('+');
        string core = plusIdx >= 0 ? raw[..plusIdx] : raw;
        int dashIdx = core.IndexOf('-');
        string numericPart = dashIdx >= 0 ? core[..dashIdx] : core;
        bool isStable = dashIdx < 0;
        string preRelease = dashIdx >= 0 ? core[(dashIdx + 1)..] : "";

        if (Version.TryParse(numericPart, out Version? parsed))
        {
            return new VersionSortKey(
                HasNumericVersion: true,
                Major: parsed.Major,
                Minor: parsed.Minor,
                Build: Math.Max(parsed.Build, 0),
                Revision: Math.Max(parsed.Revision, 0),
                IsStable: isStable,
                PreRelease: preRelease,
                RawName: raw);
        }

        return new VersionSortKey(
            HasNumericVersion: false,
            Major: 0,
            Minor: 0,
            Build: 0,
            Revision: 0,
            IsStable: false,
            PreRelease: "",
            RawName: raw);
    }

    private static int ComparePreRelease(string left, string right)
    {
        if (string.Equals(left, right, StringComparison.Ordinal))
            return 0;

        string[] a = left.Split('.');
        string[] b = right.Split('.');
        int min = Math.Min(a.Length, b.Length);
        for (int i = 0; i < min; i++)
        {
            bool aNum = long.TryParse(a[i], NumberStyles.None, CultureInfo.InvariantCulture, out long av);
            bool bNum = long.TryParse(b[i], NumberStyles.None, CultureInfo.InvariantCulture, out long bv);
            int cmp = (aNum, bNum) switch
            {
                (true, true) => av.CompareTo(bv),
                (true, false) => -1,
                (false, true) => 1,
                (false, false) => StringComparer.Ordinal.Compare(a[i], b[i])
            };
            if (cmp != 0)
                return cmp;
        }

        return a.Length.CompareTo(b.Length);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static bool IsLockContention(IOException ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        const int HResultSharingViolation = unchecked((int)0x80070020);
        const int HResultLockViolation = unchecked((int)0x80070021);

        if (ex is DirectoryNotFoundException
            or FileNotFoundException
            or PathTooLongException
            or DriveNotFoundException
            or EndOfStreamException)
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return ex.HResult == HResultSharingViolation
                || ex.HResult == HResultLockViolation; // ERROR_SHARING_VIOLATION (32) / ERROR_LOCK_VIOLATION (33)
        }

        int eagain = OperatingSystem.IsMacOS() ? 35 : 11; // EAGAIN / EWOULDBLOCK
        return ex.HResult == eagain
            || ex.HResult == HResultSharingViolation
            || ex.HResult == HResultLockViolation;
    }

    private static FileStream AcquireFileLock(string lockPath)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (IsLockContention(ex) && sw.Elapsed < TimeSpan.FromMinutes(2))
            {
                Thread.Sleep(15);
            }
        }
    }
}
