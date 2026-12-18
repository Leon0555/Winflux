// SPDX-License-Identifier: MPL-2.0
#pragma once
#ifndef AR_ENABLE_ALE_OBSERVATION
#define AR_ENABLE_ALE_OBSERVATION 0
#endif
#if AR_ENABLE_ALE_OBSERVATION != 0 && AR_ENABLE_ALE_OBSERVATION != 1
#error AR_ENABLE_ALE_OBSERVATION must be 0 or 1
#endif

#if AR_ENABLE_ALE_OBSERVATION
namespace ArAleLifecycleObservation {
// NO registration is wired. The existing ABI has no authenticated fixture scope
// manifest for these layers. A future registration patch must review BOTH
// owner SID + exact fixture app ID, protocol, callout IDs and cleanup lifetime.
constexpr bool RegistrationReady() { return false; }
constexpr FWP_ACTION_TYPE RequiredFilterAction = FWP_ACTION_CALLOUT_INSPECTION;
constexpr LONG CapacityPerLayer = 128;
enum EventKind : UINT32 { FlowEstablishedV4 = 3, EndpointClosureV4 = 4 };
struct Sample {
    volatile LONG64 CommittedSequence; // per-bank event, never a connection ID
    INT64 Counter;
    UINT64 MetadataPresence;
    UINT64 FilterId;
    UINT32 LayerId;
    UINT32 Kind;
    UINT32 FixedPresence; // flags/address/port/direction bits from implementation
    UINT32 FixedTypes[6]; // flags, local/remote address, local/remote port, direction
    UINT32 Flags;
    UINT32 LocalAddress;
    UINT32 RemoteAddress;
    UINT16 LocalPort;
    UINT16 RemotePort;
    UINT32 FlowDirection;
    UINT32 PacketDirection;
    UINT64 ProcessId;
    UINT64 EndpointHandle;
    UINT64 ParentEndpointHandle;
    UINT64 FlowHandle;
    UINT32 Compartment;
    // No publication/token/ordinal is guessed from the current active policy.
};
struct Bank {
    Sample Samples[CapacityPerLayer];
    volatile LONG WriterBusy;
    volatile LONG Count;
    volatile LONG64 Calls;
    volatile LONG64 Skipped;
    volatile LONG64 Eligible;
    volatile LONG64 BusyDrops;
    volatile LONG64 FullDrops;
};
static_assert(FIELD_OFFSET(Sample, CommittedSequence) == 0 && sizeof(Sample) % 8 == 0, "sample alignment");
static_assert(FIELD_OFFSET(Bank, Calls) % 8 == 0 && FIELD_OFFSET(Bank, FullDrops) % 8 == 0, "counter alignment");
extern Bank FlowSamples;
extern Bank ClosureSamples;

// Independent classifyFn1-compatible inspection entries. These declarations do
// NOT register/add filters, associate a flow context, or extend production ABI.
void NTAPI InspectFlowEstablishedV4(const FWPS_INCOMING_VALUES0*, const FWPS_INCOMING_METADATA_VALUES0*,
    void*, const void*, const FWPS_FILTER1*, UINT64, FWPS_CLASSIFY_OUT0*);
void NTAPI InspectEndpointClosureV4(const FWPS_INCOMING_VALUES0*, const FWPS_INCOMING_METADATA_VALUES0*,
    void*, const void*, const FWPS_FILTER1*, UINT64, FWPS_CLASSIFY_OUT0*);
} // namespace ArAleLifecycleObservation
#endif
