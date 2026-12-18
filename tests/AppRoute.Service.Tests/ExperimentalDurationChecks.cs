using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using AppRoute.Contracts;
using AppRoute.Service;

internal static class ExperimentalDurationChecks
{
    public static async Task<int> RunAsync()
    {
        int passed = 0;
        void Check(bool value, string label) { if (!value) throw new Exception("FAILED: " + label); passed++; Console.WriteLine("PASS " + label); }
        const string path = @"C:\isolated tests\experiment.json";
        Check(ExperimentalHostCli.TryParseArguments(["--experimental-ipv4-host", path], out var original) && original is { DurationSeconds: null, ConfigPath: path }, "original two-argument CLI remains unbounded");
        foreach (int seconds in new[] { 1, 600 })
            Check(ExperimentalHostCli.TryParseArguments(["--experimental-ipv4-host", path, "--experimental-duration-seconds", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)], out var parsed) && parsed!.DurationSeconds == seconds, "duration accepts boundary " + seconds);
        foreach (string value in new[] { "0", "601", "-1", "+1", "1.0", " 1", "1 ", "1e2", "01", "١", "2147483648", "" })
            Check(!ExperimentalHostCli.TryParseArguments(["--experimental-ipv4-host", path, "--experimental-duration-seconds", value], out _), "duration rejects noncanonical/out-of-range value");
        foreach (string[] args in new string[][]
        {
            [], ["--experimental-ipv4-host"], ["--experimental-ipv4-host", "relative.json"],
            ["--experimental-ipv4-host", path, "--experimental-duration-seconds"],
            ["--experimental-ipv4-host", path, "--unknown", "1"],
            ["--experimental-ipv4-host", path, "--experimental-duration-seconds", "1", "--experimental-duration-seconds", "2"],
            ["--experimental-ipv4-host", path, "--experimental-ipv4-host", path],
            ["--experimental-duration-seconds", "1", "--experimental-ipv4-host", path]
        }) Check(!ExperimentalHostCli.TryParseArguments(args, out _), "CLI rejects incomplete/unknown/repeated arguments");

        var app = DriverApplicationId.FromNativeBlob(Encoding.Unicode.GetBytes(@"\device\harddiskvolume3\test.exe" + '\0'));
        var plan = new ExperimentalHostPlan([1, 1, 0, 0, 0, 0, 0, 5, 18, 0, 0, 0], [new(DriverRuleAction.Direct, app)],
            new Proxy { Id = Guid.NewGuid(), Name = "unused fake", Host = "127.0.0.1", Port = 1, Kind = ProxyKind.Socks5 });

        using (var stop = ExperimentalHostCli.CreateStopSource(1))
        {
            var fake = new Control(); var output = new Capture(); var error = new Capture();
            var host = new ExperimentalIpv4Host(plan, () => fake);
            Task<int> cli = ExperimentalHostCli.RunHostAsync(host, stop.Token, output, error);
            await host.Ready.WaitAsync(TimeSpan.FromSeconds(5));
            int result = await cli.WaitAsync(TimeSpan.FromSeconds(5));
            Check(result == 0 && stop.IsCancellationRequested && !host.RelayGateOpen && host.OpenSocketCount == 0 && fake.Disposed,
                "duration expiration cooperatively closes actual loopback listener and completes fake control cleanup");
            Check(fake.Commands.SequenceEqual(new[] { DriverCommand.Query, DriverCommand.Stage, DriverCommand.Activate, DriverCommand.Query, DriverCommand.Stop }),
                "bounded run issues exactly one known-state Stop after startup");
            Check(output.Lines.Any(s => s.StartsWith("Winflux", StringComparison.Ordinal)) && !error.Lines.Any(), "bounded successful CLI messages use Winflux without uncertain claim");
        }

        using (var stop = ExperimentalHostCli.CreateStopSource(null))
        {
            var fake = new Control(); var host = new ExperimentalIpv4Host(plan, () => fake);
            Task<int> cli = ExperimentalHostCli.RunHostAsync(host, stop.Token, new Capture(), new Capture());
            await host.Ready.WaitAsync(TimeSpan.FromSeconds(5));
            Check(!stop.IsCancellationRequested && !cli.IsCompleted && host.RelayGateOpen, "no duration waits for the existing manual cancellation path");
            stop.Cancel();
            Check(await cli.WaitAsync(TimeSpan.FromSeconds(5)) == 0 && fake.Disposed && host.OpenSocketCount == 0, "manual Ctrl+C-equivalent cancellation still completes cleanup");
        }

