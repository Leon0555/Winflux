using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AppRoute.Contracts;

namespace AppRoute.Service;

// The broker seals credentials under its own Windows identity. No machine-wide
// flag, file-based key, plaintext receipt, or general-purpose decrypt operation.
internal static class ProxyCredentialProtection
{
    private const uint NoUi = 1; // CRYPTPROTECT_UI_FORBIDDEN
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", ExactSpelling = true)]
    private static extern bool CryptProtectData(ref Blob input, IntPtr description, ref Blob entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("crypt32.dll", ExactSpelling = true)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, ref Blob entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static byte[] Transform(byte[] bytes, bool protect, Guid id, ExperimentalProxyKind kind, string host, int port)
    {
        string normalized = DailyRoutingValidation.NormalizeUpstreamAddress(host)?.ToLowerInvariant()
            ?? throw new InvalidDataException("Invalid proxy endpoint.");
        var binding = SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"Winflux.Proxy.v1|{id:N}|{(int)kind}|{normalized}|{port}")));
        var inputPin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        var bindingPin = GCHandle.Alloc(binding, GCHandleType.Pinned);
        Blob output = default;
        try
        {
            var input = new Blob { Size = bytes.Length, Data = inputPin.AddrOfPinnedObject() };
            var entropy = new Blob { Size = binding.Length, Data = bindingPin.AddrOfPinnedObject() };
            bool ok = protect
                ? CryptProtectData(ref input, 0, ref entropy, 0, 0, NoUi, out output)
                : CryptUnprotectData(ref input, 0, ref entropy, 0, 0, NoUi, out output);
            if (!ok || output.Size is <= 0 or > 1536 || output.Data == 0)
                throw new InvalidDataException("Proxy credentials unavailable.");
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            if (output.Data != 0)
            {
                if (!protect && output.Size is > 0 and <= 1536)
                    Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
                LocalFree(output.Data);
            }
            bindingPin.Free();
            inputPin.Free();
        }
    }

    internal static DailyProtectedLogin Seal(DailyProtectLoginPayload value)
    {
        if (!DailyRoutingValidation.ValidLogin(value))
            throw new InvalidDataException("Invalid proxy login.");
        var user = Encoding.UTF8.GetByteCount(value.Username);
        var clear = new byte[1 + user + Encoding.UTF8.GetByteCount(value.Password)];
        try
        {
            clear[0] = (byte)user;
            Encoding.UTF8.GetBytes(value.Username, clear.AsSpan(1));
            Encoding.UTF8.GetBytes(value.Password, clear.AsSpan(1 + user));
            var blob = "dp1." + Convert.ToBase64String(Transform(clear, true, value.Id, value.Kind, value.Address, value.Port));
            if (!DailyRoutingValidation.ValidEnvelope(blob))
                throw new InvalidDataException("Invalid protected size.");
            return new(blob);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    internal static ProxyCredentials? Open(DailyUpstream upstream)
    {
        if (upstream.ProtectedLogin is not { } blob)
            return null;
        if (!DailyRoutingValidation.ValidEnvelope(blob))
            throw new InvalidDataException("Invalid credential envelope.");
        byte[] clear = Transform(Convert.FromBase64String(blob[4..]), false, upstream.Id, upstream.Kind, upstream.Ipv4, upstream.Port);
        try
        {
            if (clear.Length < 3 || clear[0] == 0 || clear.Length <= 1 + clear[0])
                throw new InvalidDataException("Invalid credential data.");
            var user = Encoding.UTF8.GetString(clear, 1, clear[0]);
            var password = Encoding.UTF8.GetString(clear, 1 + clear[0], clear.Length - 1 - clear[0]);
            if (!DailyRoutingValidation.ValidLogin(new(upstream.Id, upstream.Kind, upstream.Ipv4, upstream.Port, user, password)))
                throw new InvalidDataException("Invalid protected login.");
            return new(user, password);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    internal static Proxy Endpoint(DailyUpstream upstream) => new()
    {
        Id = upstream.Id,
        Name = upstream.Name,
        Host = upstream.Ipv4,
        Port = upstream.Port,
        Kind = upstream.Kind switch
        {
            ExperimentalProxyKind.HttpConnect => ProxyKind.HttpConnect,
            ExperimentalProxyKind.HttpsConnect => ProxyKind.HttpsConnect,
            ExperimentalProxyKind.Socks5 => ProxyKind.Socks5,
            _ => throw new InvalidDataException("Unknown proxy protocol.")
        }
    };
}
