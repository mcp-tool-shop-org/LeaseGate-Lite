using System.Globalization;
using System.Reflection;

namespace LeaseGateLite.Contracts;

/// <summary>
/// Resolves the shared semantic version baked into assembly metadata from <c>Directory.Build.props</c>.
/// </summary>
public static class DaemonVersionInfo
{
    public const string FallbackVersion = "1.0.1";

    public static string Current { get; } = ResolveVersion(typeof(DaemonVersionInfo).Assembly);

    public static string ResolveVersion(Assembly? assembly)
    {
        if (assembly is null)
        {
            return FallbackVersion;
        }

        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plusIndex = informational.IndexOf('+', StringComparison.Ordinal);
            var trimmed = plusIndex >= 0 ? informational[..plusIndex] : informational;
            if (!string.IsNullOrWhiteSpace(trimmed))
            {
                return trimmed.Trim();
            }
        }

        var version = assembly.GetName().Version;
        if (version is not null)
        {
            var build = version.Build >= 0 ? version.Build : 0;
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{version.Major}.{version.Minor}.{build}");
        }

        return FallbackVersion;
    }
}
