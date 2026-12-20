using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AppRoute.Service;

internal enum QuiescenceProcessApi
{
    CurrentGetProcessTimes = 1, CreateToolhelp32Snapshot, Process32First, Process32Next, OpenProcess, GetProcessTimes, QueryFullProcessImageName, GetProcessTimesRecheck, QueryFullProcessImageNameRecheck, WaitForSingleObject
}
internal enum QuiescenceProcessRole
{
    Snapshot, Self, SameBasenameCandidate
}
internal enum QuiescenceProcessWait
{
    Signaled, Timeout, Failed, Unexpected, Exception
}
internal sealed record QuiescenceProcessFailure(QuiescenceProcessApi Api, QuiescenceProcessRole Role, uint ProcessId,
    QuiescenceProcessWait? Wait = null, uint? WaitResult = null, int? WaitError = null);
internal static class QuiescenceProcessProbe
{
    internal const uint ExitWaitBudgetMilliseconds = 250;
    // Keep the original exception; only bounded Stop diagnostics consume this fixed annotation.
    private static readonly object FailureKey = new();
    internal static T Call<T>(QuiescenceProcessApi api, QuiescenceProcessRole role, uint pid, Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception error)
        {
            try
            {
                error.Data[FailureKey] = new QuiescenceProcessFailure(api, role, pid);
            }
            catch { }
            throw;
        }
    }
    internal static QuiescenceProcessFailure? Failure(Exception? error)
    {
        try
        {
            return error?.Data[FailureKey] is QuiescenceProcessFailure p && Enum.IsDefined(p.Api) && Enum.IsDefined(p.Role) ? p : null;
        }
        catch
        {
            return null;
        }
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Entry
    {
        public uint Size, Usage, ProcessId;
        public UIntPtr DefaultHeap;
        public uint ModuleId, Threads, ParentProcessId;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string File;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low, High;
        internal readonly ulong Value => ((ulong)High << 32) | Low;
    }
    internal static void AssertNoOtherFixedImage(string image, QuiescenceTrace? trace = null)
    {
        var self = Call(
            QuiescenceProcessApi.CurrentGetProcessTimes,
            QuiescenceProcessRole.Self,
            checked((uint)Environment.ProcessId),
            ExperimentalHostProcessIdentity.ReadCurrent);
        using var snapshot = Call(QuiescenceProcessApi.CreateToolhelp32Snapshot, QuiescenceProcessRole.Snapshot, 0, () =>
        {
            var value = CreateToolhelp32Snapshot(2, 0);
            if (value.IsInvalid)
            {
                int error = Marshal.GetLastPInvokeError();
                value.Dispose();
                throw new Win32Exception(error);
            }
            return value;
        });
        var entry = new Entry { Size = (uint)Marshal.SizeOf<Entry>(), File = "" };
        Call(QuiescenceProcessApi.Process32First, QuiescenceProcessRole.Snapshot, 0, () =>
        {
            if (!Process32First(snapshot, ref entry))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            return true;
        });
        int count = 0, candidates = 0;
        bool sawSelf = false;
        var elapsed = Stopwatch.StartNew();
        uint exitWaitBudget = ExitWaitBudgetMilliseconds;
        var held = new List<SafeProcessHandle>();
        try
        {
            while (true)
            {
                if (++count > 65536 || elapsed.Elapsed > TimeSpan.FromSeconds(10))
                    throw new InvalidDataException("Process snapshot bound exceeded.");
                if (string.Equals(entry.File, Path.GetFileName(image), StringComparison.OrdinalIgnoreCase))
                {
                    if (++candidates > 1024)
                        throw new InvalidDataException("Candidate process bound exceeded.");
                    uint pid = entry.ProcessId;
                    var role = pid == self.ProcessId ? QuiescenceProcessRole.Self : QuiescenceProcessRole.SameBasenameCandidate;
                    var process = Call(QuiescenceProcessApi.OpenProcess, role, pid, () =>
                    {
                        var value = OpenProcess(0x101000, false, pid);
                        if (value.IsInvalid)
                        {
                            int error = Marshal.GetLastPInvokeError();
                            value.Dispose();
                            throw new Win32Exception(error);
                        }
                        return value;
                    });
                    held.Add(process);
                    ulong creation = Call(QuiescenceProcessApi.GetProcessTimes, role, pid, () => Created(process));
                    string? actual = InitialImage(role, () => Call(QuiescenceProcessApi.QueryFullProcessImageName, role, pid, () => Image(process)), () => WaitForExitOnce(timeout =>
                    {
                        uint result = WaitForSingleObject(process, timeout);
                        if (result == uint.MaxValue)
                            throw new Win32Exception(Marshal.GetLastPInvokeError());
                        return result;
                    }, ref exitWaitBudget), value => trace?.ProcessWait(value));
                    if (actual is not null)
                    {
                        Call(QuiescenceProcessApi.WaitForSingleObject, role, pid, () =>
                        {
                            if (WaitForSingleObject(process, 0) != 258)
                                throw new InvalidDataException("Candidate generation/existence ambiguous.");
                            return true;
                        });
                        if (creation != Call(QuiescenceProcessApi.GetProcessTimesRecheck, role, pid, () => Created(process)) ||
                            actual != Call(QuiescenceProcessApi.QueryFullProcessImageNameRecheck, role, pid, () => Image(process)))
                            throw new InvalidDataException("Candidate generation/existence ambiguous.");
                        if (string.Equals(actual, image, StringComparison.OrdinalIgnoreCase))
                        {
                            if (entry.ProcessId != self.ProcessId || creation != self.CreationFileTime || sawSelf)
                                throw new InvalidDataException("Another fixed installed image process exists.");
                            sawSelf = true;
                        }
                        else if (entry.ProcessId == self.ProcessId)
                            throw new InvalidDataException("Observer image mismatch.");
                    }
                }
                if (Call(QuiescenceProcessApi.Process32Next, QuiescenceProcessRole.Snapshot, 0, () =>
                {
                    if (Process32Next(snapshot, ref entry))
                        return true;
                    int error = Marshal.GetLastPInvokeError();
                    if (error != 18)
                        throw new Win32Exception(error);
                    return false;
                }))
                    continue;
                break;
            }
            if (!sawSelf)
                throw new InvalidDataException("Exact receipt process absent from bounded snapshot.");
            // Exclude only verified self or the narrow retained-handle exit race; never a later PID lookup.
        }
        finally
        {
            foreach (var process in held)
                process.Dispose();
        }
    }
    internal static uint WaitForExitOnce(Func<uint, uint> waitRetained, ref uint remainingBudget)
    {
        // Reserve the entire shared grace once, even on early signal/failure; never multiply by candidates.
        uint timeout = Math.Min(remainingBudget, ExitWaitBudgetMilliseconds);
        remainingBudget = 0;
        return waitRetained(timeout);
    }
    internal static string? InitialImage(QuiescenceProcessRole role, Func<string> query, Func<uint> waitRetained, Action<QuiescenceProcessFailure>? observe = null)
    {
        try
        {
            return query();
        }
        catch (Win32Exception error) when (error.NativeErrorCode is 5 or 31 &&
            role == QuiescenceProcessRole.SameBasenameCandidate &&
            Failure(error) is { Api: QuiescenceProcessApi.QueryFullProcessImageName, Role: QuiescenceProcessRole.SameBasenameCandidate })
        {
            // Only this already-held, non-self process being signaled proves it is no longer present.
            bool exited = false;
            QuiescenceProcessWait state;
            uint? result = null;
            int? waitError = null;
            try
            {
                result = waitRetained();
                state = result switch
                {
                    0 => QuiescenceProcessWait.Signaled,
                    258 => QuiescenceProcessWait.Timeout,
                    uint.MaxValue => QuiescenceProcessWait.Failed,
                    _ => QuiescenceProcessWait.Unexpected
                };
                exited = result == 0;
            }
            catch (Win32Exception failure)
            {
                state = QuiescenceProcessWait.Failed;
                result = uint.MaxValue;
                waitError = failure.NativeErrorCode;
            }
            catch
            {
                state = QuiescenceProcessWait.Exception;
            }
            try
            {
                var evidence = Failure(error)! with
                {
                    Wait = state,
                    WaitResult = result,
                    WaitError = waitError
                };
                error.Data[FailureKey] = evidence;
                observe?.Invoke(evidence);
            }
            catch { }
            if (exited)
                return null;
            throw; // Preserve the original image-query failure for live/unknown wait results.
        }
    }
    internal static ulong Created(SafeProcessHandle handle)
    {
        if (!GetProcessTimes(handle, out var created, out _, out _, out _))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return created.Value;
    }
    // Shared retained-handle query; no module enumeration or target PEB initialization required.
    internal static string Image(SafeProcessHandle handle)
    {
        var value = new StringBuilder(4096);
        uint chars = (uint)value.Capacity;
        if (!QueryFullProcessImageName(handle, 0, value, ref chars) || chars is 0 or >= 4096)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return value.ToString();
    }
    internal static bool IsRunning(SafeProcessHandle handle) => WaitForSingleObject(handle, 0) == 258;
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32First(SafeFileHandle snapshot, ref Entry entry);
    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32Next(SafeFileHandle snapshot, ref Entry entry);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetProcessTimes(SafeProcessHandle handle, out FileTime created, out FileTime exit, out FileTime kernel, out FileTime user);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)][return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder image, ref uint size);
}
