using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace AppRoute.Service;

// Dynamic WFP session owned by one bridge. No persistent provider, firewall rule or permit.
internal sealed partial class ProtocolBlocks : IDisposable
{
    private const string Library = "fwpuclnt.dll";
    private static readonly Guid Connect4 = new("c38d57d1-05a7-4c33-904f-7fbceee60e82"),
        Connect6 = new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4"),
        Universal = new("eebecc03-ced4-4380-819a-2734397b2b74"),
        AppId = new("d78e1e87-8644-4ea5-9437-d809ecefc971"),
        UserId = new("af043a0a-b34d-4f86-979c-c90371af6e66"),
        IpProtocol = new("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7"),
        Flags = new("632ce23b-5167-435c-86d7-e903684aa80c");

    // x64 fwpmtypes.h. Unused union members and optional fields stay zero.
    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct Session
    {
        [FieldOffset(32)] internal uint Flags;
        [FieldOffset(36)] internal uint Timeout;
    }
    [StructLayout(LayoutKind.Explicit, Size = 200)]
    private struct Filter
    {
        [FieldOffset(16)] internal nint Name;
        [FieldOffset(64)] internal Guid Layer;
        [FieldOffset(80)] internal Guid Sublayer;
        [FieldOffset(112)] internal uint Count;
        [FieldOffset(120)] internal nint Conditions;
        [FieldOffset(128)] internal uint Action;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        internal uint Size;
        internal nint Data;
    }
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Condition
    {
        [FieldOffset(0)] internal Guid Key;
        [FieldOffset(16)] internal uint Match;
        [FieldOffset(24)] internal uint Type;
        [FieldOffset(32)] internal nint Value;
    }
    [DllImport(Library)] private static extern uint FwpmEngineOpen0(nint server, uint auth, nint identity, in Session session, out nint engine);
    [DllImport(Library)] private static extern uint FwpmEngineClose0(nint engine);
    [DllImport(Library)] private static extern uint FwpmTransactionBegin0(nint engine, uint flags);
    [DllImport(Library)] private static extern uint FwpmTransactionCommit0(nint engine);
    [DllImport(Library)] private static extern uint FwpmTransactionAbort0(nint engine);
    [DllImport(Library)] private static extern uint FwpmFilterAdd0(nint engine, in Filter filter, nint security, out ulong id);
    [DllImport(Library)] private static extern uint FwpmFilterDeleteById0(nint engine, ulong id);

    private nint engine;
    private List<ulong> installed = new();
    private static void Check(uint status)
    {
        if (status != 0)
            throw new Win32Exception(unchecked((int)status), $"WFP protocol filter error 0x{status:X8}.");
    }

    internal void Replace(ProtocolBlockPlan plan)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException();
        if (installed.Count == 0 && plan.Clauses.Count == 0)
            return;
        var sid = new SecurityIdentifier(plan.OwnerSid, 0);
        // ALE_USER_ID compares the token against FWP_ACTRL_MATCH_FILTER in a self-relative SD.
        var sd = new RawSecurityDescriptor($"O:SYG:SYD:(A;;0x1;;;{sid.Value})");
        byte[] owner = new byte[sd.BinaryLength];
        sd.GetBinaryForm(owner, 0);
        if (engine == 0)
        {
            var session = new Session { Flags = 1, Timeout = 2000 }; // FWPM_SESSION_FLAG_DYNAMIC
            Check(FwpmEngineOpen0(0, 10, 0, session, out var opened));
            engine = opened;
        }
        var next = new List<ulong>();
        Check(FwpmTransactionBegin0(engine, 0));
        try
        {
            foreach (ulong id in installed)
                Check(FwpmFilterDeleteById0(engine, id));
            foreach (var clause in plan.Clauses)
            {
                Add(clause, owner, false, next);
                // A filter change also reauthorizes existing flows. Preserve established TCP.
                if (!clause.NonTcpOnly)
                    Add(clause, owner, true, next);
            }
            Check(FwpmTransactionCommit0(engine));
            installed = next;
        }
        catch
        {
            Check(FwpmTransactionAbort0(engine));
            throw;
        }
    }

    private void Add(ProtocolBlockClause clause, byte[] owner, bool tcp, List<ulong> next)
    {
        const uint Equal = 0, NoneSet = 8, NotEqual = 10, UInt8 = 1, UInt32 = 3, ByteBlob = 12, SecurityDescriptor = 14;
        const int Loopback = 1, Reauthorize = 4;
        using var pins = new Pins();
        Condition[] conditions = [
            new(){Key=AppId,Type=ByteBlob,Value=pins.BlobPointer(Encoding.Unicode.GetBytes(clause.NtPath+'\0'))},
            new(){Key=UserId,Type=SecurityDescriptor,Value=pins.BlobPointer(owner)},
            new(){Key=IpProtocol,Match=tcp?Equal:NotEqual,Type=UInt8,Value=(int)ProtocolType.Tcp},
            new(){Key=Flags,Match=NoneSet,Type=UInt32,Value=tcp?Loopback|Reauthorize:Loopback}
        ];
        if (!tcp && TryAddGuardedDns(clause, conditions, pins, next))
            return;
        AddFilter(clause, conditions, pins, next);
    }

    private void AddFilter(ProtocolBlockClause clause, Condition[] conditions, Pins pins, List<ulong> next)
    {
        var filter = new Filter
        {
            Name = pins.Pin("Winflux application protocol block"),
            Action = 0x1001, // FWP_ACTION_BLOCK
            Layer = clause.Family == AddressFamily.InterNetwork ? Connect4 : Connect6,
            Sublayer = Universal,
            Count = (uint)conditions.Length,
            Conditions = pins.Pin(conditions)
        };
        Check(FwpmFilterAdd0(engine, filter, 0, out var id));
        next.Add(id);
    }

    // FwpmFilterAdd copies the entire condition graph before returning.
    private sealed class Pins : IDisposable
    {
        private readonly List<GCHandle> handles = new(6);
        internal nint Pin(object value)
        {
            var handle = GCHandle.Alloc(value, GCHandleType.Pinned);
            handles.Add(handle);
            return handle.AddrOfPinnedObject();
        }
        internal nint BlobPointer(byte[] bytes) => Pin(new Blob { Size = (uint)bytes.Length, Data = Pin(bytes) });
        public void Dispose()
        {
            foreach (var handle in handles)
                handle.Free();
        }
    }

    public void Dispose()
    {
        if (engine == 0)
            return;
        Check(FwpmEngineClose0(engine));
        engine = 0;
        installed.Clear();
    }
}
