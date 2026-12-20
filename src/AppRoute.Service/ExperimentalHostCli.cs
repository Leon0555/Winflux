using System.Globalization;

namespace AppRoute.Service;

public static class ExperimentalHostCli
{
    internal sealed record Arguments(string ConfigPath, int? DurationSeconds);

    internal static bool TryParseArguments(string[] args, out Arguments? parsed)
    {
        parsed = null;
        if (args.Length is not (2 or 4) || args[0] != "--experimental-ipv4-host")
            return false;
        string path = args[1];
        if (string.IsNullOrWhiteSpace(path) || path.Length < 3 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] != '\\' || !Path.IsPathFullyQualified(path))
            return false;
        int? duration = null;
        if (args.Length == 4)
        {
            if (args[2] != "--experimental-duration-seconds" ||
                !int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) ||
                seconds is < 1 or > 600 || args[3] != seconds.ToString(CultureInfo.InvariantCulture))
                return false;
            duration = seconds;
        }
        parsed = new(path, duration);
        return true;
    }

    internal static CancellationTokenSource CreateStopSource(int? seconds)
    {
        var source = new CancellationTokenSource();
        if (seconds is { } duration)
            source.CancelAfter(TimeSpan.FromSeconds(duration));
        return source;
    }

    public static async Task<int> RunAsync(string[] args)
    {
        if (!TryParseArguments(args, out var parsed))
        {
            Console.Error.WriteLine("Usage: Winflux (AppRoute.Service) --experimental-ipv4-host <absolute-local-config.json> [--experimental-duration-seconds <1..600>]");
            return 2;
        }
        string path = parsed!.ConfigPath;
        // Start before preparation/Ready: expiration is latched even during synchronous startup work.
        using var stop = CreateStopSource(parsed.DurationSeconds);
        ConsoleCancelEventHandler handler = (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += handler;
        int exit = 0;
        try
        {
            // Reject ordinary administrator/UI use before native preparation or device creation.
            DriverDeviceAuthorization.AssertCurrent(true);
            if (!string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Configuration must be a local canonical regular file.");
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is 0 or > WireProtocol.MaximumFrame)
                throw new InvalidDataException("Configuration file exceeds bound.");
            byte[] bytes = new byte[checked((int)file.Length)];
            file.ReadExactly(bytes);
            var plan = ExperimentalHostConfiguration.Parse(bytes).Prepare();
            stop.Token.ThrowIfCancellationRequested();
            var host = new ExperimentalIpv4Host(plan, () => WindowsExperimentalDriverDevice.OpenForIsolatedTesting(true));
            exit = await RunHostAsync(host, stop.Token, Console.Out, Console.Error);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            Console.WriteLine("Winflux experimental duration/stop requested during preparation; host was not started.");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Console.Error.WriteLine($"Winflux experimental host unavailable: {e.GetType().Name}: {e.Message}");
            exit = 1;
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
        return exit;
    }

    // Internal seam runs the same lifecycle with no new public API; tests supply an actual host
    // with fake control. Canceling the readiness wait never cancels/reclaims native control work.
    internal static async Task<int> RunHostAsync(ExperimentalIpv4Host host, CancellationToken stop, TextWriter output, TextWriter error)
    {
        int exit = 0;
        using var registration = stop.Register(host.RequestStop); // Before Start, including already-expired duration.
        host.Start();
        try
        {
            await host.Ready.WaitAsync(stop);
            stop.ThrowIfCancellationRequested();
            output.WriteLine("Winflux experimental IPv4 TCP/SOCKS5 revision 1 read back; relay gate open. Production backend/lock remain Unavailable. No persistent lock, UDP relay, DNS attribution or private bypass.");
            Task finished = await Task.WhenAny(Task.Delay(Timeout.Infinite, stop), host.Completion);
            if (finished == host.Completion)
                await finished;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            output.WriteLine("Winflux experimental duration/stop requested; closing host sockets and awaiting control cleanup.");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            error.WriteLine($"Winflux experimental host unavailable: {e.GetType().Name}: {e.Message}");
            exit = 1;
        }
        finally
        {
            host.RequestStop();
            if (await Task.WhenAny(host.Completion, Task.Delay(TimeSpan.FromSeconds(10))) != host.Completion)
            {
                exit = 1;
                error.WriteLine("Winflux control/task shutdown is still pending and uncertain after 10 seconds. Original process/task/handle retained; independent supervisor/operator escalation required. Do not automatically restart.");
            }
            // A duration/deadline is not kernel-call cancellation: retain the original process and task.
            try
            {
                await host.Completion;
            }
            catch (Exception e)
            {
                error.WriteLine($"Winflux experiment shutdown: {e.Message}");
                exit = 1;
            }
            _ = host.Ready.Exception; // Observe a readiness fault arriving after cancellation of its managed wait.
        }
        return exit;
    }
}
