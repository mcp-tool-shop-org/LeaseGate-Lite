using LeaseGateLite.Daemon;

const string MutexName = "Local\\LeaseGateLite.Daemon.Singleton";

var cliOutcome = DaemonCliRouter.TryHandleCliArgs(
    args,
    Console.Out,
    AutostartManager.SetEnabled,
    AutostartManager.GetStatus,
    () =>
    {
        var exists = Mutex.TryOpenExisting(MutexName, out var existing);
        existing?.Dispose();
        return exists;
    });

if (cliOutcome.Handled)
{
    return cliOutcome.ExitCode;
}

using var singleInstance = new SingleInstanceGuard(MutexName);
if (!singleInstance.Acquired)
{
    Console.WriteLine("daemon already running; refusing second instance");
    return 0;
}

var app = DaemonAppBuilder.BuildApp(
    args,
    new DaemonHostOptions(EnableSimulation: cliOutcome.EnableSimulation));

app.Run();
return 0;