        using (var stop = ExperimentalHostCli.CreateStopSource(null))
        {
            stop.Cancel(); int opens = 0;
            var host = new ExperimentalIpv4Host(plan, () => { opens++; return new Control(); });
            int result = await ExperimentalHostCli.RunHostAsync(host, stop.Token, new Capture(), new Capture()).WaitAsync(TimeSpan.FromSeconds(5));
            Check(result == 0 && opens == 0 && host.OpenSocketCount == 0, "already-expired startup token stops before device factory");
        }

        // Real duration source fires while Ready is still pending. The test intentionally retains
        // the blocked fake through the production ten-second warning, then releases/observes it.
        using (var stop = ExperimentalHostCli.CreateStopSource(1))
        {
            var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var expiredRegistration = stop.Token.Register(() => expired.TrySetResult());
            var fake = new Control { BlockFirstQuery = true }; var output = new Capture(); var error = new Capture();
            var host = new ExperimentalIpv4Host(plan, () => fake, controlDeadline: TimeSpan.FromSeconds(30));
            Task<int> cli = ExperimentalHostCli.RunHostAsync(host, stop.Token, output, error);
            int completedExit;
            try
            {
                await fake.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await expired.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(!host.Ready.IsCompleted && !host.RelayGateOpen && host.OpenSocketCount == 0 && !cli.IsCompleted && !fake.Disposed,
                    "duration covers blocked startup: sockets close before Ready without releasing in-flight fake control");
                await error.Uncertain.Task.WaitAsync(TimeSpan.FromSeconds(12));
                Check(!cli.IsCompleted && !host.Completion.IsCompleted && !fake.Disposed && fake.Commands.Count == 1,
                    "after actual ten-second grace, CLI reports uncertain and retains original call/handle with no retry");
            }
            finally { fake.Release.Set(); host.RequestStop(); completedExit = await cli.WaitAsync(TimeSpan.FromSeconds(5)); }
            Check(completedExit == 1 && fake.Disposed && host.OpenSocketCount == 0,
                "released startup call is observed and fully cleaned; uncertain window retains nonzero exit status");
            Check(fake.Commands.SequenceEqual(new[] { DriverCommand.Query, DriverCommand.Stop }), "expired startup never stages/activates or guesses an active policy");
        }
        Console.WriteLine($"ALL {passed} DURATION CHECKS PASSED; device/control are fakes; only host loopback listeners used.");
        return passed;
    }

    private sealed class Capture : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public ConcurrentQueue<string> Lines { get; } = new();
        public TaskCompletionSource Uncertain { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void WriteLine(string? value)
        {
            if (value is null) return; Lines.Enqueue(value);
            if (value.Contains("uncertain after 10 seconds", StringComparison.Ordinal)) Uncertain.TrySetResult();
        }
    }

    private sealed class Control : IExperimentalDriverTransport
    {
        private ulong revision, staged;
        private ExperimentalDriverState state;
        public bool BlockFirstQuery { get; init; }
        public bool Disposed;
        public ConcurrentQueue<DriverCommand> Commands { get; } = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public DriverTransportResult Exchange(byte[] request)
        {
            var command = (DriverCommand)BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(12)); Commands.Enqueue(command);
            if (BlockFirstQuery && Commands.Count == 1) { Entered.TrySetResult(); Release.Wait(); }
            if (command == DriverCommand.Stage) { staged = 1; state = ExperimentalDriverState.Staged; }
            if (command == DriverCommand.Activate) { revision = 1; staged = 0; state = ExperimentalDriverState.Experimental; }
            if (command == DriverCommand.Stop) { staged = 0; state = ExperimentalDriverState.Stopped; }
            byte[] reply = new byte[72]; request.AsSpan(0, 48).CopyTo(reply);
            BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(8), 72); BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(40), 0);
            BinaryPrimitives.WriteUInt64LittleEndian(reply.AsSpan(32), revision); BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(52), (uint)state);
            BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(56), 3); BinaryPrimitives.WriteUInt64LittleEndian(reply.AsSpan(64), staged);
            return new(true, 0, reply, 72);
        }
        public void Dispose() => Disposed = true;
    }
}
