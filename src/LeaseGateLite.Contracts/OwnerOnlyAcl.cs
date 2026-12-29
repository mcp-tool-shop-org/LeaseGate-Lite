using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace LeaseGateLite.Contracts;

/// <summary>
/// Applies owner-only Windows NTFS ACLs (disabling inheritance and granting FullControl
/// solely to the current Windows user SID). No-op on non-Windows platforms.
/// </summary>
public static class OwnerOnlyAcl
{
    public static void EnsureOwnerOnlyDirectory(string directoryPath)
    {
        Directory.CreateDirectory(directoryPath);
        if (OperatingSystem.IsWindows())
        {
            ApplyWindowsDirectoryAcl(directoryPath);
        }
    }

    public static void ApplyOwnerOnlyFileAcl(string filePath)
    {
        if (OperatingSystem.IsWindows())
        {
            ApplyWindowsFileAcl(filePath);
        }
    }

    public static void WriteOwnerOnlyFile(string filePath, string content)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = Path.Combine(
            string.IsNullOrWhiteSpace(directory) ? "." : directory,
            $".{Path.GetFileName(filePath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            File.WriteAllText(tempPath, content);
            if (OperatingSystem.IsWindows())
            {
                ApplyWindowsFileAcl(tempPath);
            }

            File.Move(tempPath, filePath, overwrite: true);

            if (OperatingSystem.IsWindows())
            {
                ApplyWindowsFileAcl(filePath);
            }
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort temp file cleanup
            }

            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ApplyWindowsDirectoryAcl(string directoryPath)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var userSid = identity.User;
        if (userSid is null)
        {
            return;
        }

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            userSid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));

        new DirectoryInfo(directoryPath).SetAccessControl(security);
    }

    [SupportedOSPlatform("windows")]
    private static void ApplyWindowsFileAcl(string filePath)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var userSid = identity.User;
        if (userSid is null)
        {
            return;
        }

        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            userSid,
            FileSystemRights.FullControl,
            AccessControlType.Allow));

        new FileInfo(filePath).SetAccessControl(security);
    }
}
