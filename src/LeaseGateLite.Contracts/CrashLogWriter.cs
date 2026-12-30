using System.Globalization;

namespace LeaseGateLite.Contracts;

/// <summary>
/// Best-effort crash log writer with owner-only Windows ACLs, sensitive-data redaction,
/// and single-file <c>.old</c> size rotation. Never throws from crash handlers.
/// </summary>
public sealed class CrashLogWriter
{
    public const long DefaultMaxFileBytes = 512 * 1024; // 512 KB

    public static string DefaultLogDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LeaseGateLite",
        "logs");

    private readonly object _lock = new();
    private readonly string _logDirectory;
    private readonly long _maxFileBytes;
    private bool _directoryInitialized;

    public CrashLogWriter(string? logDirectory = null, long maxFileBytes = DefaultMaxFileBytes)
    {
        _logDirectory = string.IsNullOrWhiteSpace(logDirectory) ? DefaultLogDirectory : logDirectory;
        _maxFileBytes = Math.Max(1024, maxFileBytes);
    }

    public string LogDirectory => _logDirectory;

    public bool EnsureSecureDirectory()
    {
        lock (_lock)
        {
            return EnsureSecureDirectoryLocked();
        }
    }

    public void Append(string fileName, string category, string? rawMessage)
    {
        try
        {
            var sanitized = SensitiveDataRedactor.RedactSensitiveText(rawMessage, includePaths: false);
            var timestamp = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            var line = $"{timestamp} {category}: {sanitized}{Environment.NewLine}";

            lock (_lock)
            {
                EnsureSecureDirectoryLocked();

                var path = Path.Combine(_logDirectory, fileName);
                RotateIfNeededLocked(path, System.Text.Encoding.UTF8.GetByteCount(line));
                File.AppendAllText(path, line);
            }
        }
        catch
        {
            // Crash logging is strictly best-effort and must never throw.
        }
    }

    private bool EnsureSecureDirectoryLocked()
    {
        if (_directoryInitialized && Directory.Exists(_logDirectory))
        {
            return true;
        }

        try
        {
            OwnerOnlyAcl.EnsureOwnerOnlyDirectory(_logDirectory);
            _directoryInitialized = true;
            return true;
        }
        catch
        {
            try
            {
                Directory.CreateDirectory(_logDirectory);
                _directoryInitialized = true;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    private void RotateIfNeededLocked(string path, int incomingBytes)
    {
        var info = new FileInfo(path);
        if (!info.Exists || (info.Length < _maxFileBytes && info.Length + incomingBytes <= _maxFileBytes))
        {
            return;
        }

        var rotatedPath = path + ".old";
        File.Move(path, rotatedPath, overwrite: true);
    }
}
