// SPDX-License-Identifier: MPL-2.0
#include "Driver.h"
#include "DirectKeepRuntime.h"
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
#include "AleObservation.h"
#include "FixedFixtureScope.h"
#include "DirectKeepChecks.h"
#include "DirectKeepProcesses.h"
static_assert(ArDirectKeep::CheckTransitions(), "Direct lifetime state tests");
static_assert(!ArDirectKeep::NativeJoinReady, "No general production capability is asserted");
namespace {
KSPIN_LOCK StateLock;
ArDirectKeep::Table State;
ArDirectKeep::PublicationGate Gate;
ArDirectKeep::ProcessTable Processes;
ArDirectKeep::U64 RunEpoch;
volatile LONG Initialized;
volatile LONG NotifySources;
ArDirectKeep::Origin Current = ArDirectKeep::Origin::Unknown;
UINT32 CurrentOrdinal = ~UINT32(0);
UINT8 CurrentToken[16];
bool Ready() { return InterlockedCompareExchange(&Initialized, 0, 0) != 0; }
void Note(ArDirectKeep::U32 bits) { InterlockedOr(&NotifySources, static_cast<LONG>(bits)); }
UNICODE_STRING FixtureName() {
    UNICODE_STRING name = {static_cast<USHORT>(sizeof(ArFixedFixture::FixtureA)-sizeof(WCHAR)),
        static_cast<USHORT>(sizeof(ArFixedFixture::FixtureA)), const_cast<WCHAR*>(ArFixedFixture::FixtureA)};
    return name;
}
bool FixedImageFile(PFILE_OBJECT file) {
    using namespace ArDirectKeep;
    if (!file) return false;
    Note(FileObjectPresent | NameAttempted);
    // One bounded query of the actual executable object, outside StateLock.
    constexpr ULONG bytes = 1024;
    auto name = static_cast<POBJECT_NAME_INFORMATION>(ExAllocatePool2(POOL_FLAG_NON_PAGED, bytes, AR_TAG));
    if (!name) { Note(NameAllocationFailed); return false; }
    ULONG needed = 0;
    const NTSTATUS status = ObQueryNameString(file, name, bytes, &needed);
    bool match = false;
    if (!NT_SUCCESS(status)) Note(NameQueryFailed);
    else {
        Note(NameReturned);
        if (!name->Name.Buffer || !name->Name.Length || (name->Name.Length % sizeof(WCHAR)) ||
            name->Name.Length > name->Name.MaximumLength || needed > bytes) Note(NameMissing);
        else {
            auto fixedName = FixtureName();
            match = RtlEqualUnicodeString(&name->Name, &fixedName, TRUE) != FALSE;
            Note(match ? FileExact : NameMismatch);
        }
    }
    ExFreePoolWithTag(name, AR_TAG);
    return match;
}
bool Stable() { return State.Running && !State.Faulted && Gate.Stable() && Current != ArDirectKeep::Origin::Unknown; }
bool Owner(const AR_POLICY& p) {
    return p.SidBytes == sizeof(ArFixedFixture::Owner) &&
        RtlCompareMemory(p.OwnerSid, ArFixedFixture::Owner, sizeof(ArFixedFixture::Owner)) == sizeof(ArFixedFixture::Owner);
}
bool FixedRule(const AR_RULE& rule) {
    return rule.PathBytes == sizeof(ArFixedFixture::FixtureA) - sizeof(WCHAR) &&
        RtlCompareMemory(rule.Path, ArFixedFixture::FixtureA, sizeof(ArFixedFixture::FixtureA) - sizeof(WCHAR)) == sizeof(ArFixedFixture::FixtureA) - sizeof(WCHAR);
}
bool Full(const ArAleObservation::Sample& s) {
    return s.EndpointHandle && s.FlowHandle && s.ProcessId && ArDirectKeep::FixedFieldsValid(s.FixedPresence, false) &&
        (s.MetadataPresence & FWPS_METADATA_FIELD_TRANSPORT_ENDPOINT_HANDLE) &&
        (s.MetadataPresence & FWPS_METADATA_FIELD_FLOW_HANDLE) &&
        (s.MetadataPresence & FWPS_METADATA_FIELD_PROCESS_ID) &&
        (s.MetadataPresence & FWPS_METADATA_FIELD_COMPARTMENT_ID) &&
        !(s.FixedFlags & FWP_CONDITION_FLAG_IS_LOOPBACK);
}
ArDirectKeep::Entry* Find(const ArAleObservation::Sample& s) {
    for (auto& e : State.Entries) {
        if ((e.State == ArDirectKeep::Phase::Pending || e.State == ArDirectKeep::Phase::Established) &&
            e.Id.Endpoint == s.EndpointHandle && e.Flow == s.FlowHandle &&
            e.Id.Compartment == s.Compartment && e.Id.ProcessId == s.ProcessId) return &e;
    }
    return nullptr;
}
using Code = ArDirectKeep::Diagnostic;
Code GateReason() {
    if (!State.Running) return Code::Stopped;
    if (State.Faulted) return Code::Faulted;
    if (Gate.Updating) return Code::Updating;
    if (!Gate.Stable()) return Code::Unconfirmed;
    return Current == ArDirectKeep::Origin::Unknown ? Code::OriginRejected : Code::NotAttempted;
}
UINT32 Facts(const ArAleObservation::Sample& s, const AR_POLICY_V12* wire = nullptr, UINT32 ordinal = ~UINT32(0), UINT64 creation = 0, bool preserving = false) {
    using namespace ArDirectKeep;
    UINT32 bits = (State.Running ? RunningFact : 0u) | (State.Faulted ? FaultedFact : 0u) |
        (Gate.Updating ? UpdatingFact : 0u) | (Gate.Stable() ? ConfirmedFact : 0u) | (Full(s) ? FullFact : 0u);
    auto e = Find(s);
    if (e) bits |= EntryFact | (e->State == Phase::Pending ? PendingFact : EstablishedFact);
    if (creation || (e && e->Id.ProcessCreation)) bits |= CreationFact;
    if (e && Gate.After(e->Revision)) bits |= OlderFact;
    if (wire ? Owner(wire->Policy) : Current != Origin::Unknown) bits |= OwnerFact;
    if (wire) {
        if (wire->Policy.Header.Revision == Gate.Revision) bits |= RevisionFact;
        if (ArTokenEqual(wire->PublicationId, CurrentToken)) bits |= TokenFact;
        if (ordinal == CurrentOrdinal && ordinal < wire->Policy.RuleCount && FixedRule(wire->Policy.Rules[ordinal])) bits |= OrdinalFact;
    } else if (e && Gate.Revision == e->Revision) bits |= RevisionFact;
    if (preserving ? (Current == Origin::Proxy || Current == Origin::Block) : Direct(Current)) bits |= RoleFact;
    return bits;
}
UINT64 CurrentCreation(const ArAleObservation::Sample& s, Code* reason) {
    // StateLock held: current-process APIs are Any level. The nonpaged cache
    // holds an exact object reference and birth/exit evidence, not a PID lookup.
    *reason = Code::CreationUnknown;
    if (reinterpret_cast<UINT64>(PsGetCurrentProcessId()) != s.ProcessId) { *reason = Code::InitialThread; return 0; }
    auto process = PsGetCurrentProcess();
    if (reinterpret_cast<UINT64>(PsGetProcessId(process)) != s.ProcessId) { *reason = Code::InitialAttached; return 0; }
    if (Processes.Faulted) { *reason = Processes.Full ? Code::ProcessRosterFull : Code::ProcessIdentityMismatch; return 0; }
    const auto stamp = Processes.FindObject(reinterpret_cast<UINT64>(process));
    if (!stamp) { *reason = Code::ProcessUntracked; return 0; }
    if (stamp->Pid != s.ProcessId) { *reason = Code::ProcessIdentityMismatch; return 0; }
    if (!stamp->Live) { *reason = Code::ProcessNotLive; return 0; }
    const UINT64 creation = stamp->Creation;
    *reason = creation ? Code::Created : Code::CreationUnknown;
    return creation;
}
Code Initial(const ArAleObservation::Sample& s, ArDirectKeep::Origin origin, UINT64 creation, Code creationReason) {
    if (!Stable()) return GateReason();
    if (!Full(s)) return Code::FieldsMissing;
    if (s.Kind != ArAleObservation::Initial) return Code::NotInitial;
    if (!creation) return creationReason;
    const ArDirectKeep::Identity id = {s.EndpointHandle, creation, s.ProcessId, s.Compartment, 1};
    return State.Initial(id, origin, false, true, Gate.Revision, s.FlowHandle).Serial ? Code::Created : Code::AdmissionFailed;
}
bool MatchesCurrent(const AR_POLICY_V12& wire, UINT32 ordinal) {
    return Stable() && Owner(wire.Policy) && wire.Policy.Header.Revision == Gate.Revision &&
        ArTokenEqual(wire.PublicationId, CurrentToken) && ordinal == CurrentOrdinal &&
        ordinal < wire.Policy.RuleCount && FixedRule(wire.Policy.Rules[ordinal]);
}
}
void ArDirectKeepStart() {
    KeInitializeSpinLock(&StateLock);
    KIRQL irql; KeAcquireSpinLock(&StateLock, &irql);
    if (RunEpoch == ArDirectKeep::MaxU64) State.Fault();
    else State.Start(++RunEpoch);
    Gate = {}; Processes = {}; Current = ArDirectKeep::Origin::Unknown;
    InterlockedExchange(&NotifySources, 0);
    KeReleaseSpinLock(&StateLock, irql);
    InterlockedExchange(&Initialized, 1);
}
void ArDirectKeepRevoke() {
    if (!Ready()) return;
    KIRQL irql; KeAcquireSpinLock(&StateLock, &irql);
    State.Stop(); Processes.Revoke(); Gate = {}; Current = ArDirectKeep::Origin::Unknown;
    KeReleaseSpinLock(&StateLock, irql);
}
void ArDirectKeepStop() {
    if (!Ready()) return;
    ArDirectKeepRevoke();
    PEPROCESS release[ArDirectKeep::Capacity] = {};
    KIRQL irql; KeAcquireSpinLock(&StateLock, &irql);
    for (unsigned i=0;i<ArDirectKeep::Capacity;++i) release[i]=reinterpret_cast<PEPROCESS>(Processes.Entries[i].Object);
    Processes = {};
    InterlockedExchange(&Initialized, 0);
    KeReleaseSpinLock(&StateLock, irql);
    // WfpStop is PASSIVE, after process-notify unregister and classify rundown.
    for (auto process : release) if (process) ObDereferenceObject(process);
}
void ArDirectKeepBeginTransition() {
    if (!Ready()) return;
    KIRQL irql; KeAcquireSpinLock(&StateLock, &irql);
    Gate.Begin(); State.CancelPending();
    KeReleaseSpinLock(&StateLock, irql);
}
void ArDirectKeepFinishTransition(const AR_POLICY_V12* wire, BOOLEAN committed) {
    if (!Ready()) return;
    KIRQL irql; KeAcquireSpinLock(&StateLock, &irql);
    if (!committed) Gate.Cancel();
    else {
        Current = ArDirectKeep::Origin::Unknown; CurrentOrdinal = ~UINT32(0);
        if (!Gate.Commit(wire->Policy.Header.Revision) || !Owner(wire->Policy)) State.Fault();
        else {
            Current = ArDirectKeep::Origin::DefaultDirect;
            for (UINT32 i = 0; i < wire->Policy.RuleCount; ++i) if (FixedRule(wire->Policy.Rules[i])) {
                CurrentOrdinal = i;
                Current = wire->Policy.Rules[i].Action == ArDirect ? ArDirectKeep::Origin::ExplicitDirect :
                    (wire->Policy.Rules[i].Action == ArProxy ? ArDirectKeep::Origin::Proxy : ArDirectKeep::Origin::Block);
                break;
            }
            RtlCopyMemory(CurrentToken, wire->PublicationId, 16);
        }
    }
    KeReleaseSpinLock(&StateLock, irql);
}
void ArDirectKeepConfirm(UINT64 revision, const UINT8* token) {
    if (!Ready()) return;
    KIRQL irql; KeAcquireSpinLock(&StateLock, &irql);
    if (State.Running && !State.Faulted && ArTokenEqual(token, CurrentToken)) Gate.Confirm(revision);
    KeReleaseSpinLock(&StateLock, irql);
}
UINT32 ArDirectKeepObserve(UINT32 kind, const ArAleObservation::Sample* sample, UINT32 presence, UINT32 directionType, UINT32 direction) {
    if (!Ready()) return ArDirectKeep::Pack(Code::NotReady);
    const auto& s = *sample;
    Code code = Code::NotAttempted, creationReason = Code::CreationUnknown;
    KIRQL irql; KeAcquireSpinLock(&StateLock, &irql);
    const UINT64 creation = kind == 1 && s.Kind == ArAleObservation::Initial ? CurrentCreation(s, &creationReason) : 0;
    if (kind == 3) {
        State.CloseNative((presence & 1) ? s.EndpointHandle : 0, (presence & 4) ? s.FlowHandle : 0);
        code = (presence & 5) == 5 && s.EndpointHandle && s.FlowHandle ? Code::Closed : Code::ClosureUnknown;
    } else if (kind == 1) {
        if (s.Kind == ArAleObservation::Initial) {
            State.SeenInitial((presence & 1) ? s.EndpointHandle : 0);
            code = Current == ArDirectKeep::Origin::DefaultDirect ? Initial(s, Current, creation, creationReason) : Code::OriginRejected;
        } else if (s.Kind == ArAleObservation::Unknown || !Full(s)) { State.Fault(); code = Code::FieldsMissing; }
        else code = Code::ReauthObserved;
    } else if (kind == 2) {
        auto e = Find(s);
        if (e) {
            if (!Stable() || Gate.Revision != e->Revision || !Full(s) ||
                directionType != FWP_UINT32 || direction != FWP_DIRECTION_OUTBOUND) {
                code = !Stable() ? GateReason() : (Gate.Revision != e->Revision ? Code::FlowGeneration :
                    (!Full(s) ? Code::FieldsMissing : Code::FlowDirection));
                State.AssociationFailed(e->Cookie);
            } else code = State.AssociatedEstablished(e->Cookie, e->Id, s.FlowHandle) ? Code::Promoted : Code::PromotionFailed;
        } else {
            code = Code::NoEntry;
            for (const auto& known : State.Entries) if (known.State != ArDirectKeep::Phase::Free &&
                ((s.EndpointHandle && known.Id.Endpoint == s.EndpointHandle) || (s.FlowHandle && known.Flow == s.FlowHandle))) { State.Fault(); code = Code::NativeMismatch; }
        }
    }
    const UINT32 diagnostic = ArDirectKeep::Pack(code, Facts(s, nullptr, ~UINT32(0), creation),
        kind == 1 && s.Kind == ArAleObservation::Initial ? creationReason : Code::NotAttempted);
    KeReleaseSpinLock(&StateLock, irql);
    return diagnostic;
}
UINT32 ArDirectKeepExplicitPermit(const ArAleObservation::Sample* sample, const AR_POLICY_V12* wire, UINT32 ordinal) {
    if (!Ready()) return ArDirectKeep::Pack(Code::NotReady);
    Code creationReason = Code::CreationUnknown;
    KIRQL irql; KeAcquireSpinLock(&StateLock, &irql);
    const UINT64 creation = sample->Kind == ArAleObservation::Initial ? CurrentCreation(*sample, &creationReason) : 0;
    Code code = Code::OriginRejected;
    if (Current == ArDirectKeep::Origin::ExplicitDirect) {
        if (MatchesCurrent(*wire, ordinal)) code = Initial(*sample, Current, creation, creationReason);
        else code = Stable() ? Code::SnapshotMismatch : GateReason();
    }
    const UINT32 diagnostic = ArDirectKeep::Pack(code, Facts(*sample, wire, ordinal, creation),
        sample->Kind == ArAleObservation::Initial ? creationReason : Code::NotAttempted);
    KeReleaseSpinLock(&StateLock, irql);
    return diagnostic;
}
BOOLEAN ArDirectKeepTryPreserve(const ArAleObservation::Sample* sample, const AR_POLICY_V12* wire, UINT32 ordinal, FWPS_CLASSIFY_OUT0* out, UINT32* diagnostic) {
    *diagnostic = ArDirectKeep::Pack(Code::NotReady);
    if (!Ready()) return FALSE;
    if (sample->Kind != ArAleObservation::Reauthorize) { *diagnostic = ArDirectKeep::Pack(Code::NotReauth); return FALSE; }
    if (!Full(*sample) || !ArDirectKeep::FixedFieldsValid(sample->FixedPresence, true)) { *diagnostic = ArDirectKeep::Pack(Code::FieldsMissing); return FALSE; }
    constexpr UINT32 reasons = FWP_CONDITION_REAUTHORIZE_REASON_POLICY_CHANGE | FWP_CONDITION_REAUTHORIZE_REASON_NEW_NEXTHOP_INTERFACE;
    if (!(sample->Reason & FWP_CONDITION_REAUTHORIZE_REASON_POLICY_CHANGE) || (sample->Reason & ~reasons)) { *diagnostic = ArDirectKeep::Pack(Code::ReasonRejected); return FALSE; }
    KIRQL irql; KeAcquireSpinLock(&StateLock, &irql);
    auto e = Find(*sample);
    const BOOLEAN keep = (out->rights & FWPS_RIGHT_ACTION_WRITE) && e && MatchesCurrent(*wire, ordinal) &&
        (Current == ArDirectKeep::Origin::Proxy || Current == ArDirectKeep::Origin::Block) &&
        State.Eligible(e->Cookie, e->Id, true, Gate.After(e->Revision));
    Code code = Code::Preserved;
    if (!keep) {
        if (!(out->rights & FWPS_RIGHT_ACTION_WRITE)) code = Code::NoRights;
        else if (!e) {
            code = Code::NoEntry;
            for (const auto& old : State.Entries) if (old.State == ArDirectKeep::Phase::Closed &&
                old.Id.Endpoint == sample->EndpointHandle && old.Flow == sample->FlowHandle &&
                old.Id.ProcessId == sample->ProcessId && old.Id.Compartment == sample->Compartment) code = Code::Ended;
        }
        else if (!MatchesCurrent(*wire, ordinal)) code = Stable() ? Code::SnapshotMismatch : GateReason();
        else if (Current != ArDirectKeep::Origin::Proxy && Current != ArDirectKeep::Origin::Block) code = Code::OriginRejected;
        else if (!Gate.After(e->Revision)) code = Code::NotNewer;
        else code = e->State == ArDirectKeep::Phase::Pending ? Code::Pending : Code::Ended;
    }
    *diagnostic = ArDirectKeep::Pack(code, Facts(*sample, wire, ordinal, 0, true));
    // Linearized with Begin/closure/revoke. Keep ACTION_WRITE: soft permit only.
    if (keep) out->actionType = FWP_ACTION_PERMIT;
    KeReleaseSpinLock(&StateLock, irql);
    return keep;
}
void ArDirectKeepProcessExit(PEPROCESS process) {
    if (!Ready()) return;
    KIRQL irql; KeAcquireSpinLock(&StateLock, &irql);
    const auto stamp = Processes.Exit(reinterpret_cast<UINT64>(process));
    if (stamp.Object) State.ProcessExit(stamp.Pid, stamp.Creation);
    KeReleaseSpinLock(&StateLock, irql);
}
void ArDirectKeepProcessCreate(PEPROCESS process, PPS_CREATE_NOTIFY_INFO info) {
    using namespace ArDirectKeep;
    if (!Ready() || !process || !info) return;
    Note(NotifySeen | (info->FileOpenNameAvailable ? ImageFull : 0u) |
        (info->ImageFileName && info->ImageFileName->Buffer ? ImagePresent : 0u));
    if (!NT_SUCCESS(info->CreationStatus)) return;
    Note(CreationAccepted);
    auto fixedName = FixtureName();
    if (info->FileOpenNameAvailable && info->ImageFileName && info->ImageFileName->Buffer &&
        RtlEqualUnicodeString(info->ImageFileName, &fixedName, TRUE)) Note(ImageExact);
    if (!FixedImageFile(info->FileObject)) return;
    const auto pid = reinterpret_cast<UINT64>(PsGetProcessId(process));
    const auto creation = static_cast<UINT64>(PsGetProcessCreateTimeQuadPart(process));
    if (!pid || !creation) { Note(IdentityMissing); return; }
    ObReferenceObject(process); // borrowed notify object is valid throughout this call
    bool retained = false;
    KIRQL irql; KeAcquireSpinLock(&StateLock, &irql);
    if (State.Running) {
        retained = Processes.Insert(reinterpret_cast<UINT64>(process), pid, creation) >= 0;
        if (Processes.Faulted) State.Fault();
    }
    Note(retained ? ProcessInserted : ProcessRejected);
    KeReleaseSpinLock(&StateLock, irql);
    if (!retained) ObDereferenceObject(process);
}
UINT32 ArDirectKeepNotifySources() {
    return static_cast<UINT32>(InterlockedCompareExchange(&NotifySources, 0, 0));
}
#endif
