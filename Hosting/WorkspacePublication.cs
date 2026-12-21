using CSConfig.Runtime;

namespace CSConfig.Hosting;

public static class WorkspacePublication
{
    public static void PublishHeaderOutputs(
        IHostAdapter host,
        IWorkspaceSession session,
        ConvertedConfig config)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(config);

        using var publication = session.LockPublication();
        session.VerifyFreshLocked(config);

        try
        {
            host.ConfigExporter.Export(
                config,
                new ConfigExportOptions(session.HeaderFile, session.ResolvedConfigFile));
            if (session.SnapshotFile != null)
                config.SaveDiagnosticSnapshot(session.SnapshotFile);
        }
        catch
        {
            InvalidateHeaderOutputs(session);
            throw;
        }
    }

    public static void InvalidateHeaderOutputs(IWorkspaceSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        TryDeleteFile(session.HeaderFile);
        TryDeleteFile(session.ResolvedConfigFile);
        TryDeleteFile(session.SnapshotFile);
    }

    public static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        TryInvalidate(() =>
        {
            if (File.Exists(path))
                File.Delete(path);
        });
    }

    public static void TryInvalidate(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        try
        {
            action();
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
