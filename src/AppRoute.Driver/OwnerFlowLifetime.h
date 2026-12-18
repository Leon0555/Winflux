// SPDX-License-Identifier: MPL-2.0
#pragma once
// Value-only ownership state, serialized by the native candidate's lock.
namespace ArOwnerFlowLifetime {
using U64=ArDirectKeep::U64;
using U32=ArDirectKeep::U32;
constexpr U32 Capacity=256;
constexpr U64 MaxSerial=~U64(0)>>8;
constexpr U64 Cookie(U64 serial,U32 slot) { return serial && serial<=MaxSerial && slot<Capacity ? (serial<<8)|slot : 0; }
constexpr U32 Slot(U64 cookie) { return static_cast<U32>(cookie&255); }
constexpr U64 Serial(U64 cookie) { return cookie>>8; }
struct Life {
    U64 Serial;
    U32 Pins;
    bool Associating, Owned, Deleted, SawFlow;
    constexpr bool Arm() {
        if (!Serial || Associating || Owned || Deleted) return false;
        ++Pins; Associating=true; Owned=true; return true;
    }
    constexpr bool Delete(U64 serial) {
        if (serial!=Serial || !Owned) return false;
        Owned=false; Deleted=true; return true;
    }
    constexpr void Complete(bool success) {
        if (!Associating) return;
        if (!success) Owned=false;
        Associating=false; --Pins;
    }
    constexpr bool Busy() const { return Pins || Associating || Owned; }
    constexpr bool Reusable(bool closed) const { return closed && Deleted && !Busy(); }
};
constexpr bool Check() {
    Life l={1,0,false,false,false};
    if (!l.Arm() || !l.Busy() || l.Arm() || l.Delete(2) || !l.Delete(1) || l.Reusable(true)) return false;
    l.Complete(true);
    if (!l.Reusable(true) || l.Reusable(false)) return false;
    l={2,0,false,false,false};
    if (l.Delete(1) || !l.Arm()) return false;
    l.Complete(true); ++l.Pins; // caller pin while Remove invokes synchronous delete
    if (!l.Delete(2) || l.Reusable(true)) return false;
    --l.Pins;
    if (!l.Reusable(true)) return false;
    l={3,0,false,false,false};
    if (!l.Arm()) return false;
    l.Complete(false);
    if (l.Busy() || l.Reusable(true)) return false; // failed association is not native end proof
    for (U64 n=1;n<=100;++n) {
        const U32 slot=static_cast<U32>(n%16);
        const U64 c=Cookie(n,slot);
        if (!c || Slot(c)!=slot || Serial(c)!=n) return false;
    }
    return !Cookie(0,0) && !Cookie(MaxSerial+1,0) && !Cookie(1,Capacity) && Slot(Cookie(1,255))==255;
}
static_assert(Check(), "Native flow ownership, pin/drain and stale-ticket rejection");
}
