// SPDX-License-Identifier: MPL-2.0
#pragma once
// Included only in Wfp.cpp after its immutable publication helpers.
#if AR_ENABLE_OWNER_OBSERVATION
#if (!AR_ENABLE_AUTH_RESULT_TRACE && !AR_ENABLE_DAILY_APPLY_CANDIDATE) || AR_ENABLE_DIRECT_KEEP_EXPERIMENT || AR_ENABLE_LIFETIME_OBSERVATION || AR_ENABLE_ALE_OBSERVATION
#error Owner observation must be isolated from the fixed lifetime/keeper variants
#endif
namespace ArOwnerObservation {
static const GUID SubLayer = {0x6904d370,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}};
static const GUID Keys[3] = {
 {0x6904d371,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}},
 {0x6904d372,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}},
 {0x6904d373,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}} };
static const GUID FilterKeys[3] = {
 {0x6904d381,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}},
 {0x6904d382,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}},
 {0x6904d383,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}} };
static const GUID* Layers[3] = {&FWPM_LAYER_ALE_AUTH_CONNECT_V4,
 &FWPM_LAYER_ALE_FLOW_ESTABLISHED_V4, &FWPM_LAYER_ALE_ENDPOINT_CLOSURE_V4};
struct Fields {
    UINT16 Layer;
    UINT32 App, Protocol, Flags, Reason, Local, Remote, LocalPort, RemotePort, Direction;
};
static const Fields FieldMap[3] = {
    {FWPS_LAYER_ALE_AUTH_CONNECT_V4, FWPS_FIELD_ALE_AUTH_CONNECT_V4_ALE_APP_ID,
     FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_PROTOCOL, FWPS_FIELD_ALE_AUTH_CONNECT_V4_FLAGS,
     FWPS_FIELD_ALE_AUTH_CONNECT_V4_REAUTHORIZE_REASON, FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_LOCAL_ADDRESS,
     FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_REMOTE_ADDRESS, FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_LOCAL_PORT,
     FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_REMOTE_PORT, ~UINT32(0)},
    {FWPS_LAYER_ALE_FLOW_ESTABLISHED_V4, FWPS_FIELD_ALE_FLOW_ESTABLISHED_V4_ALE_APP_ID,
     FWPS_FIELD_ALE_FLOW_ESTABLISHED_V4_IP_PROTOCOL, FWPS_FIELD_ALE_FLOW_ESTABLISHED_V4_FLAGS,
     ~UINT32(0), FWPS_FIELD_ALE_FLOW_ESTABLISHED_V4_IP_LOCAL_ADDRESS,
     FWPS_FIELD_ALE_FLOW_ESTABLISHED_V4_IP_REMOTE_ADDRESS, FWPS_FIELD_ALE_FLOW_ESTABLISHED_V4_IP_LOCAL_PORT,
     FWPS_FIELD_ALE_FLOW_ESTABLISHED_V4_IP_REMOTE_PORT, FWPS_FIELD_ALE_FLOW_ESTABLISHED_V4_DIRECTION},
    {FWPS_LAYER_ALE_ENDPOINT_CLOSURE_V4, FWPS_FIELD_ALE_ENDPOINT_CLOSURE_V4_ALE_APP_ID,
     FWPS_FIELD_ALE_ENDPOINT_CLOSURE_V4_IP_PROTOCOL, FWPS_FIELD_ALE_ENDPOINT_CLOSURE_V4_FLAGS,
     ~UINT32(0), FWPS_FIELD_ALE_ENDPOINT_CLOSURE_V4_IP_LOCAL_ADDRESS,
     FWPS_FIELD_ALE_ENDPOINT_CLOSURE_V4_IP_REMOTE_ADDRESS, FWPS_FIELD_ALE_ENDPOINT_CLOSURE_V4_IP_LOCAL_PORT,
     FWPS_FIELD_ALE_ENDPOINT_CLOSURE_V4_IP_REMOTE_PORT, ~UINT32(0)} };
