namespace KROT.Core.Models;

public sealed class DownloadedUpdate
{
    public DownloadedUpdate(string installerPath, string sha256)
    {
        InstallerPath = installerPath;
        Sha256 = sha256;
    }

    public string InstallerPath { get; }
    public string Sha256 { get; }
}
