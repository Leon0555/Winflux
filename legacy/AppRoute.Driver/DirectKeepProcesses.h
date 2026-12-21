// SPDX-License-Identifier: MPL-2.0
#pragma once
#include "DirectKeepState.h"
namespace ArDirectKeep {
// Pure value bookkeeping; the kernel wrapper owns one object reference for
// each occupied slot. Object is an opaque key, never a PID lookup shortcut.
struct ProcessStamp { U64 Object; U64 Pid; U64 Creation; bool Live; };
struct ProcessTable {
    ProcessStamp Entries[Capacity];
    bool Faulted;
    bool Full;
    constexpr int Insert(U64 object, U64 pid, U64 creation) {
        if (!object || !pid || !creation || Faulted) return -1;
        for (const auto& e : Entries) if (e.Object == object || (e.Object && e.Pid == pid)) {
            if (e.Object == object && e.Pid == pid && e.Creation == creation && e.Live) return -2;
            Faulted = true; return -1; // never revive/rebind a referenced object
        }
        for (unsigned i = 0; i < Capacity; ++i) if (!Entries[i].Object) {
            Entries[i] = {object,pid,creation,true}; return static_cast<int>(i);
        }
        Faulted = Full = true; return -1;
    }
    constexpr const ProcessStamp* FindObject(U64 object) const {
        if (!object) return nullptr;
        for (const auto& e : Entries) if (e.Object == object) return &e;
        return nullptr;
    }
    constexpr ProcessStamp Exit(U64 object) {
        for (auto& e : Entries) if (object && e.Object == object) { e.Live=false; return e; }
        return {};
    }
    constexpr void Revoke() { for (auto& e : Entries) e.Live=false; }
};
constexpr bool CheckProcessTable() {
    ProcessTable p = {};
    if (p.Insert(0,2,3) != -1 || p.Insert(1,2,3) != 0 || p.Insert(1,2,3) != -2) return false;
    auto e=p.FindObject(1);
    if (!e || !e->Live || e->Pid!=2 || e->Creation!=3 || p.FindObject(2)) return false;
    if (p.Exit(999).Object || !p.FindObject(1)->Live) return false;
    auto dead=p.Exit(1);
    if (dead.Object!=1 || dead.Live || p.FindObject(1)->Live) return false;
    if (p.Insert(1,2,3)!=-1 || !p.Faulted) return false;
    ProcessTable reuse = {};
    if (reuse.Insert(10,20,30)!=0 || reuse.Insert(11,20,31)!=-1 || !reuse.Faulted) return false;
    ProcessTable full = {};
    for (unsigned i=0;i<Capacity;++i) if (full.Insert(100+i,200+i,300+i)!=static_cast<int>(i)) return false;
    full.Revoke();
    if (full.FindObject(100)->Live || full.Insert(999,999,999)!=-1 || !full.Full || !full.Faulted) return false;
    return true;
}
static_assert(CheckProcessTable(), "Exact-object process lifetime bookkeeping");
}
