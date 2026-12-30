using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using Microsoft.Win32;
using LeaseGateLite.Contracts;

namespace LeaseGateLite.Daemon;

public interface IAutostartService
{
    AutostartStatusResponse GetStatus();
    ServiceCommandResponse SetEnabled(bool enabled);
}

internal interface IAutostartRegistryStore
{
    string? GetValue(string keyPath, string valueName);
    bool SetValue(string keyPath, string valueName, string value);
    bool DeleteValue(string keyPath, string valueName);
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsRegistryAutostartStore : IAutostartRegistryStore
{
    public string? GetValue(string keyPath, string valueName)
    {
        using var key = Registry.CurrentUser.OpenSubKey(keyPath);
        return key?.GetValue(valueName) as string;
    }

    public bool SetValue(string keyPath, string valueName, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(keyPath);
        if (key is null)
        {
            return false;
        }

        key.SetValue(valueName, value);
        return true;
    }

    public bool DeleteValue(string keyPath, string valueName)
    {
        using var key = Registry.CurrentUser.CreateSubKey(keyPath);
        if (key is null)
        {
            return false;
        }

        key.DeleteValue(valueName, false);
        return true;
    }
}

internal sealed class DefaultAutostartService : IAutostartService
{
    public AutostartStatusResponse GetStatus() => AutostartManager.GetStatus();
    public ServiceCommandResponse SetEnabled(bool enabled) => AutostartManager.SetEnabled(enabled);
}

public static class AutostartManager
{
    internal const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string ValueName = "LeaseGateLite.Daemon";

    public static AutostartStatusResponse GetStatus()
    {
        if (!OperatingSystem.IsWindows())
        {
            return BuildUnsupportedStatus();
        }

        return GetStatusCore(true, new WindowsRegistryAutostartStore(), BuildLaunchCommand);
    }

    public static ServiceCommandResponse SetEnabled(bool enabled)
    {
        if (!OperatingSystem.IsWindows())
        {
            return BuildUnsupportedCommandResponse();
        }

        return SetEnabledCore(enabled, true, new WindowsRegistryAutostartStore(), BuildLaunchCommand);
    }

    public static string BuildLaunchCommand()
    {
        using var currentProcess = Process.GetCurrentProcess();
        var processPath = currentProcess.MainModule?.FileName ?? Environment.ProcessPath ?? string.Empty;
        var entryAssemblyPath = Assembly.GetEntryAssembly()?.Location ?? string.Empty;
        return FormatLaunchCommand(processPath, entryAssemblyPath);
    }

    internal static string FormatLaunchCommand(string? processPath, string? entryAssemblyPath)
    {
        var trimmedProcess = processPath?.Trim() ?? string.Empty;
        var trimmedAssembly = entryAssemblyPath?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(trimmedProcess))
        {
            return string.Empty;
        }

        if (IsDotnetHost(trimmedProcess))
        {
            if (string.IsNullOrWhiteSpace(trimmedAssembly) || IsDotnetHost(trimmedAssembly))
            {
                return string.Empty;
            }

            return $"\"{trimmedProcess}\" \"{trimmedAssembly}\" --run --require-auth";
        }

        return $"\"{trimmedProcess}\" --run --require-auth";
    }

    internal static AutostartStatusResponse GetStatusCore(
        bool isWindows,
        IAutostartRegistryStore registryStore,
        Func<string> commandFactory)
    {
        if (!isWindows)
        {
            return BuildUnsupportedStatus();
        }

        var command = commandFactory();
        var current = registryStore.GetValue(RunKeyPath, ValueName);

        return new AutostartStatusResponse
        {
            Supported = true,
            Enabled = !string.IsNullOrWhiteSpace(current),
            Mechanism = "registry-run",
            Command = command,
            Message = string.IsNullOrWhiteSpace(current) ? "autostart disabled" : "autostart enabled"
        };
    }

    internal static ServiceCommandResponse SetEnabledCore(
        bool enabled,
        bool isWindows,
        IAutostartRegistryStore registryStore,
        Func<string> commandFactory)
    {
        if (!isWindows)
        {
            return BuildUnsupportedCommandResponse();
        }

        if (enabled)
        {
            var command = commandFactory();
            if (string.IsNullOrWhiteSpace(command))
            {
                return new ServiceCommandResponse
                {
                    Success = false,
                    Message = "unable to resolve daemon launch command"
                };
            }

            if (!registryStore.SetValue(RunKeyPath, ValueName, command))
            {
                return new ServiceCommandResponse
                {
                    Success = false,
                    Message = "unable to open HKCU run key"
                };
            }

            return new ServiceCommandResponse { Success = true, Message = "autostart enabled" };
        }

        if (!registryStore.DeleteValue(RunKeyPath, ValueName))
        {
            return new ServiceCommandResponse
            {
                Success = false,
                Message = "unable to open HKCU run key"
            };
        }

        return new ServiceCommandResponse { Success = true, Message = "autostart disabled" };
    }

    private static bool IsDotnetHost(string path)
    {
        var fileName = Path.GetFileName(path.Replace('\\', '/'));
        return string.Equals(fileName, "dotnet.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "dotnet", StringComparison.OrdinalIgnoreCase);
    }

    private static AutostartStatusResponse BuildUnsupportedStatus()
    {
        return new AutostartStatusResponse
        {
            Supported = false,
            Enabled = false,
            Mechanism = "none",
            Message = "autostart is only supported on Windows"
        };
    }

    private static ServiceCommandResponse BuildUnsupportedCommandResponse()
    {
        return new ServiceCommandResponse
        {
            Success = false,
            Message = "autostart is only supported on Windows"
        };
    }
}
