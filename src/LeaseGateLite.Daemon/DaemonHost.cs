using System.Text.Json.Serialization;
using LeaseGateLite.Contracts;
using Microsoft.AspNetCore.Http.Timeouts;

namespace LeaseGateLite.Daemon;

internal sealed record DaemonCliResult(bool Handled, int ExitCode, bool EnableSimulation);

internal sealed record DaemonHostOptions(
    bool EnableSimulation = false,
    bool RequireAuth = true,
    string? ListenUrl = null,
    string? TokenPath = null,
    string? RuntimeDirectory = null,
    ISystemMetrics? SystemMetrics = null,
    IAutostartService? AutostartService = null,
    string? EnvironmentName = null);

internal static class DaemonCliRouter
{
    internal static readonly HashSet<string> KnownFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--run",
        "--install-autostart",
        "--uninstall-autostart",
        "--status",
        "--enable-simulation",
        "--require-auth"
    };

    internal static DaemonCliResult TryHandleCliArgs(
        string[] args,
        TextWriter output,
        Func<bool, ServiceCommandResponse> setAutostart,
        Func<AutostartStatusResponse> getAutostartStatus,
        Func<bool> isRunningCheck)
    {
        var cliArgs = args
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var enableSimulation = cliArgs.Contains("--enable-simulation");

        if (cliArgs.Contains("--install-autostart"))
        {
            var result = setAutostart(true);
            output.WriteLine(result.Message);
            return new DaemonCliResult(Handled: true, ExitCode: result.Success ? 0 : 1, EnableSimulation: enableSimulation);
        }

        if (cliArgs.Contains("--uninstall-autostart"))
        {
            var result = setAutostart(false);
            output.WriteLine(result.Message);
            return new DaemonCliResult(Handled: true, ExitCode: result.Success ? 0 : 1, EnableSimulation: enableSimulation);
        }

        if (cliArgs.Contains("--status"))
        {
            var autostart = getAutostartStatus();
            var running = isRunningCheck();

            output.WriteLine($"running={running}");
            output.WriteLine($"autostartSupported={autostart.Supported}");
            output.WriteLine($"autostartEnabled={autostart.Enabled}");
            output.WriteLine($"autostartMechanism={autostart.Mechanism}");
            output.WriteLine($"autostartCommand={autostart.Command}");
            return new DaemonCliResult(Handled: true, ExitCode: 0, EnableSimulation: enableSimulation);
        }

        if (cliArgs.Count > 0 && cliArgs.Any(a => !KnownFlags.Contains(a)))
        {
            output.WriteLine("Unknown flag. Supported: --run, --install-autostart, --uninstall-autostart, --status, --enable-simulation, --require-auth");
            return new DaemonCliResult(Handled: true, ExitCode: 1, EnableSimulation: enableSimulation);
        }

        return new DaemonCliResult(Handled: false, ExitCode: 0, EnableSimulation: enableSimulation);
    }
}

internal static class DaemonAppBuilder
{
    internal const long MaxRequestBodyBytes = 64 * 1024;

