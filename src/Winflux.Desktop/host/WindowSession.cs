using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

// One disposable Electron process per window. Never expose the broker pipe to
// web content. Only the main process launched for this instance can connect.
internal sealed class WindowSession : IDisposable, System.Windows.Forms.IWin32Window
{
    const int MaxFrame = 8 * 1024 * 1024;
    readonly NamedPipeServerStream pipe;
    readonly Process child;
    readonly string? sessionHome;
    readonly string nonce = Guid.NewGuid().ToString("N");
    readonly CancellationTokenSource lifetime = new();
    readonly Channel<byte[]> outbound = Channel.CreateBounded<byte[]>(16);
    public bool Ready { get; private set; }
    public bool Visible { get; set; }
    public bool Pending { get; set; } = true;
    public bool Closing { get; private set; }
    public nint Handle
    {
        get
        {
            try
            {
                child.Refresh();
                return child.MainWindowHandle;
            }
            catch (InvalidOperationException) { return 0; }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    public WindowSession(object initial)
    {
        var name = "Winflux.UI." + nonce;
        pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            var directory = Path.Combine(AppContext.BaseDirectory, "UI");
            var start = new ProcessStartInfo(Path.Combine(directory, "Winflux.UI.exe"))
            {
                WorkingDirectory = directory,
                UseShellExecute = false
            };
            foreach (var key in start.Environment.Keys.ToArray())
                if (key.StartsWith("NODE_", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("ELECTRON_", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("WINFLUX_", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("CHROME_LOG_FILE", StringComparison.OrdinalIgnoreCase))
                    start.Environment.Remove(key);
            start.Environment["WINFLUX_UI_PIPE"] = @"\\.\pipe\" + name;
            if (start.Environment.TryGetValue("LOCALAPPDATA", out var home) && !string.IsNullOrEmpty(home)
                && Path.IsPathFullyQualified(home))
                sessionHome = Path.GetFullPath(Path.Combine(home, "Winflux", "Electron"));
            Send(initial);
            child = Process.Start(start) ?? throw new InvalidOperationException("Window failed to start.");
            lifetime.CancelAfter(TimeSpan.FromSeconds(40));
        }
        catch
        {
            pipe.Dispose();
            lifetime.Dispose();
            throw;
        }
    }

    public void Painted()
    {
        if (!Closing)
        {
            Ready = true;
            lifetime.CancelAfter(Timeout.Infinite);
        }
    }

    public void Close()
    {
        if (Closing) return;
        Send(new { op = "host.exit" });
        Closing = true;
        lifetime.CancelAfter(TimeSpan.FromSeconds(4));
    }

    public void Send(object value)
    {
        if (Closing || lifetime.IsCancellationRequested) return;
        var data = JsonSerializer.SerializeToUtf8Bytes(value);
        if (data.Length > MaxFrame || !outbound.Writer.TryWrite(data))
            lifetime.Cancel();
    }

    async Task WriteLoop(CancellationToken token)
    {
        await foreach (var frame in outbound.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            await pipe.WriteAsync(frame, token).ConfigureAwait(false);
            await pipe.WriteAsync("\n"u8.ToArray(), token).ConfigureAwait(false);
        }
    }

    // Limit each frame before parsing, including unterminated or fragmented input.
    internal static async Task ReadLoop(Stream input, Func<JsonElement, Task> receive, CancellationToken token)
    {
        byte[] buffer = new byte[16384];
        using var frame = new MemoryStream();
        while (true)
        {
            int count = await input.ReadAsync(buffer, token).ConfigureAwait(false);
            if (count == 0)
            {
                if (frame.Length > 0) throw new InvalidDataException("Truncated message.");
                return;
            }
            for (int offset = 0; offset < count;)
            {
                int end = Array.IndexOf(buffer, (byte)'\n', offset, count - offset);
                int length = (end < 0 ? count : end) - offset;
                if (frame.Length + length > MaxFrame) throw new InvalidDataException("Oversized message.");
                frame.Write(buffer, offset, length);
                if (end < 0) break;
                using (var json = JsonDocument.Parse(frame.GetBuffer().AsMemory(0, (int)frame.Length)))
                {
                    if (json.RootElement.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("Invalid message.");
                    await receive(json.RootElement).ConfigureAwait(false);
                }
                frame.SetLength(0);
                offset = end + 1;
            }
        }
    }

    public async Task Run(Func<JsonElement, Task> receive)
    {
        var token = lifetime.Token;
        var exited = child.WaitForExitAsync();
        try
        {
            var connected = pipe.WaitForConnectionAsync(token);
            if (await Task.WhenAny(connected, exited).ConfigureAwait(false) == exited) return;
            await connected.ConfigureAwait(false);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) || pid != child.Id || child.HasExited)
                throw new InvalidDataException("Unexpected window process.");
            var writer = WriteLoop(token);
            var reader = ReadLoop(pipe, receive, token);
            await Task.WhenAny(reader, writer).ConfigureAwait(false);
            lifetime.Cancel();
            try { await Task.WhenAll(reader, writer).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
        finally
        {
            lifetime.Cancel();
            pipe.Dispose();
            if (!child.HasExited && await Task.WhenAny(exited, Task.Delay(2500)).ConfigureAwait(false) != exited)
            {
                // Only the exact process that we launched. Never search by name.
                try { child.Kill(); }
                catch (InvalidOperationException) { }
            }
            await exited.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            if (sessionHome != null)
            {
                await RemoveProfile("migration-" + nonce).ConfigureAwait(false);
                await RemoveProfile("session-" + nonce).ConfigureAwait(false);
            }
        }
    }

    // Chromium holds its LevelDB open until it exits. A utility process may
    // still have a file open momentarily. Only touch exact per-instance paths.
    async Task RemoveProfile(string instance)
    {
        if (sessionHome == null) return;
        var target = new DirectoryInfo(Path.Combine(sessionHome, instance));
        if (!string.Equals(target.Parent?.FullName, sessionHome, StringComparison.OrdinalIgnoreCase)) return;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                target.Refresh();
                if (!target.Exists) return;
                for (DirectoryInfo? p = target; p != null; p = p.Parent)
                    if ((p.Attributes & FileAttributes.ReparsePoint) != 0) return;
                target.Delete(true);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (attempt < 3) await Task.Delay(120).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        outbound.Writer.TryComplete();
        pipe.Dispose();
        child.Dispose();
        lifetime.Dispose();
    }
}
