// SPDX-License-Identifier: MPL-2.0
#include "Driver.h"
#include "AleLifecycleObservation.h"

#if AR_ENABLE_ALE_OBSERVATION
namespace ArAleLifecycleObservation {
__declspec(align(8)) Bank FlowSamples = {};
__declspec(align(8)) Bank ClosureSamples = {};
static_assert(!RegistrationReady(), "Unreviewed observer scope must not be registered");

struct Fields {
    UINT16 Layer;
    UINT32 Kind, Protocol, Flags, LocalAddress, RemoteAddress, LocalPort, RemotePort, Direction;
};
static const Fields FlowFields = {
    FWPS_LAYER_ALE_FLOW_ESTABLISHED_V4, FlowEstablishedV4,
    FWPS_FIELD_ALE_FLOW_ESTABLISHED_V4_IP_PROTOCOL,
    FWPS_FIELD_ALE_FLOW_ESTABLISHED_V4_FLAGS,
    FWPS_FIELD_ALE_FLOW_ESTABLISHED_V4_IP_LOCAL_ADDRESS,
    FWPS_FIELD_ALE_FLOW_ESTABLISHED_V4_IP_REMOTE_ADDRESS,
    FWPS_FIELD_ALE_FLOW_ESTABLISHED_V4_IP_LOCAL_PORT,
    FWPS_FIELD_ALE_FLOW_ESTABLISHED_V4_IP_REMOTE_PORT,
    FWPS_FIELD_ALE_FLOW_ESTABLISHED_V4_DIRECTION
};
static const Fields ClosureFields = {
    FWPS_LAYER_ALE_ENDPOINT_CLOSURE_V4, EndpointClosureV4,
    FWPS_FIELD_ALE_ENDPOINT_CLOSURE_V4_IP_PROTOCOL,
    FWPS_FIELD_ALE_ENDPOINT_CLOSURE_V4_FLAGS,
    FWPS_FIELD_ALE_ENDPOINT_CLOSURE_V4_IP_LOCAL_ADDRESS,
    FWPS_FIELD_ALE_ENDPOINT_CLOSURE_V4_IP_REMOTE_ADDRESS,
    FWPS_FIELD_ALE_ENDPOINT_CLOSURE_V4_IP_LOCAL_PORT,
    FWPS_FIELD_ALE_ENDPOINT_CLOSURE_V4_IP_REMOTE_PORT,
    ~UINT32(0) // this layer has no fixed DIRECTION field; do not reuse FLOW index
};
enum : UINT32 { HasFlags = 1u, HasLocalAddress = 2u, HasRemoteAddress = 4u,
    HasLocalPort = 8u, HasRemotePort = 16u, HasDirection = 32u };
// Keep these local: including the AUTH recorder here would instantiate a second
// private AUTH bank in this translation unit. No shared diagnostic state/cross-TU
// initialization is needed for type-guarded reads.
static inline UINT32 TypeOf(const FWPS_INCOMING_VALUES0* v, UINT32 index) {
    return index < v->valueCount ? static_cast<UINT32>(v->incomingValue[index].value.type) : ~UINT32(0);
}
static inline bool U32(const FWPS_INCOMING_VALUES0* v, UINT32 index, UINT32* value) {
    if (index >= v->valueCount || v->incomingValue[index].value.type != FWP_UINT32) return false;
    *value = v->incomingValue[index].value.uint32; return true;
}
static inline bool U16(const FWPS_INCOMING_VALUES0* v, UINT32 index, UINT16* value) {
    if (index >= v->valueCount || v->incomingValue[index].value.type != FWP_UINT16) return false;
    *value = v->incomingValue[index].value.uint16; return true;
}

static void Capture(const FWPS_INCOMING_VALUES0* v, const FWPS_INCOMING_METADATA_VALUES0* m,
    const FWPS_FILTER1* filter, Bank& bank, const Fields& f) {
    InterlockedIncrement64(&bank.Calls);
    if (v->layerId != f.Layer || f.Protocol >= v->valueCount ||
        v->incomingValue[f.Protocol].value.type != FWP_UINT8 ||
        v->incomingValue[f.Protocol].value.uint8 != IPPROTO_TCP) {
        InterlockedIncrement64(&bank.Skipped); return;
    }
    InterlockedIncrement64(&bank.Eligible);
    if (InterlockedCompareExchange(&bank.WriterBusy, 1, 0) != 0) {
        InterlockedIncrement64(&bank.BusyDrops); return;
    }
    const LONG slot = bank.Count;
    if (slot < 0 || slot >= CapacityPerLayer) {
        InterlockedIncrement64(&bank.FullDrops); InterlockedExchange(&bank.WriterBusy, 0); return;
    }
    auto& s = bank.Samples[slot]; // zero-initialized, append once, no reset
    s.Counter = KeQueryPerformanceCounter(nullptr).QuadPart;
    s.MetadataPresence = m->currentMetadataValues;
    s.FilterId = filter->filterId; s.LayerId = v->layerId; s.Kind = f.Kind;
    s.FixedTypes[0] = TypeOf(v, f.Flags);
    s.FixedTypes[1] = TypeOf(v, f.LocalAddress);
    s.FixedTypes[2] = TypeOf(v, f.RemoteAddress);
    s.FixedTypes[3] = TypeOf(v, f.LocalPort);
    s.FixedTypes[4] = TypeOf(v, f.RemotePort);
    s.FixedTypes[5] = TypeOf(v, f.Direction);
    if (U32(v, f.Flags, &s.Flags)) s.FixedPresence |= HasFlags;
    if (U32(v, f.LocalAddress, &s.LocalAddress)) s.FixedPresence |= HasLocalAddress;
    if (U32(v, f.RemoteAddress, &s.RemoteAddress)) s.FixedPresence |= HasRemoteAddress;
    if (U16(v, f.LocalPort, &s.LocalPort)) s.FixedPresence |= HasLocalPort;
    if (U16(v, f.RemotePort, &s.RemotePort)) s.FixedPresence |= HasRemotePort;
    if (U32(v, f.Direction, &s.FlowDirection)) s.FixedPresence |= HasDirection;
    if (FWPS_IS_METADATA_FIELD_PRESENT(m, FWPS_METADATA_FIELD_PROCESS_ID)) s.ProcessId = m->processId;
    if (FWPS_IS_METADATA_FIELD_PRESENT(m, FWPS_METADATA_FIELD_TRANSPORT_ENDPOINT_HANDLE)) s.EndpointHandle = m->transportEndpointHandle;
    if (FWPS_IS_METADATA_FIELD_PRESENT(m, FWPS_METADATA_FIELD_PARENT_ENDPOINT_HANDLE)) s.ParentEndpointHandle = m->parentEndpointHandle;
    if (FWPS_IS_METADATA_FIELD_PRESENT(m, FWPS_METADATA_FIELD_FLOW_HANDLE)) s.FlowHandle = m->flowHandle;
    if (FWPS_IS_METADATA_FIELD_PRESENT(m, FWPS_METADATA_FIELD_COMPARTMENT_ID)) s.Compartment = m->compartmentId;
    if (FWPS_IS_METADATA_FIELD_PRESENT(m, FWPS_METADATA_FIELD_PACKET_DIRECTION)) s.PacketDirection = static_cast<UINT32>(m->packetDirection);
    InterlockedExchange64(&s.CommittedSequence, static_cast<LONG64>(slot) + 1);
    bank.Count = slot + 1;
    InterlockedExchange(&bank.WriterBusy, 0);
}
static void ContinueInspection(FWPS_CLASSIFY_OUT0* out) {
    if (out->rights & FWPS_RIGHT_ACTION_WRITE) out->actionType = FWP_ACTION_CONTINUE;
    // Never change rights/flags or return Permit/Block, even on missing samples.
}
void NTAPI InspectFlowEstablishedV4(const FWPS_INCOMING_VALUES0* v,
    const FWPS_INCOMING_METADATA_VALUES0* m, void*, const void*,
    const FWPS_FILTER1* filter, UINT64, FWPS_CLASSIFY_OUT0* out) {
    ContinueInspection(out);
    if (ExAcquireRundownProtection(&gRundown)) {
        Capture(v, m, filter, FlowSamples, FlowFields);
        ExReleaseRundownProtection(&gRundown);
    }
}
void NTAPI InspectEndpointClosureV4(const FWPS_INCOMING_VALUES0* v,
    const FWPS_INCOMING_METADATA_VALUES0* m, void*, const void*,
    const FWPS_FILTER1* filter, UINT64, FWPS_CLASSIFY_OUT0* out) {
    ContinueInspection(out);
    if (ExAcquireRundownProtection(&gRundown)) {
        Capture(v, m, filter, ClosureSamples, ClosureFields);
        ExReleaseRundownProtection(&gRundown);
    }
}
} // namespace ArAleLifecycleObservation
#endif