    internal static WebApplication BuildApp(string[] args, DaemonHostOptions options)
    {
        var builder = string.IsNullOrWhiteSpace(options.EnvironmentName)
            ? WebApplication.CreateBuilder(args)
            : WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = args,
                EnvironmentName = options.EnvironmentName
            });

        builder.Services.AddOpenApi();
        builder.Services.ConfigureHttpJsonOptions(jsonOptions =>
        {
            jsonOptions.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });
        builder.Services.AddRequestTimeouts(timeoutOptions =>
        {
            timeoutOptions.DefaultPolicy = new RequestTimeoutPolicy
            {
                Timeout = TimeSpan.FromSeconds(5)
            };
        });

        builder.Services.AddSingleton<IAutostartService>(
            options.AutostartService ?? new DefaultAutostartService());

        if (options.SystemMetrics is not null || !string.IsNullOrWhiteSpace(options.RuntimeDirectory))
        {
            builder.Services.AddSingleton(_ => new DaemonState(
                options.SystemMetrics,
                options.RuntimeDirectory ?? string.Empty));
        }
        else
        {
            builder.Services.AddSingleton<DaemonState>();
        }

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MaxRequestBodySize = MaxRequestBodyBytes;
        });

        var listenUrl = string.IsNullOrWhiteSpace(options.ListenUrl)
            ? "http://localhost:5177"
            : options.ListenUrl;
        builder.WebHost.UseUrls(listenUrl);

        var app = builder.Build();

        var daemon = app.Services.GetRequiredService<DaemonState>();
        var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Register(daemon.NotifyHostStopping);

        if (app.Environment.IsDevelopment())
        {
            app.MapOpenApi();
        }

        app.UseRequestTimeouts();

        var (authToken, tokenPath) = DaemonTokenStore.LoadOrCreateToken(options.TokenPath);
        Console.WriteLine($"auth token file: {tokenPath}");

        app.UseMiddleware<DaemonSecurityMiddleware>(authToken, options.RequireAuth);

        MapEndpoints(app, options.EnableSimulation);

        return app;
    }

    internal static void MapEndpoints(WebApplication app, bool enableSimulation)
    {
        app.MapGet("/status", async (DaemonState daemon, HttpContext httpContext) =>
            Results.Ok(await daemon.GetStatusAsync(httpContext.RequestAborted).ConfigureAwait(false)));

        app.MapGet("/config", (DaemonState daemon) => Results.Ok(daemon.GetConfig()));

        app.MapGet("/config/defaults", (DaemonState daemon) => Results.Ok(daemon.GetDefaults()));

        app.MapPost("/config", async (LiteConfig config, DaemonState daemon, HttpContext httpContext) =>
        {
            var result = await daemon.ApplyConfigAsync(config, httpContext.RequestAborted).ConfigureAwait(false);
            return result.Success ? Results.Ok(result) : Results.BadRequest(result);
        });

        app.MapPost("/config/reset", async (bool? apply, DaemonState daemon, HttpContext httpContext) =>
            Results.Ok(await daemon.ResetConfigAsync(apply ?? false, httpContext.RequestAborted).ConfigureAwait(false)));

        app.MapPost("/service/start", (DaemonState daemon) => Results.Ok(daemon.Start()));

        app.MapPost("/service/stop", (DaemonState daemon) => Results.Ok(daemon.Stop()));

        app.MapPost("/service/restart", (DaemonState daemon) => Results.Ok(daemon.Restart()));
        app.MapPost("/service/pause-background", (bool? paused, DaemonState daemon) => Results.Ok(daemon.SetBackgroundPause(paused ?? true)));

        app.MapPost("/service/exit", (DaemonState daemon, IHostApplicationLifetime hostLifetime) =>
        {
            daemon.NotifyHostStopping();
            hostLifetime.StopApplication();
            return Results.Ok(new ServiceCommandResponse { Success = true, Message = "daemon exiting" });
        });

        app.MapGet("/autostart/status", (IAutostartService autostart) => Results.Ok(autostart.GetStatus()));

        app.MapPost("/autostart", (AutostartUpdateRequest request, IAutostartService autostart) =>
        {
            var result = autostart.SetEnabled(request.Enabled);
            return result.Success ? Results.Ok(result) : Results.BadRequest(result);
        });

        app.MapGet("/notifications", (DaemonState daemon) => Results.Ok(daemon.GetNotificationsSettings()));

        app.MapPost("/notifications", async (NotificationsUpdateRequest request, DaemonState daemon, HttpContext httpContext) =>
        {
            var result = await daemon.SetNotificationsEnabledAsync(request.Enabled, httpContext.RequestAborted).ConfigureAwait(false);
            return result.Success ? Results.Ok(result) : Results.BadRequest(result);
        });

        app.MapPost("/diagnostics/export", async (bool? includePaths, bool? includeVerbose, DaemonState daemon, HttpContext httpContext) =>
            Results.Ok(await daemon.ExportDiagnosticsAsync(includePaths ?? false, includeVerbose ?? false, httpContext.RequestAborted).ConfigureAwait(false)));
        app.MapGet("/diagnostics/preview", (bool? includePaths, bool? includeVerbose, DaemonState daemon) =>
            Results.Ok(daemon.GetDiagnosticsPreview(includePaths ?? false, includeVerbose ?? false)));

        app.MapGet("/events/tail", (int? n, DaemonState daemon) => Results.Ok(daemon.GetEvents(n ?? 200)));

        app.MapGet("/events/stream", async (long? sinceId, int? timeoutMs, DaemonState daemon, HttpContext httpContext) =>
            Results.Ok(await daemon.WaitForEventsAsync(sinceId ?? 0, timeoutMs ?? DaemonState.DefaultEventStreamTimeoutMs, httpContext.RequestAborted)));

        app.MapGet("/presets", (DaemonState daemon) => Results.Ok(daemon.GetPresets()));

        app.MapPost("/preset/preview", (PresetApplyRequest request, DaemonState daemon) =>
            Results.Ok(daemon.PreviewPreset(request.Name)));

        app.MapPost("/preset/apply", async (PresetApplyRequest request, DaemonState daemon, HttpContext httpContext) =>
        {
            var result = await daemon.ApplyPresetAsync(request.Name, httpContext.RequestAborted).ConfigureAwait(false);
            return result.Success ? Results.Ok(result) : Results.BadRequest(result);
        });

        app.MapGet("/profiles", (DaemonState daemon) => Results.Ok(daemon.GetProfiles()));

        app.MapPost("/profiles/apply", (SetAppProfileRequest request, DaemonState daemon) =>
        {
            var result = daemon.SetAppProfile(request);
            return result.Success ? Results.Ok(result) : Results.BadRequest(result);
        });

        if (enableSimulation || app.Environment.IsDevelopment())
        {
            app.MapPost("/simulate/pressure", (SimulatePressureRequest request, DaemonState daemon) =>
                Results.Ok(daemon.SetPressureMode(request.Mode)));

            app.MapPost("/simulate/flood", (SimulateFloodRequest request, DaemonState daemon) =>
                Results.Ok(daemon.SimulateFlood(request)));
        }
    }
}
