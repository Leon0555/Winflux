// SPDX-License-Identifier: MPL-2.0
#pragma once
// Wfp.cpp only, after immutable publication helpers. No ABI capability enabled.
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
#include "DirectKeepChecks.h"
#include "OwnerDirectAdmission.h"
#include "OwnerFlowLifetime.h"
#include "OwnerDirectPolicy.h"
#include "OwnerDirectCoverage.h"
namespace ArOwnerDirect {
using namespace ArDirectKeep;
constexpr unsigned Capacity=ArOwnerFlowLifetime::Capacity;
struct Binding { PEPROCESS Process; UINT32 Bytes; UINT8 App[AR_PATH_CHARS*2]; };
static KSPIN_LOCK Lock;
static TableStorage<Capacity> State;
static Binding Bindings[Capacity];
static ArOwnerFlowLifetime::Life Lifetimes[Capacity];
static UINT32 LifetimeCalloutId, DeleteCallbacks;
static KEVENT AssociationsIdle, DrainIdle;
static volatile LONG Initialized;
static bool Barrier;
static ArOwnerDirectCoverage::Evidence Coverage;
static UINT64 Revision;
static const AR_POLICY_V12* CurrentWire;
static const AR_POLICY_V12* NextWire;
static_assert(Capacity==256,"Candidate cookie slot bits and pool must agree");
static UINT32 GuardId;
static UINT64 GuardFilter;
static const GUID GuardKey={0x6904d391,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}};
static const GUID GuardFilterKey={0x6904d392,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}};
static void Release(PEPROCESS object) {
    if (object) ObDereferenceObjectDeferDelete(object);
}
static PEPROCESS Close(unsigned i) {
    State.Entries[i].State=Phase::Closed;
    const auto process=Bindings[i].Process; Bindings[i].Process=nullptr; return process;
}
template<typename Predicate> static void CloseMatching(Predicate match) {
    // Fixed stack bound even when the pool grows; references leave Lock once.
    for (unsigned base=0;base<Capacity;base+=16) {
        PEPROCESS release[16]={}; KIRQL irql; KeAcquireSpinLock(&Lock,&irql);
        for (unsigned j=0;j<16 && base+j<Capacity;++j) if (match(base+j)) release[j]=Close(base+j);
        KeReleaseSpinLock(&Lock,irql);
        for (auto process:release) Release(process);
    }
}
static void Signal() {
    bool busy=DeleteCallbacks!=0, associating=busy;
    for (const auto& l:Lifetimes) { busy |= l.Busy(); associating |= l.Associating || l.Pins!=0; }
    if (busy) KeClearEvent(&DrainIdle); else KeSetEvent(&DrainIdle,IO_NO_INCREMENT,FALSE);
    if (associating) KeClearEvent(&AssociationsIdle); else KeSetEvent(&AssociationsIdle,IO_NO_INCREMENT,FALSE);
}
static int FromCookie(UINT64 cookie) {
    const UINT32 i=ArOwnerFlowLifetime::Slot(cookie);
    const UINT64 serial=ArOwnerFlowLifetime::Serial(cookie);
    return serial && i<Capacity && Lifetimes[i].Serial==serial && State.Entries[i].Cookie.Serial==serial ? static_cast<int>(i) : -1;
}
static void Recycle(unsigned i) {
    if (Lifetimes[i].Reusable(State.Entries[i].State==Phase::Closed) && !Bindings[i].Process) {
        State.Entries[i]={}; Bindings[i]={}; Lifetimes[i]={};
    }
}
static void SetLifetimeCallout(UINT32 id) { LifetimeCalloutId=id; }
static void NTAPI FlowDelete(UINT16 layer,UINT32 callout,UINT64 cookie) {
    if (layer!=FWPS_LAYER_ALE_ENDPOINT_CLOSURE_V4 || callout!=LifetimeCalloutId) return;
    PEPROCESS release=nullptr; KIRQL irql; KeAcquireSpinLock(&Lock,&irql);
    ++DeleteCallbacks; Signal();
    const int found=FromCookie(cookie);
    if (found>=0 && Lifetimes[found].Delete(ArOwnerFlowLifetime::Serial(cookie))) {
        release=Close(static_cast<unsigned>(found)); Recycle(static_cast<unsigned>(found));
    }
    KeReleaseSpinLock(&Lock,irql); Release(release);
    KeAcquireSpinLock(&Lock,&irql); --DeleteCallbacks; Signal(); KeReleaseSpinLock(&Lock,irql);
}
static NTSTATUS Drain() {
    LARGE_INTEGER timeout; timeout.QuadPart=-50000000;
    NTSTATUS status=KeWaitForSingleObject(&AssociationsIdle,Executive,KernelMode,FALSE,&timeout);
    if (status!=STATUS_SUCCESS) return STATUS_DEVICE_BUSY;
    NTSTATUS failure=STATUS_SUCCESS;
    for (unsigned i=0;i<Capacity;++i) {
        UINT64 flow=0,cookie=0;
        KIRQL irql; KeAcquireSpinLock(&Lock,&irql);
        if (Lifetimes[i].Owned && !Lifetimes[i].Associating) {
            flow=State.Entries[i].Flow; cookie=ArOwnerFlowLifetime::Cookie(Lifetimes[i].Serial,i);
            ++Lifetimes[i].Pins; Signal();
        }
        KeReleaseSpinLock(&Lock,irql);
        if (!cookie) continue;
        // SUCCESS calls FlowDelete synchronously; never hold Lock across Remove.
        status=FwpsFlowRemoveContext0(flow,FWPS_LAYER_ALE_ENDPOINT_CLOSURE_V4,LifetimeCalloutId);
        KeAcquireSpinLock(&Lock,&irql);
        const int found=FromCookie(cookie);
        if (found>=0) { --Lifetimes[found].Pins; Recycle(static_cast<unsigned>(found)); }
        Signal(); KeReleaseSpinLock(&Lock,irql);
        if (status!=STATUS_SUCCESS && status!=STATUS_PENDING) failure=status;
    }
    timeout.QuadPart=-50000000;
    status=KeWaitForSingleObject(&DrainIdle,Executive,KernelMode,FALSE,&timeout);
    if (status!=STATUS_SUCCESS) return NT_SUCCESS(failure)?STATUS_DEVICE_BUSY:failure;
    return STATUS_SUCCESS; // only delete callbacks can retire successful native ownership
}
static void Associate(UINT64 cookie,UINT64 flow) {
    const NTSTATUS status=FwpsFlowAssociateContext0(flow,FWPS_LAYER_ALE_ENDPOINT_CLOSURE_V4,LifetimeCalloutId,cookie);
    PEPROCESS release=nullptr; KIRQL irql; KeAcquireSpinLock(&Lock,&irql);
    const int found=FromCookie(cookie); // association pin forbids slot reuse across the native call
    if (found>=0) {
        const unsigned i=static_cast<unsigned>(found); auto& e=State.Entries[i];
        if (status!=STATUS_SUCCESS) {
            release=Close(i);
            Coverage.Add(Bindings[i].App,Bindings[i].Bytes,status==STATUS_INSUFFICIENT_RESOURCES);
        }
        Lifetimes[i].Complete(status==STATUS_SUCCESS || status==STATUS_PENDING);
        if (status==STATUS_SUCCESS && Lifetimes[i].Owned && State.Running && Bindings[i].Process &&
            e.State==Phase::Pending && Lifetimes[i].SawFlow && !State.AssociatedEstablished(e.Cookie,e.Id,flow)) {
            release=Close(i); Coverage.Add(Bindings[i].App,Bindings[i].Bytes);
        }
        Recycle(i); Signal();
    }
    KeReleaseSpinLock(&Lock,irql); Release(release);
}
static bool App(unsigned i,const UINT8* app,UINT32 bytes) {
    return app && Bindings[i].Bytes==bytes && RtlCompareMemory(Bindings[i].App,app,bytes)==bytes;
}
static bool Affected(const UINT8* app,UINT32 bytes) {
    return !ArOwnerDirectPolicy::UnchangedDirect(CurrentWire,NextWire,app,bytes);
}
static bool Source(const ArAleObservation::Sample& s,const AR_POLICY_V12* wire) {
    return wire && s.NativeRevision==wire->Policy.Header.Revision && ArTokenEqual(s.PublicationId,wire->PublicationId);
}
static bool Full(const ArAleObservation::Sample& s) {
    constexpr UINT64 required=FWPS_METADATA_FIELD_TRANSPORT_ENDPOINT_HANDLE|FWPS_METADATA_FIELD_FLOW_HANDLE|
        FWPS_METADATA_FIELD_PROCESS_ID|FWPS_METADATA_FIELD_COMPARTMENT_ID;
    return s.EndpointHandle && s.FlowHandle && s.ProcessId && (s.MetadataPresence & required)==required && FixedFieldsValid(s.FixedPresence,false);
}
static int Find(const ArAleObservation::Sample& s,const UINT8* app,UINT32 bytes) {
    for (unsigned i=0;i<Capacity;++i) {
        const auto& e=State.Entries[i];
        if ((e.State==Phase::Pending || e.State==Phase::Established) && e.Id.Endpoint==s.EndpointHandle && e.Flow==s.FlowHandle &&
            e.Id.ProcessId==s.ProcessId && e.Id.Compartment==s.Compartment && App(i,app,bytes)) return static_cast<int>(i);
    }
    return -1;
}
static void Start() {
    KeInitializeSpinLock(&Lock); KeInitializeEvent(&AssociationsIdle,NotificationEvent,TRUE);
    KeInitializeEvent(&DrainIdle,NotificationEvent,TRUE); State.Start(1); Barrier=true; InterlockedExchange(&Initialized,1);
}
static void Revoke() {
    if (!InterlockedCompareExchange(&Initialized,0,0)) return;
    KIRQL irql; KeAcquireSpinLock(&Lock,&irql);
    State.Running=false; Barrier=true; CurrentWire=nullptr; NextWire=nullptr; Signal();
    KeReleaseSpinLock(&Lock,irql);
    CloseMatching([](unsigned i) { return State.Entries[i].State!=Phase::Free; });
}
static NTSTATUS Admit(const AR_POLICY_V12* candidate) {
    KIRQL irql; KeAcquireSpinLock(&Lock,&irql);
    bool pending=false;
    for (unsigned i=0;i<Capacity;++i) pending |= State.Entries[i].State==Phase::Pending &&
        !ArOwnerDirectPolicy::UnchangedDirect(CurrentWire,candidate,Bindings[i].App,Bindings[i].Bytes);
    const UINT32 coverage=Revision ? Coverage.Check(CurrentWire,candidate) : 0;
    const UINT32 result=!State.Running ? 0xc00000bbu : (coverage ? coverage : (Revision ? ArOwnerDirectAdmission::Check(true,false,false,pending,Barrier) : 0));
    if (!result) { NextWire=candidate; Barrier=true; }
    KeReleaseSpinLock(&Lock,irql); return static_cast<NTSTATUS>(result);
}
static void Finish(const AR_POLICY_V12* wire,NTSTATUS status,bool ready) {
    if (status==AR_OUTCOME_UNKNOWN || (NT_SUCCESS(status) && !ready)) { Revoke(); return; }
    KIRQL irql; KeAcquireSpinLock(&Lock,&irql);
    if (NT_SUCCESS(status)) { Revision=wire->Policy.Header.Revision; CurrentWire=wire; }
    NextWire=nullptr; Barrier=false;
    KeReleaseSpinLock(&Lock,irql);
}
// Called for every well-typed initial owner AUTH, before any potential Direct admission.
static void Seen(const ArAleObservation::Sample& s) {
    if (s.Kind!=ArAleObservation::Initial) return;
    PEPROCESS release=nullptr; KIRQL irql; KeAcquireSpinLock(&Lock,&irql);
    if (State.Running) for (unsigned i=0;i<Capacity;++i) {
        const auto& e=State.Entries[i];
        if (e.State!=Phase::Free && s.EndpointHandle && e.Id.Endpoint==s.EndpointHandle) {
            Coverage.Add(Bindings[i].App,Bindings[i].Bytes); release=Close(i); break;
        }
    }
    KeReleaseSpinLock(&Lock,irql); Release(release);
}
static void Initial(const ArAleObservation::Sample& s,const UINT8* app,UINT32 bytes,Origin origin,FWPS_CLASSIFY_OUT0* actual=nullptr) {
    if (s.Kind!=ArAleObservation::Initial || (s.FixedFlags & FWP_CONDITION_FLAG_IS_LOOPBACK)) return;
    UINT64 cookie=0,flow=0;
    KIRQL irql; KeAcquireSpinLock(&Lock,&irql);
    if (State.Running && Barrier && actual && Affected(app,bytes)) {
        actual->actionType=FWP_ACTION_BLOCK; actual->rights &= ~FWPS_RIGHT_ACTION_WRITE;
    }
    const auto source=Source(s,CurrentWire)?CurrentWire:((Barrier && Source(s,NextWire))?NextWire:nullptr);
    const UINT32 role=ArOwnerDirectPolicy::Role(source,app,bytes);
    if (State.Running && !Barrier && !source) Coverage.Add(app,bytes);
    if (State.Running && source && (!Barrier || !Affected(app,bytes)) &&
        ((origin==Origin::DefaultDirect && role==4) || (origin==Origin::ExplicitDirect && role==ArDirect))) {
        if (!Full(s) || !app || !bytes || reinterpret_cast<UINT64>(PsGetCurrentProcessId())!=s.ProcessId) Coverage.Add(app,bytes);
        else {
            auto process=PsGetCurrentProcess();
            const UINT64 creation=static_cast<UINT64>(PsGetProcessCreateTimeQuadPart(process));
            if (!creation || reinterpret_cast<UINT64>(PsGetProcessId(process))!=s.ProcessId) Coverage.Add(app,bytes);
            else {
                bool available=false, collision=false;
                for (const auto& e:State.Entries) {
                    available |= e.State==Phase::Free;
                    collision |= e.State!=Phase::Free && e.Id.Endpoint==s.EndpointHandle;
                }
                if (collision) Coverage.Add(app,bytes);
                else if (!available || State.NextSerial>=ArOwnerFlowLifetime::MaxSerial) Coverage.Add(app,bytes,true);
                else {
                    const Identity id={s.EndpointHandle,creation,s.ProcessId,s.Compartment,1};
                    const auto ticket=State.Initial(id,origin,false,true,s.NativeRevision,s.FlowHandle);
                    if (!ticket.Serial) Coverage.Add(app,bytes);
                    else {
                        Lifetimes[ticket.Slot]={ticket.Serial,0,false,false,false};
                        auto& b=Bindings[ticket.Slot]; b.Bytes=bytes; RtlCopyMemory(b.App,app,bytes);
                        ObReferenceObject(process); b.Process=process;
                        if (Lifetimes[ticket.Slot].Arm()) {
                            cookie=ArOwnerFlowLifetime::Cookie(ticket.Serial,ticket.Slot); flow=s.FlowHandle; Signal();
                        }
                    }
                }
            }
        }
    }
    KeReleaseSpinLock(&Lock,irql);
    if (cookie) Associate(cookie,flow);
}
static void Observe(UINT32 kind,const ArAleObservation::Sample& s,const UINT8* app,UINT32 bytes,UINT32 directionType,UINT32 direction,UINT64 context) {
    if (kind==1) { Seen(s); return; }
    if (kind==3) {
        // Only the registered endpoint context is authority; never fall back to raw IDs.
        if (!context) return;
        PEPROCESS release=nullptr; UINT64 flow=0;
        KIRQL irql; KeAcquireSpinLock(&Lock,&irql);
        const int found=FromCookie(context);
        if (found>=0 && Lifetimes[found].Owned) {
            const unsigned i=static_cast<unsigned>(found);
            release=Close(i); flow=State.Entries[i].Flow; ++Lifetimes[i].Pins; Signal();
        }
        KeReleaseSpinLock(&Lock,irql); Release(release);
        if (!flow) return;
        const NTSTATUS status=FwpsFlowRemoveContext0(flow,FWPS_LAYER_ALE_ENDPOINT_CLOSURE_V4,LifetimeCalloutId);
        KeAcquireSpinLock(&Lock,&irql);
        const int pinned=FromCookie(context);
        if (pinned>=0) {
            --Lifetimes[pinned].Pins; Recycle(static_cast<unsigned>(pinned));
            if (status!=STATUS_SUCCESS && status!=STATUS_PENDING && Lifetimes[pinned].Owned) Coverage.Add(Bindings[pinned].App,Bindings[pinned].Bytes);
        }
        Signal(); KeReleaseSpinLock(&Lock,irql); return;
    }
    if (kind!=2) return;
    PEPROCESS release=nullptr; bool unmatched=false; KIRQL irql; KeAcquireSpinLock(&Lock,&irql);
    if (State.Running) {
        const int found=Find(s,app,bytes);
        if (found>=0) {
            const unsigned i=static_cast<unsigned>(found); auto& e=State.Entries[i];
            if (!Full(s) || !App(i,app,bytes) || e.Id.Endpoint!=s.EndpointHandle || e.Flow!=s.FlowHandle ||
                e.Id.ProcessId!=s.ProcessId || e.Id.Compartment!=s.Compartment || directionType!=FWP_UINT32 ||
                direction!=FWP_DIRECTION_OUTBOUND || !Bindings[i].Process || !Lifetimes[i].Owned) { release=Close(i); Coverage.Add(Bindings[i].App,Bindings[i].Bytes); }
            else {
                Lifetimes[i].SawFlow=true;
                if (!Lifetimes[i].Associating && !State.AssociatedEstablished(e.Cookie,e.Id,s.FlowHandle)) { release=Close(i); Coverage.Add(Bindings[i].App,Bindings[i].Bytes); }
            }
        } else unmatched=true;
    }
    KeReleaseSpinLock(&Lock,irql); Release(release);
    if (unmatched) CloseMatching([&](unsigned i) {
        const auto& e=State.Entries[i];
        const bool collision=State.Running && e.State==Phase::Pending &&
            ((s.EndpointHandle && e.Id.Endpoint==s.EndpointHandle) || (s.FlowHandle && e.Flow==s.FlowHandle));
        if (collision) Coverage.Add(Bindings[i].App,Bindings[i].Bytes);
        return collision;
    });
}
static void ProcessExit(PEPROCESS process) {
    if (!InterlockedCompareExchange(&Initialized,0,0)) return;
    CloseMatching([&](unsigned i) { return Bindings[i].Process==process; });
}
// Diagnostic flags only; never read by authorization or admission.
#if AR_ENABLE_AUTH_RESULT_TRACE
static UINT32 LifetimeEvidence(const ArAleObservation::Sample& s,const UINT8* app,UINT32 bytes,UINT64 context) {
    KIRQL irql; KeAcquireSpinLock(&Lock,&irql);
    const int found=context?FromCookie(context):Find(s,app,bytes);
    UINT32 flags=0;
    if (found>=0) {
        const auto& life=Lifetimes[found];
        flags=1u | (life.Owned?2u:0u) | (State.Entries[found].State==Phase::Established?4u:0u) |
            (life.Associating?8u:0u) | (life.Deleted?16u:0u);
    }
    KeReleaseSpinLock(&Lock,irql); return flags;
}
#endif
static bool Auth(const FWPS_INCOMING_VALUES0* v,const FWPS_INCOMING_METADATA_VALUES0* m,ArAleObservation::Sample& s,const UINT8** app,UINT32* bytes) {
    if (v->layerId!=FWPS_LAYER_ALE_AUTH_CONNECT_V4 || FWPS_FIELD_ALE_AUTH_CONNECT_V4_ALE_APP_ID>=v->valueCount ||
        FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_PROTOCOL>=v->valueCount) return false;
    const auto& protocol=v->incomingValue[FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_PROTOCOL].value;
    const auto& value=v->incomingValue[FWPS_FIELD_ALE_AUTH_CONNECT_V4_ALE_APP_ID].value;
    if (protocol.type!=FWP_UINT8 || protocol.uint8!=IPPROTO_TCP || value.type!=FWP_BYTE_BLOB_TYPE || !value.byteBlob ||
        !ArOwnerObservationMatch::ValidApp(value.byteBlob->data,value.byteBlob->size)) return false;
    *app=value.byteBlob->data; *bytes=value.byteBlob->size; ArAleObservation::FillMetadata(s,m);
    if (ArAleObservation::U32(v,FWPS_FIELD_ALE_AUTH_CONNECT_V4_FLAGS,&s.FixedFlags)) {
        s.FixedPresence |= ArAleObservation::HasFlags;
        s.Kind=(s.FixedFlags & FWP_CONDITION_FLAG_IS_REAUTHORIZE)?ArAleObservation::Reauthorize:ArAleObservation::Initial;
    }
    if (ArAleObservation::U32(v,FWPS_FIELD_ALE_AUTH_CONNECT_V4_REAUTHORIZE_REASON,&s.Reason)) s.FixedPresence |= ArAleObservation::HasReason;
    if (ArAleObservation::U32(v,FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_LOCAL_ADDRESS,&s.LocalAddress)) s.FixedPresence |= ArAleObservation::HasLocalAddress;
    if (ArAleObservation::U32(v,FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_REMOTE_ADDRESS,&s.RemoteAddress)) s.FixedPresence |= ArAleObservation::HasRemoteAddress;
    if (ArAleObservation::U16(v,FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_LOCAL_PORT,&s.LocalPort)) s.FixedPresence |= ArAleObservation::HasLocalPort;
    if (ArAleObservation::U16(v,FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_REMOTE_PORT,&s.RemotePort)) s.FixedPresence |= ArAleObservation::HasRemotePort;
    return (s.FixedPresence & ArAleObservation::HasFlags)!=0;
}
static bool Unredirected(const FWPS_INCOMING_METADATA_VALUES0* m) {
    if (!FWPS_IS_METADATA_FIELD_PRESENT(m,FWPS_METADATA_FIELD_REDIRECT_RECORD_HANDLE)) return true;
    void* prior=nullptr;
    return FwpsQueryConnectionRedirectState0(m->redirectRecords,gRedirect,&prior)==FWPS_CONNECTION_NOT_REDIRECTED;
}
static bool UnchangedRule(const FWPS_INCOMING_VALUES0* v,const AR_POLICY_V12* wire,UINT32 ordinal) {
    const bool redirect=v->layerId==FWPS_LAYER_ALE_CONNECT_REDIRECT_V4;
    if (!redirect && v->layerId!=FWPS_LAYER_ALE_AUTH_CONNECT_V4) return false;
    const UINT32 appIndex=redirect?FWPS_FIELD_ALE_CONNECT_REDIRECT_V4_ALE_APP_ID:FWPS_FIELD_ALE_AUTH_CONNECT_V4_ALE_APP_ID;
    const UINT32 protoIndex=redirect?FWPS_FIELD_ALE_CONNECT_REDIRECT_V4_IP_PROTOCOL:FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_PROTOCOL;
    const UINT32 flagsIndex=redirect?FWPS_FIELD_ALE_CONNECT_REDIRECT_V4_FLAGS:FWPS_FIELD_ALE_AUTH_CONNECT_V4_FLAGS;
    if (appIndex>=v->valueCount || protoIndex>=v->valueCount || flagsIndex>=v->valueCount || v->incomingValue[flagsIndex].value.type!=FWP_UINT32) return false;
    const auto& app=v->incomingValue[appIndex].value;
    const auto& proto=v->incomingValue[protoIndex].value;
    if (app.type!=FWP_BYTE_BLOB_TYPE || !app.byteBlob || !ArOwnerObservationMatch::ValidApp(app.byteBlob->data,app.byteBlob->size) ||
        proto.type!=FWP_UINT8 || proto.uint8!=IPPROTO_TCP) return false;
    KIRQL irql; KeAcquireSpinLock(&Lock,&irql);
    const bool allowed=State.Running && Barrier && (wire==CurrentWire || wire==NextWire) &&
        !Affected(app.byteBlob->data,app.byteBlob->size) &&
        ArOwnerObservationMatch::First(wire->Policy.Rules,wire->Policy.RuleCount,app.byteBlob->data,app.byteBlob->size)==ordinal &&
        ordinal<wire->Policy.RuleCount && wire->Policy.Rules[ordinal].Action==ArDirect;
    KeReleaseSpinLock(&Lock,irql); return allowed;
}
// 1 exact old Direct soft-permit, 2 new Direct blocked at admission barrier, 0 no override.
static UINT32 DataAuth(const FWPS_INCOMING_VALUES0* v,const FWPS_INCOMING_METADATA_VALUES0* m,FWPS_CLASSIFY_OUT0* out,bool direct) {
    if (!(out->rights & FWPS_RIGHT_ACTION_WRITE)) return 0;
    ArAleObservation::Sample s={}; const UINT8* app=nullptr; UINT32 bytes=0;
    if (!Auth(v,m,s,&app,&bytes) || (s.FixedFlags & FWP_CONDITION_FLAG_IS_LOOPBACK)) return 0;
    if (!Unredirected(m)) return 0;
    KIRQL irql; KeAcquireSpinLock(&Lock,&irql); UINT32 result=0;
    if (State.Running && Barrier && direct && Affected(app,bytes) && s.Kind==ArAleObservation::Initial) {
        out->actionType=FWP_ACTION_BLOCK; out->rights &= ~FWPS_RIGHT_ACTION_WRITE; result=2;
    } else if (State.Running && s.Kind==ArAleObservation::Reauthorize && Full(s) && FixedFieldsValid(s.FixedPresence,true)) {
        constexpr UINT32 reasons=FWP_CONDITION_REAUTHORIZE_REASON_POLICY_CHANGE|FWP_CONDITION_REAUTHORIZE_REASON_NEW_NEXTHOP_INTERFACE;
        const int found=Find(s,app,bytes);
        if (found>=0 && (s.Reason & FWP_CONDITION_REAUTHORIZE_REASON_POLICY_CHANGE) && !(s.Reason & ~reasons)) {
            const unsigned i=static_cast<unsigned>(found); auto& e=State.Entries[i];
            if (Bindings[i].Process && Lifetimes[i].Owned && !Lifetimes[i].Associating && State.Eligible(e.Cookie,e.Id,true,Barrier || Revision>e.Revision)) {
                out->actionType=FWP_ACTION_PERMIT; result=1;
            }
        }
    }
    KeReleaseSpinLock(&Lock,irql); return result;
}
static void Default(const FWPS_INCOMING_VALUES0* v,const FWPS_INCOMING_METADATA_VALUES0* m,FWPS_CLASSIFY_OUT0* out) {
    ArAleObservation::Sample s={}; const UINT8* app=nullptr; UINT32 bytes=0;
    if (!Auth(v,m,s,&app,&bytes)) {
        KIRQL irql; KeAcquireSpinLock(&Lock,&irql);
        if (State.Running) { Coverage.Add(app,bytes); out->actionType=FWP_ACTION_BLOCK; out->rights &= ~FWPS_RIGHT_ACTION_WRITE; }
        KeReleaseSpinLock(&Lock,irql); return;
    }
    if (s.Kind!=ArAleObservation::Initial || (s.FixedFlags & FWP_CONDITION_FLAG_IS_LOOPBACK)) return;
    if (!Unredirected(m)) {
        KIRQL irql; KeAcquireSpinLock(&Lock,&irql); if (State.Running) Coverage.Add(app,bytes); KeReleaseSpinLock(&Lock,irql); return;
    }
    KIRQL irql; KeAcquireSpinLock(&Lock,&irql);
    const AR_POLICY_V12* source=nullptr;
    const bool relay=State.Running && CurrentWire && CurrentWire->Policy.ProxyPid && s.ProcessId==CurrentWire->Policy.ProxyPid;
    if (State.Running && !relay) {
        if (ArOwnerDirectPolicy::Role(CurrentWire,app,bytes)==4) source=CurrentWire;
        else if (Barrier && !Affected(app,bytes) && ArOwnerDirectPolicy::Role(NextWire,app,bytes)==4) source=NextWire;
        if (source) { s.NativeRevision=source->Policy.Header.Revision; RtlCopyMemory(s.PublicationId,source->PublicationId,16); }
        else { Coverage.Add(app,bytes); out->actionType=FWP_ACTION_BLOCK; out->rights &= ~FWPS_RIGHT_ACTION_WRITE; }
    }
    KeReleaseSpinLock(&Lock,irql);
    if (source) Initial(s,app,bytes,Origin::DefaultDirect,out);
}
static void Explicit(const FWPS_INCOMING_VALUES0* v,const FWPS_INCOMING_METADATA_VALUES0* m,const AR_POLICY_V12* wire,FWPS_CLASSIFY_OUT0* out) {
    ArAleObservation::Sample s={}; const UINT8* app=nullptr; UINT32 bytes=0;
    const bool valid=Auth(v,m,s,&app,&bytes);
    if (valid && s.Kind!=ArAleObservation::Initial) return;
    if (valid && wire->Policy.ProxyPid && s.ProcessId==wire->Policy.ProxyPid) return;
    if (valid && Unredirected(m)) {
        s.NativeRevision=wire->Policy.Header.Revision; RtlCopyMemory(s.PublicationId,wire->PublicationId,16);
        Initial(s,app,bytes,Origin::ExplicitDirect,out);
    } else if (!(s.FixedFlags & FWP_CONDITION_FLAG_IS_LOOPBACK)) {
        KIRQL irql; KeAcquireSpinLock(&Lock,&irql);
        if (State.Running) {
            Coverage.Add(app,bytes);
            if (Barrier && Affected(app,bytes)) { out->actionType=FWP_ACTION_BLOCK; out->rights &= ~FWPS_RIGHT_ACTION_WRITE; }
        }
        KeReleaseSpinLock(&Lock,irql);
    }
}
static void UnsupportedInitial(const UINT8* app,UINT32 bytes) {
    KIRQL irql; KeAcquireSpinLock(&Lock,&irql);
    if (State.Running && !Barrier) Coverage.Add(app,bytes);
    KeReleaseSpinLock(&Lock,irql);
}
static NTSTATUS NTAPI Notify(FWPS_CALLOUT_NOTIFY_TYPE,const GUID*,FWPS_FILTER1*) { return STATUS_SUCCESS; }
static void NTAPI Guard(const FWPS_INCOMING_VALUES0* v,const FWPS_INCOMING_METADATA_VALUES0* m,void*,const void*,const FWPS_FILTER1* f,UINT64,FWPS_CLASSIFY_OUT0* out) {
    if (!(out->rights & FWPS_RIGHT_ACTION_WRITE)) return;
    out->actionType=FWP_ACTION_CONTINUE;
    if (!ExAcquireRundownProtection(&gRundown)) return;
    if (f->filterId==GuardFilter && !DataAuth(v,m,out,true)) Default(v,m,out);
    ExReleaseRundownProtection(&gRundown);
}
static NTSTATUS AddGuard(HANDLE engine,PDEVICE_OBJECT device) {
    FWPS_CALLOUT1 runtime={}; runtime.calloutKey=GuardKey; runtime.classifyFn=Guard; runtime.notifyFn=Notify;
    NTSTATUS status=FwpsCalloutRegister1(device,&runtime,&GuardId);
    if (NT_SUCCESS(status)) {
        FWPM_CALLOUT0 managed={}; managed.calloutKey=GuardKey; managed.providerKey=const_cast<GUID*>(&AR_PROVIDER);
        managed.displayData.name=const_cast<PWCHAR>(L"Winflux candidate default Direct barrier"); managed.applicableLayer=FWPM_LAYER_ALE_AUTH_CONNECT_V4;
        status=FwpmCalloutAdd0(engine,&managed,nullptr,nullptr);
    }
    return status;
}
static NTSTATUS AddGuardFilter(HANDLE engine,FWPM_FILTER_CONDITION0* conditions) {
    FWPM_FILTER0 f={}; f.filterKey=GuardFilterKey; f.providerKey=const_cast<GUID*>(&AR_PROVIDER); f.subLayerKey=AR_SUBLAYER;
    f.layerKey=FWPM_LAYER_ALE_AUTH_CONNECT_V4; f.numFilterConditions=2; f.filterCondition=conditions;
    f.displayData.name=const_cast<PWCHAR>(L"Winflux candidate unmatched Direct barrier");
    UINT64 weight=0; f.weight.type=FWP_UINT64; f.weight.uint64=&weight;
    f.action.type=FWP_ACTION_CALLOUT_TERMINATING; f.action.calloutKey=GuardKey;
    return FwpmFilterAdd0(engine,&f,nullptr,&GuardFilter);
}
static void ClearGuardFilter() { GuardFilter=0; }
static NTSTATUS UnregisterGuard() {
    if (!GuardId) return STATUS_SUCCESS;
    const NTSTATUS status=FwpsCalloutUnregisterById0(GuardId);
    if (NT_SUCCESS(status)) GuardId=0;
    return status;
}
}
#endif