static UINT32 Callouts[3];
static UINT64 Filters[3];
static GUID Provider;
static UINT8 OwnerSid[AR_SID_BYTES];
static UINT32 SidBytes;
static bool Bound, Candidate;
#if AR_ENABLE_AUTH_RESULT_TRACE
static INT64 LoadQpc;
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
static const EVENT_DESCRIPTOR Event = {3,2,0,4,0,0,1}; // same redacted layout; Reserved carries refusal-free lifetime facts
#else
static const EVENT_DESCRIPTOR Event = {3,1,0,4,0,0,1};
#endif
#endif
enum Evidence : UINT32 { StablePublication=1, InitialAuth=2, SubjectPid=4,
    OriginalThread=8, AttachedProcess=16, CreationObserved=32, OwnedFilter=64,
    CanonicalApp=128, Loopback=256, Relay=512 };
struct Record {
    ArAleObservation::Sample Input;
    UINT32 LayerId, ObservationKind, Action, Rights;
    INT64 LoadQpc, QpcFrequency, WriteFailuresBefore, CapDropsBefore;
    UINT32 DirectionType, Direction, NativePresence, Reserved;
    UINT32 AppBytes, SidBytes, Projection, Evidence; // Projection: 0 unknown, 1/2/3 rule, 4 default Direct
    UINT64 InitialCreation; // transient same-callback observation, NOT a durable process/flow binding
};
static_assert(sizeof(Record)==240 && FIELD_OFFSET(Record, AppBytes)==216 &&
    FIELD_OFFSET(Record, InitialCreation)==232, "Owner observation v1 layout");
