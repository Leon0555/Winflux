// SPDX-License-Identifier: MPL-2.0
#pragma once
#ifndef AR_ENABLE_OWNER_OBSERVATION
#define AR_ENABLE_OWNER_OBSERVATION 0
#endif
#if AR_ENABLE_OWNER_OBSERVATION != 0 && AR_ENABLE_OWNER_OBSERVATION != 1
#error AR_ENABLE_OWNER_OBSERVATION must be 0 or 1
#endif
// Internal diagnostic fields, NOT a wire ABI or a policy input. Cache and ETW
// result tracing have separate default-off build flags; no runtime/IOCTL switch.
#ifndef AR_ENABLE_ALE_OBSERVATION
#define AR_ENABLE_ALE_OBSERVATION 0
#endif
#if AR_ENABLE_ALE_OBSERVATION != 0 && AR_ENABLE_ALE_OBSERVATION != 1
#error AR_ENABLE_ALE_OBSERVATION must be 0 or 1
#endif
#ifndef AR_ENABLE_AUTH_RESULT_TRACE
#define AR_ENABLE_AUTH_RESULT_TRACE 0
#endif
#if AR_ENABLE_AUTH_RESULT_TRACE != 0 && AR_ENABLE_AUTH_RESULT_TRACE != 1
#error AR_ENABLE_AUTH_RESULT_TRACE must be 0 or 1
#endif

