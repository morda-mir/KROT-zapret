using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using KROT.Core.Models;
using Microsoft.Win32;

namespace KROT.App.Services;

internal static class InstalledUpdateLauncher
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{503BB53A-44CA-4754-AF87-3FD76B9894D1}_is1";

    public static bool IsInstalledCopy()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var installation = machine.OpenSubKey(UninstallKey);
        var folder = installation?.GetValue("InstallLocation") as string;
        return !string.IsNullOrWhiteSpace(folder)
            && string.Equals(
                Path.GetFullPath(folder!).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
    }

    public static void Start(DownloadedUpdate update)
    {
        if (!IsInstalledCopy())
        {
            throw new InvalidOperationException("Only the installed copy can apply an update.");
        }

        // Keep the verified file read-only for other processes until Setup opens it.
        using var installer = File.Open(update.InstallerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var sha256 = SHA256.Create();
        var hash = BitConverter.ToString(sha256.ComputeHash(installer)).Replace("-", string.Empty);
        if (!string.Equals(update.Sha256, hash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The installer changed after download.");
        }

        using var current = Process.GetCurrentProcess();
        using var setup = Process.Start(new ProcessStartInfo
        {
            FileName = update.InstallerPath,
            WorkingDirectory = Path.GetDirectoryName(update.InstallerPath)!,
            Arguments = $"/SILENT /SP- /NORESTART /KROTUPDATEPID={current.Id} "
                + $"/DIR=\"{AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)}\"",
            UseShellExecute = true,
            Verb = "runas"
        }) ?? throw new InvalidOperationException("Windows did not start the installer.");
    }
}
