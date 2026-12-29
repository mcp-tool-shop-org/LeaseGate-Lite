using System.Net;

namespace LeaseGateLite.Contracts;

/// <summary>
/// Attaches the local daemon <c>X-Auth-Token</c> header to outgoing HTTP requests
/// and retries once after reloading the token from disk if the daemon responds with HTTP 401.
/// </summary>
public sealed class DaemonAuthHandler : DelegatingHandler
{
    public const string AuthHeaderName = "X-Auth-Token";

    private readonly DaemonAuthTokenLoader _tokenLoader;

    public DaemonAuthHandler()
        : this(new DaemonAuthTokenLoader())
    {
    }

    public DaemonAuthHandler(DaemonAuthTokenLoader tokenLoader)
    {
        _tokenLoader = tokenLoader ?? throw new ArgumentNullException(nameof(tokenLoader));
    }

    public DaemonAuthHandler(DaemonAuthTokenLoader tokenLoader, HttpMessageHandler innerHandler)
        : base(innerHandler)
    {
        _tokenLoader = tokenLoader ?? throw new ArgumentNullException(nameof(tokenLoader));
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var token = _tokenLoader.GetToken(forceReload: false);
        ApplyAuthHeader(request, token);

        byte[]? contentBytes = null;
        List<KeyValuePair<string, IEnumerable<string>>>? contentHeaders = null;
        if (request.Content is not null)
        {
            contentBytes = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            contentHeaders = request.Content.Headers.ToList();
        }

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        var reloadedToken = _tokenLoader.GetToken(forceReload: true);
        if (string.IsNullOrWhiteSpace(reloadedToken)
            || string.Equals(reloadedToken, token, StringComparison.Ordinal))
        {
            return response;
        }

        response.Dispose();

        using var retryRequest = CloneRequest(request, contentBytes, contentHeaders);
        ApplyAuthHeader(retryRequest, reloadedToken);
        return await base.SendAsync(retryRequest, cancellationToken).ConfigureAwait(false);
    }

    private static void ApplyAuthHeader(HttpRequestMessage request, string? token)
    {
        request.Headers.Remove(AuthHeaderName);
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.TryAddWithoutValidation(AuthHeaderName, token);
        }
    }

    private static HttpRequestMessage CloneRequest(
        HttpRequestMessage original,
        byte[]? contentBytes,
        List<KeyValuePair<string, IEnumerable<string>>>? contentHeaders)
    {
        var clone = new HttpRequestMessage(original.Method, original.RequestUri)
        {
            Version = original.Version,
            VersionPolicy = original.VersionPolicy
        };

        foreach (var header in original.Headers)
        {
            if (string.Equals(header.Key, AuthHeaderName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        foreach (var option in original.Options)
        {
            ((IDictionary<string, object?>)clone.Options)[option.Key] = option.Value;
        }

        if (contentBytes is not null)
        {
            var body = new ByteArrayContent(contentBytes);
            if (contentHeaders is not null)
            {
                foreach (var header in contentHeaders)
                {
                    body.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            clone.Content = body;
        }

        return clone;
    }
}
