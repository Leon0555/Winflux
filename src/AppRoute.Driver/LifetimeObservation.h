// SPDX-License-Identifier: MPL-2.0
#pragma once
#ifndef AR_ENABLE_LIFETIME_OBSERVATION
#define AR_ENABLE_LIFETIME_OBSERVATION 0
#endif
#if AR_ENABLE_LIFETIME_OBSERVATION != 0 && AR_ENABLE_LIFETIME_OBSERVATION != 1
#error AR_ENABLE_LIFETIME_OBSERVATION must be 0 or 1
#endif
#if AR_ENABLE_LIFETIME_OBSERVATION
#if !AR_ENABLE_AUTH_RESULT_TRACE
#error Lifetime observation requires the existing AUTH ETW transport
#endif
#include "DirectKeepState.h"
namespace ArLifetimeObservation {
static_assert(!ArDirectKeep::NativeJoinReady, "Observation never enables Direct preservation");
static const GUID SubLayer = {0x6904d34f,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}};
static const GUID Keys[3] = {
    {0x6904d350,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}},
    {0x6904d351,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}},
    {0x6904d352,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}} };
static const GUID FilterKeys[3] = {
    {0x6904d360,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}},
    {0x6904d361,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}},
    {0x6904d362,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}} };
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
static INT64 LoadQpc;
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
static const EVENT_DESCRIPTOR Event = {2,3,0,4,0,0,1};
#else
static const EVENT_DESCRIPTOR Event = {2,1,0,4,0,0,1};
#endif
struct Record {
    ArAleObservation::Sample Input; // revision unknown in v1/2; v3 slot holds aggregate notify source bits
    UINT32 LayerId;
    UINT32 ObservationKind; // 1 AUTH, 2 FLOW_ESTABLISHED, 3 ENDPOINT_CLOSURE
    UINT32 Action;
    UINT32 Rights;
    INT64 LoadQpc;
    INT64 QpcFrequency;
    INT64 WriteFailuresBefore;
    INT64 CapDropsBefore;
    UINT32 DirectionType;
    UINT32 Direction;
    UINT32 NativePresence; // 1 endpoint,2 parent,4 flow,8 compartment,16 PID,32 packet direction
    UINT32 Reserved; // v1 zero; v2/3 packed finite keeper diagnostic, no extra identity
};
static_assert(sizeof(Record) == 216 && FIELD_OFFSET(Record, LoadQpc) == 168 &&
    FIELD_OFFSET(Record, NativePresence) == 208, "Lifetime ETW v1 layout");
