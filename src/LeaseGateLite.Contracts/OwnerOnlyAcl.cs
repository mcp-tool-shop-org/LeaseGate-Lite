using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace LeaseGateLite.Contracts;

/// <summary>
/// Applies owner-only permissions across platforms: Windows NTFS ACLs (disabling inheritance and
/// granting FullControl solely to the current user SID) and POSIX <c>0700</c>/<c>0600</c> modes on Unix.
/// </summary>
public static class OwnerOnlyAcl
{
    private const UnixFileMode OwnerOnlyDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode OwnerOnlyFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static void EnsureOwnerOnlyDirectory(string directoryPath)
    {
        Directory.CreateDirectory(directoryPath);
        if (OperatingSystem.IsWindows())
        {
            ApplyWindowsDirectoryAcl(directoryPath);
        }
        else
        {
            TryApplyUnixMode(directoryPath, OwnerOnlyDirectoryMode);
        }
    }

    public static void ApplyOwnerOnlyFileAcl(string filePath)
    {
        if (OperatingSystem.IsWindows())
        {
            ApplyWindowsFileAcl(filePath);
        }
        else
        {
            TryApplyUnixMode(filePath, OwnerOnlyFileMode);
        }
    }

    public static void WriteOwnerOnlyFile(string filePath, string content)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            EnsureOwnerOnlyDirectory(directory);
        }

        var tempPath = Path.Combine(
            string.IsNullOrWhiteSpace(directory) ? "." : directory,
            $".{Path.GetFileName(filePath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            if (OperatingSystem.IsWindows())
            {
                // Create empty temp file and restrict its ACL before writing secret content.
                using (new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                }

                ApplyWindowsFileAcl(tempPath);
                File.WriteAllBytes(tempPath, bytes);
            }
            else
            {
                WriteUnixOwnerOnlyTempFile(tempPath, bytes);
            }

            MoveFileWithRetry(tempPath, filePath);
            ApplyOwnerOnlyFileAcl(filePath);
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

    private static void MoveFileWithRetry(string sourcePath, string destinationPath)
    {
        const int maxAttempts = 6;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && ex is UnauthorizedAccessException or IOException)
            {
                Thread.Sleep(attempt * 20);
            }
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static void TryApplyUnixMode(string path, UnixFileMode mode)
    {
        try
        {
            File.SetUnixFileMode(path, mode);
        }
        catch (PlatformNotSupportedException)
        {
            // Non-POSIX filesystem fallback
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static void WriteUnixOwnerOnlyTempFile(string tempPath, byte[] bytes)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = OwnerOnlyFileMode
        };

        using var stream = new FileStream(tempPath, options);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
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
