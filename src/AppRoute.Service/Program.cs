using System.Security.Principal;
using AppRoute.Service;

if (args.Length != 0 && args[0] == DailyClosedRestoreCli.Mode)
{
    Environment.ExitCode = DailyClosedRestoreCli.Run(args);
    return;
}

if (args.Length != 0 && args[0] == DailyMaintenanceConfigurationCli.Mode)
{
    Environment.ExitCode = DailyMaintenanceConfigurationCli.Run(args);
    return;
}

if (args.Length != 0 && args[0] == DailyMigrationCli.Mode)
{
    Environment.ExitCode = DailyMigrationCli.Run(args);
    return;
}

if (args.Length != 0 && args[0] is ExperimentalQuiescence.DailyMode or ExperimentalQuiescence.DailyDisabledMode or ExperimentalQuiescence.DailyRetiredMode)
{
    Environment.ExitCode = await ExperimentalQuiescence.RunDailyAsync(args);
    return;
}

if (args.Length != 0 && args[0] == ExperimentalQuiescence.Mode)
{
    Environment.ExitCode = await ExperimentalQuiescence.RunAsync(args);
    return;
}
if (args.Length != 0 && args[0] == ExperimentalQuiescence.DisabledMode)
{
    Environment.ExitCode = await ExperimentalQuiescence.RunDisabledAsync(args);
    return;
}
if (args.Length != 0 && args[0] == ExperimentalQuiescence.RetiredMode)
{
    Environment.ExitCode = await ExperimentalQuiescence.RunRetiredAsync(args);
    return;
}

if (args is [BrokerInstallation.ServiceMode, var installConfig])
{
    ExperimentalBrokerScm.Run(installConfig);
    return;
}
if (args is [DailyModes.Service, var dailyConfig])
{
#if WINFLUX_ATTRIBUTED
    ExperimentalBrokerScm.Run(dailyConfig,true,(install,store,recent)=>
        DailyAttributedRuntime.CreateAttributed(store,install.OwnerSid,recent));
#else
    ExperimentalBrokerScm.Run(dailyConfig, true);
#endif
    return;
}
if (args is [DailyModes.Worker, var dailyRun])
{
    try
    {
        Environment.ExitCode = await ManagedExperimentalWorker.RunDailyAsync(dailyRun);
    }
    catch (Exception)
    {
        Environment.ExitCode = 1;
    }
    return;
}
if (args is [BrokerInstallation.WorkerMode, var privateRun])
{
    try
    {
        Environment.ExitCode = await ManagedExperimentalWorker.RunAsync(privateRun);
    }
    catch (Exception)
    {
        Environment.ExitCode = 1;
    }
    return;
}

if (args.Length != 0 && args[0] == "--experimental-ipv4-host")
{
    Environment.ExitCode = await ExperimentalHostCli.RunAsync(args);
    return;
}

if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows only.");
using var identity = WindowsIdentity.GetCurrent();
string sid = identity.User?.Value ?? throw new InvalidOperationException("Owner SID unavailable.");
string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AppRoute", "Development");
if (args.Length != 0)
{
    if (args.Length != 2 || args[0] != "--data-directory" || !Path.IsPathFullyQualified(args[1]))
    {
        Console.Error.WriteLine("Usage: AppRoute.Service [--data-directory <absolute-path>]");
        Environment.ExitCode = 2;
        return;
    }
    try
    {
        data = Path.GetFullPath(args[1]);
    }
    catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
    {
        Console.Error.WriteLine("Invalid data directory.");
        Environment.ExitCode = 2;
        return;
    }
    if (string.Equals(data.TrimEnd(Path.DirectorySeparatorChar), Path.GetPathRoot(data)?.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine("Data directory must be a dedicated subdirectory.");
        Environment.ExitCode = 2;
        return;
    }
}
LocalSecurity.SecureDirectory(data, sid);
var store = new ConfigurationStore(Path.Combine(data, "workspace.db"));
var host = new LocalPipeHost(new ControlService(store, sid), sid);
using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdown.Cancel();
};
Console.WriteLine($"Development control service: {host.PipeName}; network backend UNAVAILABLE; protocol 1.0.");
try
{
    await host.RunAsync(shutdown.Token);
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