static void Snapshot(Record& r, const UINT8* app) {
    KIRQL irql; KeAcquireSpinLock(&gLock, &irql);
    // Publication roots outlive all callbacks; copy under the same publication lock.
    const auto p = ActivePublication;
    if (p && ProxyReady(p) && p->Wire.Policy.SidBytes==SidBytes &&
        RtlCompareMemory(p->Wire.Policy.OwnerSid, OwnerSid, SidBytes)==SidBytes) {
        r.Evidence |= StablePublication;
        r.Input.NativeRevision=p->Wire.Policy.Header.Revision;
        RtlCopyMemory(r.Input.PublicationId,p->Wire.PublicationId,16);
        if ((r.Evidence & CanonicalApp) && (r.Input.FixedPresence & ArAleObservation::HasFlags) && !(r.Evidence & Loopback)) {
            r.Projection=4;
            const UINT32 i=ArOwnerObservationMatch::First(p->Wire.Policy.Rules,p->Wire.Policy.RuleCount,
                app,r.AppBytes);
            if (i!=ArOwnerObservationMatch::None) { r.Input.RuleOrdinal=i; r.Projection=p->Wire.Policy.Rules[i].Action; }
            if (r.Input.ProcessId && r.Input.ProcessId==p->Wire.Policy.ProxyPid) {
                r.Evidence |= Relay; r.Projection=0;
            }
        }
    }
    KeReleaseSpinLock(&gLock,irql);
}
static NTSTATUS NTAPI Notify(FWPS_CALLOUT_NOTIFY_TYPE, const GUID*, FWPS_FILTER1*) { return STATUS_SUCCESS; }
static void NTAPI Inspect(const FWPS_INCOMING_VALUES0* v, const FWPS_INCOMING_METADATA_VALUES0* m,
    void*, const void*, const FWPS_FILTER1* filter, UINT64 flowContext, FWPS_CLASSIFY_OUT0* out) {
    UNREFERENCED_PARAMETER(flowContext);
    if (out->rights & FWPS_RIGHT_ACTION_WRITE) out->actionType=FWP_ACTION_CONTINUE;
    if (!ExAcquireRundownProtection(&gRundown)) return;
    const UINT64 kind=filter->context;
    if (kind>=1 && kind<=3) {
        const unsigned index=static_cast<unsigned>(kind-1);
        const auto& f=FieldMap[index];
        if (filter->filterId==Filters[index] && v->layerId==f.Layer &&
            f.App<v->valueCount && f.Protocol<v->valueCount &&
            v->incomingValue[f.Protocol].value.type==FWP_UINT8 &&
            v->incomingValue[f.Protocol].value.uint8==IPPROTO_TCP) {
            Record r={}; auto& s=r.Input;
            ArAleObservation::FillMetadata(s,m);
            s.FilterId=filter->filterId; s.RuleOrdinal=~UINT32(0);
            r.LayerId=v->layerId; r.ObservationKind=static_cast<UINT32>(kind);
            r.Action=static_cast<UINT32>(out->actionType); r.Rights=out->rights;
#if AR_ENABLE_AUTH_RESULT_TRACE
            r.LoadQpc=LoadQpc;
#endif
            r.SidBytes=SidBytes; r.Evidence=OwnedFilter;
            const auto& app=v->incomingValue[f.App].value;
            const UINT8* appData=nullptr;
            if (app.type==FWP_BYTE_BLOB_TYPE && app.byteBlob &&
                ArOwnerObservationMatch::ValidApp(app.byteBlob->data,app.byteBlob->size)) {
                appData=app.byteBlob->data; r.AppBytes=app.byteBlob->size; r.Evidence |= CanonicalApp;
            }
            s.FixedTypes[0]=ArAleObservation::TypeOf(v,f.Flags); s.FixedTypes[1]=ArAleObservation::TypeOf(v,f.Reason);
            s.FixedTypes[2]=ArAleObservation::TypeOf(v,f.Local); s.FixedTypes[3]=ArAleObservation::TypeOf(v,f.Remote);
            s.FixedTypes[4]=ArAleObservation::TypeOf(v,f.LocalPort); s.FixedTypes[5]=ArAleObservation::TypeOf(v,f.RemotePort);
            if (ArAleObservation::U32(v,f.Flags,&s.FixedFlags)) {
                s.FixedPresence |= ArAleObservation::HasFlags;
                if (kind==1) s.Kind=(s.FixedFlags & FWP_CONDITION_FLAG_IS_REAUTHORIZE)?ArAleObservation::Reauthorize:ArAleObservation::Initial;
                if (s.FixedFlags & FWP_CONDITION_FLAG_IS_LOOPBACK) r.Evidence |= Loopback;
            }
            if (ArAleObservation::U32(v,f.Reason,&s.Reason)) s.FixedPresence |= ArAleObservation::HasReason;
            if (ArAleObservation::U32(v,f.Local,&s.LocalAddress)) s.FixedPresence |= ArAleObservation::HasLocalAddress;
            if (ArAleObservation::U32(v,f.Remote,&s.RemoteAddress)) s.FixedPresence |= ArAleObservation::HasRemoteAddress;
            if (ArAleObservation::U16(v,f.LocalPort,&s.LocalPort)) s.FixedPresence |= ArAleObservation::HasLocalPort;
            if (ArAleObservation::U16(v,f.RemotePort,&s.RemotePort)) s.FixedPresence |= ArAleObservation::HasRemotePort;
            r.DirectionType=ArAleObservation::TypeOf(v,f.Direction);
            ArAleObservation::U32(v,f.Direction,&r.Direction);
            if (FWPS_IS_METADATA_FIELD_PRESENT(m,FWPS_METADATA_FIELD_TRANSPORT_ENDPOINT_HANDLE)) r.NativePresence |= 1;
            if (FWPS_IS_METADATA_FIELD_PRESENT(m,FWPS_METADATA_FIELD_PARENT_ENDPOINT_HANDLE)) r.NativePresence |= 2;
            if (FWPS_IS_METADATA_FIELD_PRESENT(m,FWPS_METADATA_FIELD_FLOW_HANDLE)) r.NativePresence |= 4;
            if (FWPS_IS_METADATA_FIELD_PRESENT(m,FWPS_METADATA_FIELD_COMPARTMENT_ID)) r.NativePresence |= 8;
            if (FWPS_IS_METADATA_FIELD_PRESENT(m,FWPS_METADATA_FIELD_PROCESS_ID)) r.NativePresence |= 16;
            if (FWPS_IS_METADATA_FIELD_PRESENT(m,FWPS_METADATA_FIELD_PACKET_DIRECTION)) r.NativePresence |= 32;
            if (s.Kind==ArAleObservation::Initial && (r.Evidence & CanonicalApp)) {
                r.Evidence |= InitialAuth;
                if ((r.NativePresence & 16) && s.ProcessId) {
                    r.Evidence |= SubjectPid;
                    if (reinterpret_cast<UINT64>(PsGetCurrentProcessId())==s.ProcessId) r.Evidence |= OriginalThread;
                    auto process=PsGetCurrentProcess();
                    if (reinterpret_cast<UINT64>(PsGetProcessId(process))==s.ProcessId) r.Evidence |= AttachedProcess;
                    if ((r.Evidence & (OriginalThread|AttachedProcess))==(OriginalThread|AttachedProcess)) {
                        r.InitialCreation=static_cast<UINT64>(PsGetProcessCreateTimeQuadPart(process));
                        if (r.InitialCreation) r.Evidence |= CreationObserved;
                    }
                }
            }
            Snapshot(r,appData); // per-event projection, never an authorization result or a lifetime join
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
#if AR_ENABLE_AUTH_RESULT_TRACE
            const UINT32 beforeClose=r.ObservationKind==3 && flowContext ? ArOwnerDirect::LifetimeEvidence(s,appData,r.AppBytes,flowContext) : 0;
#endif
            ArOwnerDirect::Observe(r.ObservationKind,s,appData,r.AppBytes,r.DirectionType,r.Direction,flowContext);
#if AR_ENABLE_AUTH_RESULT_TRACE
            r.Reserved=ArOwnerDirect::LifetimeEvidence(s,appData,r.AppBytes,flowContext);
            // A matched cookie can disappear only through Delete-confirmed recycling.
            if ((beforeClose & 1) && (!(r.Reserved & 1) || (r.Reserved & 16))) r.Reserved |= 32;
#endif
            if (r.Evidence & StablePublication) {
                if (!(r.Evidence & CanonicalApp) || !(s.FixedPresence & ArAleObservation::HasFlags)) ArOwnerDirect::UnsupportedInitial(appData,r.AppBytes);
            }
#endif
#if AR_ENABLE_AUTH_RESULT_TRACE
            ArAuthResultTrace::Publish(r,Event);
#endif
        }
    }
    ExReleaseRundownProtection(&gRundown);
}
static NTSTATUS Add(HANDLE engine, const GUID* provider, PDEVICE_OBJECT device) {
    Provider=*provider;
#if AR_ENABLE_AUTH_RESULT_TRACE
    LoadQpc=KeQueryPerformanceCounter(nullptr).QuadPart;
#endif
    FWPM_SUBLAYER0 sub={}; sub.subLayerKey=SubLayer; sub.providerKey=&Provider;
    sub.displayData.name=const_cast<PWCHAR>(L"Winflux owner IPv4 TCP observation"); sub.weight=0x9000;
    NTSTATUS status=FwpmSubLayerAdd0(engine,&sub,nullptr);
    for (unsigned i=0;i<3 && NT_SUCCESS(status);++i) {
        FWPS_CALLOUT1 runtime={}; runtime.calloutKey=Keys[i]; runtime.classifyFn=Inspect; runtime.notifyFn=Notify;
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
        if (i==2) runtime.flowDeleteFn=ArOwnerDirect::FlowDelete;
#endif
        status=FwpsCalloutRegister1(device,&runtime,&Callouts[i]);
        if (!NT_SUCCESS(status)) break;
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
        if (i==2) ArOwnerDirect::SetLifetimeCallout(Callouts[i]);
#endif
        FWPM_CALLOUT0 managed={}; managed.calloutKey=Keys[i]; managed.providerKey=&Provider;
        managed.displayData.name=sub.displayData.name; managed.applicableLayer=*Layers[i];
        status=FwpmCalloutAdd0(engine,&managed,nullptr,nullptr);
    }
    #if AR_ENABLE_OWNER_DIRECT_CANDIDATE
    if (NT_SUCCESS(status)) status=ArOwnerDirect::AddGuard(engine,device);
    #endif
    return status;
}
// First Activate transaction only; stable filters are never in the policy Filters[] list.
static NTSTATUS Prepare(HANDLE engine, const AR_POLICY& p) {
    if (Bound) return p.SidBytes==SidBytes && RtlCompareMemory(p.OwnerSid,OwnerSid,SidBytes)==SidBytes ? STATUS_SUCCESS : STATUS_INVALID_OWNER;
    Candidate=true; SidBytes=p.SidBytes; RtlCopyMemory(OwnerSid,p.OwnerSid,SidBytes);
    UCHAR aclBytes[sizeof(ACL)+sizeof(ACCESS_ALLOWED_ACE)+AR_SID_BYTES]={};
    UCHAR sdBytes[256]={}; SECURITY_DESCRIPTOR absolute={};
    auto acl=reinterpret_cast<PACL>(aclBytes);
    NTSTATUS status=RtlCreateAcl(acl,sizeof(aclBytes),ACL_REVISION);
    if (NT_SUCCESS(status)) status=RtlAddAccessAllowedAce(acl,ACL_REVISION,FWP_ACTRL_MATCH_FILTER,OwnerSid);
    if (NT_SUCCESS(status)) status=RtlCreateSecurityDescriptor(&absolute,SECURITY_DESCRIPTOR_REVISION);
    if (NT_SUCCESS(status)) status=RtlSetDaclSecurityDescriptor(&absolute,TRUE,acl,FALSE);
    ULONG sdSize=sizeof(sdBytes);
    if (NT_SUCCESS(status)) status=RtlAbsoluteToSelfRelativeSD(&absolute,sdBytes,&sdSize);
    for (unsigned i=0;i<3 && NT_SUCCESS(status);++i) {
        FWP_BYTE_BLOB owner={sdSize,sdBytes}; FWPM_FILTER_CONDITION0 conditions[2]={};
        conditions[0].fieldKey=FWPM_CONDITION_ALE_USER_ID; conditions[0].matchType=FWP_MATCH_EQUAL;
        conditions[0].conditionValue.type=FWP_SECURITY_DESCRIPTOR_TYPE; conditions[0].conditionValue.sd=&owner;
        conditions[1].fieldKey=FWPM_CONDITION_IP_PROTOCOL; conditions[1].matchType=FWP_MATCH_EQUAL;
        conditions[1].conditionValue.type=FWP_UINT8; conditions[1].conditionValue.uint8=IPPROTO_TCP;
        FWPM_FILTER0 filter={}; filter.filterKey=FilterKeys[i]; filter.providerKey=&Provider; filter.subLayerKey=SubLayer;
        filter.layerKey=*Layers[i]; filter.displayData.name=const_cast<PWCHAR>(L"Winflux owner observation");
        filter.numFilterConditions=2; filter.filterCondition=conditions; filter.weight.type=FWP_UINT8; filter.weight.uint8=15;
        filter.action.type=FWP_ACTION_CALLOUT_INSPECTION; filter.action.calloutKey=Keys[i]; filter.rawContext=i+1;
        status=FwpmFilterAdd0(engine,&filter,nullptr,&Filters[i]);
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
        if (i==0 && NT_SUCCESS(status)) status=ArOwnerDirect::AddGuardFilter(engine,conditions);
#endif
    }
    return status;
}
static void Finish(NTSTATUS status) {
    if (!Candidate) return;
    if (NT_SUCCESS(status) || status==AR_OUTCOME_UNKNOWN) Bound=true;
    else {
        RtlZeroMemory(Filters,sizeof(Filters)); RtlZeroMemory(OwnerSid,sizeof(OwnerSid)); SidBytes=0;
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
        ArOwnerDirect::ClearGuardFilter();
#endif
    }
    Candidate=false;
}
static void Unregister() {
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
    ArOwnerDirect::UnregisterGuard();
#endif
    for (unsigned i=3;i>0;--i) if (Callouts[i-1]) {
        FwpsCalloutUnregisterById0(Callouts[i-1]); Callouts[i-1]=0;
    }
}
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
static NTSTATUS TryUnregister() {
    NTSTATUS status=ArOwnerDirect::UnregisterGuard();
    if (!NT_SUCCESS(status)) return status;
    for (unsigned i=3;i>0;--i) if (Callouts[i-1]) {
        status=FwpsCalloutUnregisterById0(Callouts[i-1]);
        if (!NT_SUCCESS(status)) return status;
        Callouts[i-1]=0;
        if (i-1==2) ArOwnerDirect::SetLifetimeCallout(0);
    }
    return STATUS_SUCCESS;
}
#endif
} // namespace ArOwnerObservation
#endif
