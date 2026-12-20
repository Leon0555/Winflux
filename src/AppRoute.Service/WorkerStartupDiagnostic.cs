using System.ComponentModel;
using System.Text;
using System.Text.Json;

namespace AppRoute.Service;

internal enum WorkerStartupPhase
{
    Preparation, ApplicationIdentity, DeviceOpen, InitialQuery, Stage, Activate, ActivationReadback, ProcessIdentity
}
internal sealed record WorkerStartupFailure(string Schema, string Phase, string Error, int HResult, int? Win32Error, uint? OperationStatus);

// Same fixed-label/numeric-only approach as QuiescenceTrace. One failure, no exception text/history.
internal sealed class WorkerStartupDiagnostic
{
    private WorkerStartupFailure? first;
    private int active;
    internal WorkerStartupFailure? Failure => Volatile.Read(ref first);
    internal T Run<T>(WorkerStartupPhase phase, Func<T> action)
    {
        Volatile.Write(ref active, (int)phase);
        try
        {
            return action();
        }
        catch (Exception error)
        {
            Capture(error);
            throw;
        }
    }
    internal void Capture(Exception error)
    {
        string kind = error switch
        {
            DriverOperationException => "DriverOperation",
            DriverOutcomeUnknownException => "DriverOutcomeUnknown",
            Win32Exception => "Win32",
            UnauthorizedAccessException => "Access",
            InvalidDataException => "Data",
            TimeoutException => "Timeout",
            OperationCanceledException => "Canceled",
            IOException => "Io",
            _ => "Other"
        };
        // Only inspect one known wrapper; never walk/serialize arbitrary exception chains.
        Exception numeric = error is DriverOutcomeUnknownException && error.InnerException is { } inner ? inner : error;
        var phase = (WorkerStartupPhase)Volatile.Read(ref active);
        var value = new WorkerStartupFailure("Winflux.WorkerStartupFailure.v1", phase.ToString(), kind, error.HResult,
            numeric is Win32Exception w ? w.NativeErrorCode : null,
            numeric is DriverOperationException operation ? operation.Reply.OperationStatus : null);
        Interlocked.CompareExchange(ref first, value, null);
    }
    internal static void Validate(WorkerStartupFailure value)
    {
        if (value.Schema != "Winflux.WorkerStartupFailure.v1" || !Enum.TryParse<WorkerStartupPhase>(value.Phase, out var phase) || !Enum.IsDefined(phase) || phase.ToString() != value.Phase ||
            value.Error is not ("DriverOperation" or "DriverOutcomeUnknown" or "Win32" or "Access" or "Data" or "Timeout" or "Canceled" or "Io" or "Other"))
            throw new InvalidDataException("Invalid private startup diagnostic.");
    }
    internal static void Preserve(string runPath, Guid run, WorkerStartupFailure value)
    {
        string expected = Path.Combine(BrokerInstallation.ExpectedRoot, "runtime", $"run-{run:D}.json");
        if (run == Guid.Empty || !string.Equals(runPath, expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Only original fixed run file may retain diagnostics.");
        BrokerInstallation.AssertProtected(Path.GetDirectoryName(expected)!, true);
        BrokerInstallation.AssertProtected(expected, false, false);
        using var file = new FileStream(expected, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        Preserve(file, run, value);
        file.Flush(true);
    }
    // Appends one bounded property to the existing intent, preserving all original intent bytes.
    // A partial write is diagnostic failure only; it never authorizes recovery or new dispatch.
    internal static void Preserve(Stream file, Guid run, WorkerStartupFailure value)
    {
        Validate(value);
        if (file.Length is <= 0 or > AppRoute.Contracts.ExperimentalProtocol.MaximumFrameBytes)
            throw new InvalidDataException();
        file.Position = 0;
        byte[] original = new byte[(int)file.Length];
        file.ReadExactly(original);
        var start = AppRoute.Contracts.ExperimentalProtocol.Parse<PrivateWorkerRun>(original);
        if (start.Schema != "Winflux.Experimental.PrivateRun.v1" || start.RunId != run || run == Guid.Empty)
            throw new InvalidDataException();
        using var doc = JsonDocument.Parse(original);
        if (doc.RootElement.TryGetProperty("startupFailure", out _))
            return; // first record wins, including prior null
        byte[] suffix = Encoding.UTF8.GetBytes(",\"startupFailure\":" + JsonSerializer.Serialize(value, ExperimentalBrokerStore.Json) + "}");
        if (suffix.Length > 512 || original.Length + suffix.Length > AppRoute.Contracts.ExperimentalProtocol.MaximumFrameBytes)
            throw new InvalidDataException();
        int end = original.Length - 1;
        while (end >= 0 && char.IsWhiteSpace((char)original[end]))
            end--;
        if (end < 0 || original[end] != (byte)'}')
            throw new InvalidDataException();
        file.Position = end;
        file.Write(suffix);
        file.SetLength(end + suffix.Length);
        file.Flush();
    }
}
