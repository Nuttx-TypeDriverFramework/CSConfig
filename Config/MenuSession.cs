namespace CSConfig.Runtime;

public sealed partial class MenuSession
{
    public string Feedback { get; private set; } = "";

    internal MenuSession(Action<SessionScope> define)
    {
        declaring = true;
        try { Transaction(() => define(new SessionScope(this, null, "", "", []))); }
        finally { declaring = false; }
    }

    public void Edit(string key, string raw)
    {
        if (HostedEdit == null) throw new InvalidOperationException("No configuration edit handler is registered.");
        HostedEdit(key, raw);
    }

    public void Save(string path)
    {
        if (HostedSave == null) throw new InvalidOperationException("No configuration save handler is registered.");
        HostedSave(path);
    }

    public void Load(string path)
    {
        if (HostedLoad == null) throw new InvalidOperationException("No configuration load handler is registered.");
        HostedLoad(path);
    }
}
