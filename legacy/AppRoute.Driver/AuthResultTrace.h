// SPDX-License-Identifier: MPL-2.0
#pragma once
#include "AleObservation.h"

#if AR_ENABLE_AUTH_RESULT_TRACE
#include "FixedFixtureScope.h"
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
#include "DirectKeepDiagnostics.h"
#endif
namespace ArAuthResultTrace {
// Diagnostic identity, never shared with the production ABI or other ETW providers.
static const GUID Provider = {0x6904d340,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}};
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
static const EVENT_DESCRIPTOR Event = {1,2,0,4,0,0,1};
#else
static const EVENT_DESCRIPTOR Event = {1,1,0,4,0,0,1};
#endif
static REGHANDLE Registration;
__declspec(align(8)) static volatile LONG64 Attempts;
__declspec(align(8)) static volatile LONG64 WriteFailures;
__declspec(align(8)) static volatile LONG64 CapDrops;
enum Branch : UINT32 {
    Unknown = 0, Loopback = 1, FamilyGuard = 2, TransitionOrProtocol = 3,
    Direct = 4, ProxyUnavailable = 5, Relay = 6, AuthRedirectCheck = 7, RetainedDirect = 8
};
struct Record {
    ArAleObservation::Sample Input;
    UINT32 Action;
    UINT32 Rights;
    UINT32 DecisionBranch;
    UINT32 DecisionFlags; // low2 changing/ready; v2 adds finite code/context/facts
    INT64 QpcFrequency;
    INT64 WriteFailuresBefore;
    INT64 CapDropsBefore;
};
static_assert(sizeof(ArAleObservation::Sample) == 152 && sizeof(Record) == 192, "ETW v1 x64 layout");
static_assert(FIELD_OFFSET(Record, Action) == 152 && FIELD_OFFSET(Record, QpcFrequency) == 168, "ETW v1 offsets");
// Fixed A from the existing lab scope; canonical spelling cross-checked against
// archived native policy. No suffix, basename, PID, SYSTEM or relay fallback.
using ArFixedFixture::FixtureA;
using ArFixedFixture::Owner;
static bool InScope(const FWPS_INCOMING_VALUES0* v, const AR_POLICY_V12* p, UINT32 ordinal) {
    if (v->layerId != FWPS_LAYER_ALE_AUTH_CONNECT_V4 || ordinal >= p->Policy.RuleCount ||
        FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_PROTOCOL >= v->valueCount ||
        FWPS_FIELD_ALE_AUTH_CONNECT_V4_ALE_APP_ID >= v->valueCount) return false;
    const auto& protocol = v->incomingValue[FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_PROTOCOL].value;
    const auto& app = v->incomingValue[FWPS_FIELD_ALE_AUTH_CONNECT_V4_ALE_APP_ID].value;
    const auto& rule = p->Policy.Rules[ordinal];
    // The acquired publication identifies this driver's exact app+owner filter.
    return protocol.type == FWP_UINT8 && protocol.uint8 == IPPROTO_TCP &&
        p->Policy.SidBytes == sizeof(Owner) && RtlCompareMemory(p->Policy.OwnerSid, Owner, sizeof(Owner)) == sizeof(Owner) &&
        rule.PathBytes == sizeof(FixtureA) - sizeof(WCHAR) &&
        RtlCompareMemory(rule.Path, FixtureA, sizeof(FixtureA) - sizeof(WCHAR)) == sizeof(FixtureA) - sizeof(WCHAR) &&
        app.type == FWP_BYTE_BLOB_TYPE && app.byteBlob && app.byteBlob->data && app.byteBlob->size == sizeof(FixtureA) &&
        RtlCompareMemory(app.byteBlob->data, FixtureA, sizeof(FixtureA)) == sizeof(FixtureA);
}
static void Start() {
    REGHANDLE handle = 0;
    if (NT_SUCCESS(EtwRegister(&Provider, nullptr, nullptr, &handle))) Registration = handle;
}
static void Stop() {
    // Called only after classify rundown; no writer can race unregister.
    if (Registration) { EtwUnregister(Registration); Registration = 0; }
}
template<class T> static void Publish(T& record, const EVENT_DESCRIPTOR& descriptor) {
    if (!Registration || !EtwEventEnabled(Registration, &descriptor)) return;
    const LONG64 attempt = InterlockedIncrement64(&Attempts);
    if (attempt > ArAleObservation::Capacity) { InterlockedIncrement64(&CapDrops); return; }
    record.Input.CommittedSequence = attempt;
    LARGE_INTEGER frequency;
    KeQueryPerformanceCounter(&frequency); record.QpcFrequency = frequency.QuadPart;
    record.WriteFailuresBefore = InterlockedCompareExchange64(&WriteFailures, 0, 0);
    record.CapDropsBefore = InterlockedCompareExchange64(&CapDrops, 0, 0);
    EVENT_DATA_DESCRIPTOR data = {};
    data.Ptr = reinterpret_cast<UINT64>(&record); data.Size = static_cast<ULONG>(sizeof(record));
    if (!NT_SUCCESS(EtwWrite(Registration, &descriptor, nullptr, 1, &data))) InterlockedIncrement64(&WriteFailures);
}
static void Write(const FWPS_INCOMING_VALUES0* v, const FWPS_INCOMING_METADATA_VALUES0* m,
    const FWPS_FILTER1* filter, const AR_POLICY_V12* p, UINT32 ordinal,
    const FWPS_CLASSIFY_OUT0* out, UINT32 branch, BOOLEAN changing, BOOLEAN ready, UINT32 diagnostic = 0) {
    if (!Registration || !InScope(v, p, ordinal) || !EtwEventEnabled(Registration, &Event)) return;
    Record record = {};
    ArAleObservation::Fill(record.Input, v, m, filter, p, ordinal);
    record.Action = static_cast<UINT32>(out->actionType); record.Rights = out->rights;
    record.DecisionBranch = branch; record.DecisionFlags = (changing ? 1u : 0u) | (ready ? 2u : 0u);
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
    record.DecisionFlags |= ((diagnostic & 255u) << 8) | ((diagnostic & 0x3f00u) >> 6) | (diagnostic & 0xffff0000u);
#else
    UNREFERENCED_PARAMETER(diagnostic);
#endif
    Publish(record, Event);
}
} // namespace ArAuthResultTrace
#define AR_TRACE_BRANCH(value) traceBranch = ArAuthResultTrace::value
#else
#define AR_TRACE_BRANCH(value)
#endif
