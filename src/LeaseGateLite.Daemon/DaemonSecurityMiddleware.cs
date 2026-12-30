using System.Security.Cryptography;
using System.Text;
using LeaseGateLite.Contracts;

namespace LeaseGateLite.Daemon;

/// <summary>
/// Loopback host validation, browser cross-origin header filtering, and constant-time
/// token comparison helpers for the local daemon HTTP boundary.
/// </summary>
internal static class DaemonAuthValidator
{
    public const string AuthHeaderName = DaemonAuthHandler.AuthHeaderName;

    public static bool IsAllowedLoopbackHost(HostString host)
    {
        if (!host.HasValue || string.IsNullOrWhiteSpace(host.Host))
        {
            return false;
        }

        var hostname = host.Host.Trim();
        return string.Equals(hostname, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(hostname, "127.0.0.1", StringComparison.Ordinal)
            || string.Equals(hostname, "[::1]", StringComparison.Ordinal)
            || string.Equals(hostname, "::1", StringComparison.Ordinal);
    }

    public static bool HasForbiddenBrowserHeaders(IHeaderDictionary headers)
    {
        return HasNonEmptyHeader(headers, "Origin")
            || HasNonEmptyHeader(headers, "Referer")
            || HasNonEmptyHeader(headers, "Sec-Fetch-Site");
    }

    public static bool ValidateToken(string? providedToken, string expectedToken)
    {
        if (string.IsNullOrEmpty(providedToken) || string.IsNullOrEmpty(expectedToken))
        {
            return false;
        }

        ReadOnlySpan<byte> providedBytes = Encoding.UTF8.GetBytes(providedToken);
        ReadOnlySpan<byte> expectedBytes = Encoding.UTF8.GetBytes(expectedToken);

        if (providedBytes.Length != expectedBytes.Length)
        {
            _ = CryptographicOperations.FixedTimeEquals(expectedBytes, expectedBytes);
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }

    private static bool HasNonEmptyHeader(IHeaderDictionary headers, string headerName)
    {
        if (!headers.TryGetValue(headerName, out var values))
        {
            return false;
        }

        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Creates or loads the daemon authentication token file with owner-only Windows NTFS ACLs.
/// </summary>
internal static class DaemonTokenStore
{
    public static (string Token, string TokenPath) LoadOrCreateToken(string? tokenPath = null)
    {
        var resolvedPath = string.IsNullOrWhiteSpace(tokenPath)
            ? DaemonAuthTokenLoader.DefaultTokenPath
            : tokenPath;

        var parentDir = Path.GetDirectoryName(resolvedPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            OwnerOnlyAcl.EnsureOwnerOnlyDirectory(parentDir);
        }

        string? token = null;
        if (File.Exists(resolvedPath))
        {
            token = File.ReadAllText(resolvedPath).Trim();
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            OwnerOnlyAcl.WriteOwnerOnlyFile(resolvedPath, token);
        }
        else
        {
            OwnerOnlyAcl.ApplyOwnerOnlyFileAcl(resolvedPath);
        }

        return (token, resolvedPath);
    }
}

/// <summary>
/// Enforces loopback-only Host headers (HTTP 400), rejects browser cross-origin headers (HTTP 403),
/// validates <c>X-Auth-Token</c> in constant time (HTTP 401), and registers authenticated clients.
/// </summary>
internal sealed class DaemonSecurityMiddleware
{
    private readonly RequestDelegate _next;
    private readonly string? _authToken;
    private readonly bool _requireAuth;

    public DaemonSecurityMiddleware(RequestDelegate next, string? authToken, bool requireAuth = true)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _authToken = authToken;
        _requireAuth = requireAuth;
    }

    public async Task InvokeAsync(HttpContext context, DaemonState daemonState)
    {
        if (!DaemonAuthValidator.IsAllowedLoopbackHost(context.Request.Host))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "invalid or non-loopback Host header" });
            return;
        }

        if (DaemonAuthValidator.HasForbiddenBrowserHeaders(context.Request.Headers))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "browser cross-origin requests are not permitted" });
            return;
        }

        if (_requireAuth)
        {
            var provided = context.Request.Headers[DaemonAuthValidator.AuthHeaderName].ToString();
            if (string.IsNullOrEmpty(_authToken) || !DaemonAuthValidator.ValidateToken(provided, _authToken))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { error = "missing or invalid X-Auth-Token header" });
                return;
            }
        }

        var clientAppId = context.Request.Headers["X-Client-AppId"].ToString();
        var processName = context.Request.Headers["X-Process-Name"].ToString();
        var signature = context.Request.Headers["X-Client-Signature"].ToString();
        daemonState.RegisterClient(clientAppId, processName, signature);

        await _next(context);
    }
}