static NTSTATUS NTAPI Notify(FWPS_CALLOUT_NOTIFY_TYPE, const GUID*, FWPS_FILTER1*) { return STATUS_SUCCESS; }
static void NTAPI Inspect(const FWPS_INCOMING_VALUES0* v, const FWPS_INCOMING_METADATA_VALUES0* m,
    void*, const void*, const FWPS_FILTER1* filter, UINT64, FWPS_CLASSIFY_OUT0* out) {
    if (out->rights & FWPS_RIGHT_ACTION_WRITE) out->actionType = FWP_ACTION_CONTINUE;
    if (!ExAcquireRundownProtection(&gRundown)) return;
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
    bool scoped = false;
#endif
    const UINT64 kind = filter->context;
    if (kind >= 1 && kind <= 3) {
        const unsigned index = static_cast<unsigned>(kind - 1);
        const auto& f = FieldMap[index];
        // Own immutable three-condition filter is the owner proof. Recheck app
        // and protocol types; missing identity never widens observation scope.
        if (filter->filterId == Filters[index] && v->layerId == f.Layer &&
            f.App < v->valueCount && f.Protocol < v->valueCount) {
            const auto& app = v->incomingValue[f.App].value;
            const auto& protocol = v->incomingValue[f.Protocol].value;
            if (app.type == FWP_BYTE_BLOB_TYPE && app.byteBlob && app.byteBlob->data &&
                app.byteBlob->size == sizeof(ArAuthResultTrace::FixtureA) &&
                RtlCompareMemory(app.byteBlob->data, ArAuthResultTrace::FixtureA, sizeof(ArAuthResultTrace::FixtureA)) == sizeof(ArAuthResultTrace::FixtureA) &&
                protocol.type == FWP_UINT8 && protocol.uint8 == IPPROTO_TCP) {
                Record record = {};
                auto& s = record.Input;
                ArAleObservation::FillMetadata(s, m);
                s.FilterId = filter->filterId; s.RuleOrdinal = ~UINT32(0);
                s.FixedTypes[0] = ArAleObservation::TypeOf(v, f.Flags);
                s.FixedTypes[1] = ArAleObservation::TypeOf(v, f.Reason);
                s.FixedTypes[2] = ArAleObservation::TypeOf(v, f.Local);
                s.FixedTypes[3] = ArAleObservation::TypeOf(v, f.Remote);
                s.FixedTypes[4] = ArAleObservation::TypeOf(v, f.LocalPort);
                s.FixedTypes[5] = ArAleObservation::TypeOf(v, f.RemotePort);
                if (ArAleObservation::U32(v, f.Flags, &s.FixedFlags)) {
                    s.FixedPresence |= ArAleObservation::HasFlags;
                    if (kind == 1) s.Kind = (s.FixedFlags & FWP_CONDITION_FLAG_IS_REAUTHORIZE) ? ArAleObservation::Reauthorize : ArAleObservation::Initial;
                }
                if (ArAleObservation::U32(v, f.Reason, &s.Reason)) s.FixedPresence |= ArAleObservation::HasReason;
                if (ArAleObservation::U32(v, f.Local, &s.LocalAddress)) s.FixedPresence |= ArAleObservation::HasLocalAddress;
                if (ArAleObservation::U32(v, f.Remote, &s.RemoteAddress)) s.FixedPresence |= ArAleObservation::HasRemoteAddress;
                if (ArAleObservation::U16(v, f.LocalPort, &s.LocalPort)) s.FixedPresence |= ArAleObservation::HasLocalPort;
                if (ArAleObservation::U16(v, f.RemotePort, &s.RemotePort)) s.FixedPresence |= ArAleObservation::HasRemotePort;
                record.LayerId = v->layerId; record.ObservationKind = static_cast<UINT32>(kind);
                record.Action = static_cast<UINT32>(out->actionType); record.Rights = out->rights;
                record.LoadQpc = LoadQpc; record.DirectionType = ArAleObservation::TypeOf(v, f.Direction);
                ArAleObservation::U32(v, f.Direction, &record.Direction);
                if (FWPS_IS_METADATA_FIELD_PRESENT(m, FWPS_METADATA_FIELD_TRANSPORT_ENDPOINT_HANDLE)) record.NativePresence |= 1;
                if (FWPS_IS_METADATA_FIELD_PRESENT(m, FWPS_METADATA_FIELD_PARENT_ENDPOINT_HANDLE)) record.NativePresence |= 2;
                if (FWPS_IS_METADATA_FIELD_PRESENT(m, FWPS_METADATA_FIELD_FLOW_HANDLE)) record.NativePresence |= 4;
                if (FWPS_IS_METADATA_FIELD_PRESENT(m, FWPS_METADATA_FIELD_COMPARTMENT_ID)) record.NativePresence |= 8;
                if (FWPS_IS_METADATA_FIELD_PRESENT(m, FWPS_METADATA_FIELD_PROCESS_ID)) record.NativePresence |= 16;
                if (FWPS_IS_METADATA_FIELD_PRESENT(m, FWPS_METADATA_FIELD_PACKET_DIRECTION)) record.NativePresence |= 32;
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
                scoped = true;
                record.Reserved = ArDirectKeepObserve(record.ObservationKind, &s, record.NativePresence, record.DirectionType, record.Direction);
                s.NativeRevision = ArDirectKeepNotifySources(); // output only, after decision
#endif
                ArAuthResultTrace::Publish(record, Event);
            }
        }
    }
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
    if (!scoped) ArDirectKeepRevoke();
#endif
    ExReleaseRundownProtection(&gRundown);
}
// Called inside the existing startup transaction, never from ArInstall/Apply.
static NTSTATUS Add(HANDLE engine, const GUID* provider, PDEVICE_OBJECT device) {
    LoadQpc = KeQueryPerformanceCounter(nullptr).QuadPart;
    FWPM_SUBLAYER0 sub = {}; sub.subLayerKey = SubLayer; sub.providerKey = const_cast<GUID*>(provider);
    sub.displayData.name = const_cast<PWCHAR>(L"Winflux fixed A lifetime observation"); sub.weight = 0x9000;
    NTSTATUS status = FwpmSubLayerAdd0(engine, &sub, nullptr);
    UCHAR aclBytes[sizeof(ACL) + sizeof(ACCESS_ALLOWED_ACE) + sizeof(ArAuthResultTrace::Owner)] = {};
    UCHAR sdBytes[256] = {}; SECURITY_DESCRIPTOR absolute = {};
    auto acl = reinterpret_cast<PACL>(aclBytes);
    if (NT_SUCCESS(status)) status = RtlCreateAcl(acl, sizeof(aclBytes), ACL_REVISION);
    if (NT_SUCCESS(status)) status = RtlAddAccessAllowedAce(acl, ACL_REVISION, FWP_ACTRL_MATCH_FILTER,
        const_cast<UINT8*>(ArAuthResultTrace::Owner));
    if (NT_SUCCESS(status)) status = RtlCreateSecurityDescriptor(&absolute, SECURITY_DESCRIPTOR_REVISION);
    if (NT_SUCCESS(status)) status = RtlSetDaclSecurityDescriptor(&absolute, TRUE, acl, FALSE);
    ULONG sdSize = sizeof(sdBytes);
    if (NT_SUCCESS(status)) status = RtlAbsoluteToSelfRelativeSD(&absolute, sdBytes, &sdSize);
    for (unsigned i = 0; i < 3 && NT_SUCCESS(status); ++i) {
        FWPS_CALLOUT1 runtime = {}; runtime.calloutKey = Keys[i]; runtime.classifyFn = Inspect; runtime.notifyFn = Notify;
        status = FwpsCalloutRegister1(device, &runtime, &Callouts[i]);
        if (!NT_SUCCESS(status)) break;
        FWPM_CALLOUT0 managed = {}; managed.calloutKey = Keys[i]; managed.providerKey = const_cast<GUID*>(provider);
        managed.displayData.name = sub.displayData.name; managed.applicableLayer = *Layers[i];
        status = FwpmCalloutAdd0(engine, &managed, nullptr, nullptr);
        if (!NT_SUCCESS(status)) break;
        FWP_BYTE_BLOB app = {sizeof(ArAuthResultTrace::FixtureA), reinterpret_cast<UINT8*>(const_cast<WCHAR*>(ArAuthResultTrace::FixtureA))};
        FWP_BYTE_BLOB owner = {sdSize, sdBytes};
        FWPM_FILTER_CONDITION0 conditions[3] = {};
        conditions[0].fieldKey = FWPM_CONDITION_ALE_APP_ID; conditions[0].matchType = FWP_MATCH_EQUAL;
        conditions[0].conditionValue.type = FWP_BYTE_BLOB_TYPE; conditions[0].conditionValue.byteBlob = &app;
        conditions[1].fieldKey = FWPM_CONDITION_ALE_USER_ID; conditions[1].matchType = FWP_MATCH_EQUAL;
        conditions[1].conditionValue.type = FWP_SECURITY_DESCRIPTOR_TYPE; conditions[1].conditionValue.sd = &owner;
        conditions[2].fieldKey = FWPM_CONDITION_IP_PROTOCOL; conditions[2].matchType = FWP_MATCH_EQUAL;
        conditions[2].conditionValue.type = FWP_UINT8; conditions[2].conditionValue.uint8 = IPPROTO_TCP;
        FWPM_FILTER0 filter = {}; filter.filterKey = FilterKeys[i]; filter.providerKey = const_cast<GUID*>(provider);
        filter.subLayerKey = SubLayer; filter.layerKey = *Layers[i]; filter.displayData.name = sub.displayData.name;
        filter.weight.type = FWP_UINT8; filter.weight.uint8 = 15;
        filter.numFilterConditions = 3; filter.filterCondition = conditions;
        filter.action.type = FWP_ACTION_CALLOUT_INSPECTION; filter.action.calloutKey = Keys[i]; filter.rawContext = i + 1;
        status = FwpmFilterAdd0(engine, &filter, nullptr, &Filters[i]);
    }
    return status; // caller aborts the transaction and follows ArWfpStop on failure
}
static void Unregister() {
    // Dynamic engine has closed: remove runtime entries in reverse startup order.
    for (unsigned i = 3; i > 0; --i) {
        if (Callouts[i - 1]) { FwpsCalloutUnregisterById0(Callouts[i - 1]); Callouts[i - 1] = 0; }
    }
}
} // namespace ArLifetimeObservation
#endif
