namespace LeaseGateLite.Contracts;

/// <summary>
/// Loads and caches the local daemon authentication token from disk,
/// supporting on-demand reload after token rotation or daemon restart.
/// </summary>
public sealed class DaemonAuthTokenLoader
{
    public static string DefaultTokenPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LeaseGateLite",
        "daemon.token");

    private readonly object _lock = new();
    private readonly string _tokenPath;
    private string? _cachedToken;

    public DaemonAuthTokenLoader(string? tokenPath = null)
    {
        _tokenPath = string.IsNullOrWhiteSpace(tokenPath) ? DefaultTokenPath : tokenPath;
    }

    public string TokenPath => _tokenPath;

    public string? GetToken(bool forceReload = false)
    {
        lock (_lock)
        {
            if (!forceReload && !string.IsNullOrWhiteSpace(_cachedToken))
            {
                return _cachedToken;
            }

            try
            {
                if (!File.Exists(_tokenPath))
                {
                    _cachedToken = null;
                    return null;
                }

                var raw = File.ReadAllText(_tokenPath).Trim();
                _cachedToken = string.IsNullOrWhiteSpace(raw) ? null : raw;
                return _cachedToken;
            }
            catch
            {
                return _cachedToken;
            }
        }
    }

    public void Invalidate()
    {
        lock (_lock)
        {
            _cachedToken = null;
        }
    }
}