#if AR_ENABLE_ALE_OBSERVATION || AR_ENABLE_AUTH_RESULT_TRACE || AR_ENABLE_OWNER_OBSERVATION
namespace ArAleObservation {
constexpr LONG Capacity = 128;
enum : UINT32 {
    HasFlags = 1u, HasReason = 2u, HasLocalAddress = 4u,
    HasRemoteAddress = 8u, HasLocalPort = 16u, HasRemotePort = 32u
};
enum AuthKind : UINT32 { Unknown = 0, Initial = 1, Reauthorize = 2 };
struct Sample {
    // Written LAST. Nonzero means this append-only slot is fully committed.
    volatile LONG64 CommittedSequence;
    INT64 Counter;
    UINT64 MetadataPresence;
    UINT64 FilterId;
    UINT64 NativeRevision;
    UINT8 PublicationId[16];
    UINT32 RuleOrdinal;
    UINT32 Kind;
    UINT32 FixedPresence;
    UINT32 FixedTypes[6]; // flags, reason, local/remote address, local/remote port
    UINT32 FixedFlags;
    UINT32 Reason;
    UINT32 LocalAddress;
    UINT32 RemoteAddress;
    UINT16 LocalPort;
    UINT16 RemotePort;
    UINT64 ProcessId;
    UINT64 EndpointHandle;
    UINT64 ParentEndpointHandle;
    UINT64 FlowHandle;
    UINT32 Compartment;
    UINT32 PacketDirection;
};
static_assert(FIELD_OFFSET(Sample, CommittedSequence) == 0 && sizeof(Sample) % 8 == 0,
    "64-bit interlocked slot fields require aligned array stride");
// Static nonpaged image storage. No initialization/cleanup hooks or allocations.
// Inspection is debugger-only after an explicitly authorized diagnostic build;
// do not expose addresses/security objects through future user diagnostics.
#if AR_ENABLE_ALE_OBSERVATION
__declspec(align(8)) static Sample Samples[Capacity] = {};
static volatile LONG WriterBusy = 0;
static volatile LONG Count = 0;
__declspec(align(8)) static volatile LONG64 BusyDrops = 0;
__declspec(align(8)) static volatile LONG64 FullDrops = 0;
#endif

static inline bool U32(const FWPS_INCOMING_VALUES0* v, UINT32 index, UINT32* result) {
    if (index >= v->valueCount || v->incomingValue[index].value.type != FWP_UINT32) return false;
    *result = v->incomingValue[index].value.uint32; return true;
}
static inline bool U16(const FWPS_INCOMING_VALUES0* v, UINT32 index, UINT16* result) {
    if (index >= v->valueCount || v->incomingValue[index].value.type != FWP_UINT16) return false;
    *result = v->incomingValue[index].value.uint16; return true;
}
static inline UINT32 TypeOf(const FWPS_INCOMING_VALUES0* v, UINT32 index) {
    return index < v->valueCount ? static_cast<UINT32>(v->incomingValue[index].value.type) : ~UINT32(0);
}
static inline void FillMetadata(Sample& sample, const FWPS_INCOMING_METADATA_VALUES0* m) {
    sample.Counter = KeQueryPerformanceCounter(nullptr).QuadPart;
    sample.MetadataPresence = m->currentMetadataValues;
    if (FWPS_IS_METADATA_FIELD_PRESENT(m, FWPS_METADATA_FIELD_PROCESS_ID)) sample.ProcessId = m->processId;
    if (FWPS_IS_METADATA_FIELD_PRESENT(m, FWPS_METADATA_FIELD_TRANSPORT_ENDPOINT_HANDLE)) sample.EndpointHandle = m->transportEndpointHandle;
    if (FWPS_IS_METADATA_FIELD_PRESENT(m, FWPS_METADATA_FIELD_PARENT_ENDPOINT_HANDLE)) sample.ParentEndpointHandle = m->parentEndpointHandle;
    if (FWPS_IS_METADATA_FIELD_PRESENT(m, FWPS_METADATA_FIELD_FLOW_HANDLE)) sample.FlowHandle = m->flowHandle;
    if (FWPS_IS_METADATA_FIELD_PRESENT(m, FWPS_METADATA_FIELD_COMPARTMENT_ID)) sample.Compartment = m->compartmentId;
    if (FWPS_IS_METADATA_FIELD_PRESENT(m, FWPS_METADATA_FIELD_PACKET_DIRECTION)) sample.PacketDirection = static_cast<UINT32>(m->packetDirection);
}
static inline void Fill(Sample& sample, const FWPS_INCOMING_VALUES0* v,
    const FWPS_INCOMING_METADATA_VALUES0* m, const FWPS_FILTER1* filter,
    const AR_POLICY_V12* publication, UINT32 ordinal) {
    FillMetadata(sample, m);
    sample.FilterId = filter->filterId;
    sample.NativeRevision = publication->Policy.Header.Revision;
    RtlCopyMemory(sample.PublicationId, publication->PublicationId, 16);
    sample.RuleOrdinal = ordinal;
    sample.FixedTypes[0] = TypeOf(v, FWPS_FIELD_ALE_AUTH_CONNECT_V4_FLAGS);
    sample.FixedTypes[1] = TypeOf(v, FWPS_FIELD_ALE_AUTH_CONNECT_V4_REAUTHORIZE_REASON);
    sample.FixedTypes[2] = TypeOf(v, FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_LOCAL_ADDRESS);
    sample.FixedTypes[3] = TypeOf(v, FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_REMOTE_ADDRESS);
    sample.FixedTypes[4] = TypeOf(v, FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_LOCAL_PORT);
    sample.FixedTypes[5] = TypeOf(v, FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_REMOTE_PORT);
    if (U32(v, FWPS_FIELD_ALE_AUTH_CONNECT_V4_FLAGS, &sample.FixedFlags)) {
        sample.FixedPresence |= HasFlags;
        sample.Kind = (sample.FixedFlags & FWP_CONDITION_FLAG_IS_REAUTHORIZE) ? Reauthorize : Initial;
    }
    if (U32(v, FWPS_FIELD_ALE_AUTH_CONNECT_V4_REAUTHORIZE_REASON, &sample.Reason)) sample.FixedPresence |= HasReason;
    if (U32(v, FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_LOCAL_ADDRESS, &sample.LocalAddress)) sample.FixedPresence |= HasLocalAddress;
    if (U32(v, FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_REMOTE_ADDRESS, &sample.RemoteAddress)) sample.FixedPresence |= HasRemoteAddress;
    if (U16(v, FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_LOCAL_PORT, &sample.LocalPort)) sample.FixedPresence |= HasLocalPort;
    if (U16(v, FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_REMOTE_PORT, &sample.RemotePort)) sample.FixedPresence |= HasRemotePort;
}
#if AR_ENABLE_ALE_OBSERVATION
static inline void Capture(const FWPS_INCOMING_VALUES0* v,
    const FWPS_INCOMING_METADATA_VALUES0* m, const FWPS_FILTER1* filter,
    const AR_POLICY_V12* publication, UINT32 ordinal) {
    if (v->layerId != FWPS_LAYER_ALE_AUTH_CONNECT_V4 ||
        FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_PROTOCOL >= v->valueCount) return;
    const auto& protocol = v->incomingValue[FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_PROTOCOL].value;
    if (protocol.type != FWP_UINT8 || protocol.uint8 != IPPROTO_TCP) return;
    // Try once, never spin or wait. Losing a sample cannot affect classification.
    if (InterlockedCompareExchange(&WriterBusy, 1, 0) != 0) {
        InterlockedIncrement64(&BusyDrops); return;
    }
    if (Count >= Capacity) {
        InterlockedIncrement64(&FullDrops); InterlockedExchange(&WriterBusy, 0); return;
    }
    Sample& sample = Samples[Count]; // each slot is written only once per load
    Fill(sample, v, m, filter, publication, ordinal);
    // Publish after copying all values. No WFP pointer/context is retained.
    InterlockedExchange64(&sample.CommittedSequence, static_cast<LONG64>(Count) + 1);
    ++Count;
    InterlockedExchange(&WriterBusy, 0);
}
#endif
} // namespace ArAleObservation
#endif
