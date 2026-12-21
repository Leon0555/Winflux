// SPDX-License-Identifier: MPL-2.0
#pragma once

// Value-only state kernel. The caller serializes every operation. There is no
// native adapter yet: these inputs must never be synthesized from PID/tuple.
namespace ArDirectKeep {
// No CRT headers: shared by WDK and the user-mode state checks.
using U32 = unsigned int;
using U64 = unsigned long long;
static_assert(sizeof(U32) == 4 && sizeof(U64) == 8, "Fixed-width state types required");
constexpr U64 MaxU64 = ~U64(0);
static_assert(MaxU64 == 18446744073709551615ull, "64-bit unsigned maximum required");
constexpr unsigned Capacity = 16;
constexpr bool NativeJoinReady = false;
enum class Origin : U32 { Unknown, DefaultDirect, ExplicitDirect, Proxy, Block };
enum class Phase : U32 { Free, Pending, Established, Closed };
struct Identity {
    U64 Endpoint;
    U64 ProcessCreation;
    U64 ProcessId; // cross-check only, never the lookup key
    U32 Compartment;
    U32 Scope; // 1 requires native proof of fixed A + owner + IPv4 TCP
};
struct Ticket {
    U64 Epoch;
    U64 Serial;
    U32 Slot;
};
struct Entry {
    Identity Id;
    Ticket Cookie;
    U64 Flow;
    U64 Revision;
    Origin Authorization;
    Phase State;
};
constexpr bool Valid(const Identity& id) {
    return id.Endpoint && id.ProcessCreation && id.ProcessId && id.Scope == 1;
}
constexpr bool Same(const Identity& a, const Identity& b) {
    return a.Endpoint == b.Endpoint && a.ProcessCreation == b.ProcessCreation &&
        a.ProcessId == b.ProcessId && a.Compartment == b.Compartment && a.Scope == b.Scope;
}
constexpr bool Direct(Origin origin) {
    return origin == Origin::DefaultDirect || origin == Origin::ExplicitDirect;
}
constexpr bool FixedFieldsValid(U32 presence, bool reasonRequired) {
    const U32 required = reasonRequired ? 63u : 61u; // typed flags + tuple, optionally AUTH reason
    return (presence & required) == required;
}
template<unsigned Slots> struct TableStorage {
    Entry Entries[Slots];
    U64 Epoch;
    U64 NextSerial;
    bool Running;
    bool Faulted;

    constexpr bool Start(U64 epoch) {
        if (Running || !epoch || epoch <= Epoch) { Faulted = true; return false; }
        for (auto& e : Entries) e = {};
        Epoch = epoch; Running = true; Faulted = false;
        return true;
    }
    constexpr void Stop() {
        Running = false;
        for (auto& e : Entries) e = {};
    }
    constexpr void Fault() { Faulted = true; }
    constexpr Entry* Find(Ticket ticket) {
        if (!Running || ticket.Epoch != Epoch || !ticket.Serial || ticket.Slot >= Slots) return nullptr;
        auto& e = Entries[ticket.Slot];
        return e.Cookie.Epoch == ticket.Epoch && e.Cookie.Serial == ticket.Serial ? &e : nullptr;
    }
    // Call for ALL initial outcomes, including Proxy/Block, before any reuse.
    constexpr Ticket Initial(const Identity& id, Origin origin, bool reauthorize, bool allowed, U64 revision, U64 flow = 0) {
        if (!Running || Faulted || reauthorize || !Valid(id)) return {};
        for (auto& e : Entries) {
            if (e.State != Phase::Free && e.Id.Endpoint == id.Endpoint) {
                // A second initial indication without retirement is ambiguous.
                e.State = Phase::Closed; Faulted = true; return {};
            }
        }
        if (!allowed || !revision || !Direct(origin)) return {};
        for (unsigned slot = 0; slot < Slots; ++slot) {
            auto& e = Entries[slot];
            if (e.State != Phase::Free) continue;
            if (NextSerial == MaxU64) { Faulted = true; return {}; }
            const Ticket ticket = {Epoch, ++NextSerial, slot};
            e = {id, ticket, flow, revision, origin, Phase::Pending};
            return ticket;
        }
        Faulted = true; return {}; // never evict an active endpoint
    }
    // Only a verified outbound native FLOW_ESTABLISHED endpoint+flow join may
    // call this. No WFP flow context is allocated; closure revokes by both IDs.
    constexpr bool AssociatedEstablished(Ticket ticket, const Identity& id, U64 flow) {
        auto e = Find(ticket);
        if (Faulted || !e || !flow || (e->Flow && e->Flow != flow) || !Same(e->Id, id) || !Direct(e->Authorization)) return false;
        if (e->State == Phase::Established) return e->Flow == flow;
        if (e->State != Phase::Pending) return false;
        e->Flow = flow; e->State = Phase::Established; return true;
    }
    constexpr void AssociationFailed(Ticket ticket) {
        auto e = Find(ticket);
        if (!e) return;
        e->State = Phase::Closed; Faulted = true;
    }
    constexpr bool Eligible(Ticket ticket, const Identity& id, bool reauthorize, bool ordinaryUpdate) {
        auto e = Find(ticket);
        return !Faulted && e && reauthorize && ordinaryUpdate && Valid(id) && Same(e->Id, id) &&
            e->State == Phase::Established && e->Flow && Direct(e->Authorization);
    }
    constexpr bool EndFlow(Ticket ticket, U64 flow) {
        auto e = Find(ticket);
        if (!e || !flow || e->Flow != flow || e->State != Phase::Established) return false;
        e->State = Phase::Closed; return true;
    }
    // Closure may lack process fields; a delayed closure conservatively revokes
    // a matching endpoint, never grants or promotes one.
    constexpr void CloseEndpoint(U64 epoch, U64 endpoint, U32 compartment) {
        if (!Running || epoch != Epoch || !endpoint) return;
        for (auto& e : Entries) {
            if (e.Id.Endpoint == endpoint && e.Id.Compartment == compartment) {
                e.State = Phase::Closed;
            }
        }
    }
    constexpr void CancelPending() {
        for (auto& e : Entries) if (e.State == Phase::Pending) e.State = Phase::Closed;
    }
    constexpr void CloseNative(U64 endpoint, U64 flow) {
        if (!endpoint || !flow) Faulted = true;
        for (auto& e : Entries) {
            if (e.State == Phase::Free) continue;
            if ((endpoint && e.Id.Endpoint == endpoint) || (flow && e.Flow == flow)) {
                if (endpoint && flow && (e.Id.Endpoint != endpoint || e.Flow != flow)) Faulted = true;
                e.State = Phase::Closed;
            }
        }
    }
    constexpr void ProcessExit(U64 pid, U64 creation) {
        for (auto& e : Entries) if (e.Id.ProcessId == pid && e.Id.ProcessCreation == creation) e.State = Phase::Closed;
    }
    constexpr void SeenInitial(U64 endpoint) {
        if (!endpoint) { Faulted = true; return; }
        for (auto& e : Entries) if (e.State != Phase::Free && e.Id.Endpoint == endpoint) {
            e.State = Phase::Closed; Faulted = true;
        }
    }
};
using Table = TableStorage<Capacity>; // fixed D46 keeps its original 16 slots
struct PublicationGate {
    U64 Revision;
    U64 Confirmed;
    bool Updating;
    constexpr void Begin() { Updating = true; }
    constexpr void Cancel() { Updating = false; }
    constexpr bool Commit(U64 revision) {
        if (!revision || revision <= Revision) return false;
        Revision = revision; Confirmed = 0; Updating = false; return true;
    }
    constexpr void Confirm(U64 revision) { if (!Updating && revision == Revision) Confirmed = revision; }
    constexpr bool Stable() const { return Revision && Confirmed == Revision && !Updating; }
    constexpr bool After(U64 original) const { return Stable() && original && original < Revision; }
};
} // namespace ArDirectKeep
