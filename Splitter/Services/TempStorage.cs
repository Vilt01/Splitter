namespace Splitter.Services;

public class TempStorage
{
    public string Root { get; }

    public TempStorage(string root)
    {
        Root = root;
        Directory.CreateDirectory(root);
    }

    public string GetSessionDir(string sessionId)
    {
        var dir = Path.Combine(Root, sessionId);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public void Cleanup(TimeSpan ttl)
    {
        if (!Directory.Exists(Root)) return;
        var cutoff = DateTime.UtcNow - ttl;
        foreach (var dir in Directory.GetDirectories(Root))
        {
            try
            {
                if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                    Directory.Delete(dir, true);
            }
            catch
            {
            }
        }
    }
}