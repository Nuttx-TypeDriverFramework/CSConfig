using CSConfig.Codegen;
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

    public static bool PublishElfMetadata(
        IHostAdapter host,
        IWorkspaceSession session,
        ConvertedConfig config,
        ILoadedHardware? hardware = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(config);

        if (host is not IElfMetadataProvider provider)
            return false;

        using var publication = session.LockPublication();
        session.VerifyFreshLocked(config);

        string stagingPath = IcsElfMetadata.GetStagingFilePath(session.WorkspaceDirectory);
        try
        {
            IcsElfMetadata? metadata = provider.BuildMetadata(new ElfMetadataRequest(session, config, hardware));
            if (metadata is null)
            {
                TryDeleteFile(stagingPath);
                return false;
            }

            string json = IcsElfMetadata.Serialize(metadata);
            ArtifactStaging.WriteIfChanged(stagingPath, json);
            return true;
        }
        catch
        {
            TryDeleteFile(stagingPath);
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

    public static void InvalidateElfMetadata(IWorkspaceSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        TryDeleteFile(IcsElfMetadata.GetStagingFilePath(session.WorkspaceDirectory));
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
