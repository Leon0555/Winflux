// SPDX-License-Identifier: MPL-2.0
#pragma once
#include "DirectKeepState.h"
namespace ArDirectKeep {
enum class Diagnostic : U32 {
    NotAttempted, Created, Promoted, ReauthObserved, Closed,
    OriginRejected, Stopped, Faulted, Updating, Unconfirmed, FieldsMissing,
    NotInitial, InitialIrql, InitialThread, InitialAttached, ProcessExited,
    CreationUnknown, AdmissionFailed, NoEntry, FlowGeneration, FlowDirection,
    NativeMismatch, SnapshotMismatch, NotReauth, ReasonRejected, Pending,
    Ended, NotNewer, NoRights, Preserved, ScopeMismatch, OtherRedirect,
    SelfRedirect, UnknownRedirect, PromotionFailed, ClosureUnknown, NotReady,
    ProcessUntracked, ProcessNotLive, ProcessIdentityMismatch, ProcessRosterFull
};
enum DiagnosticFact : U32 {
    RunningFact=1, FaultedFact=2, UpdatingFact=4, ConfirmedFact=8,
    FullFact=16, EntryFact=32, PendingFact=64, EstablishedFact=128,
    OwnerFact=256, RevisionFact=512, TokenFact=1024, OrdinalFact=2048,
    RoleFact=4096, OlderFact=8192, CreationFact=16384
};
// Aggregate since module start, not evidence about any individual process.
enum NotifySource : U32 {
    NotifySeen=1, CreationAccepted=2, FileObjectPresent=4, ImageFull=8,
    ImagePresent=16, ImageExact=32, NameAttempted=64, NameReturned=128,
    FileExact=256, NameAllocationFailed=512, NameQueryFailed=1024,
    NameMismatch=2048, NameMissing=4096, IdentityMissing=8192,
    ProcessInserted=16384, ProcessRejected=32768
};
constexpr U32 Pack(Diagnostic code, U32 facts=0, Diagnostic creationGuard=Diagnostic::NotAttempted) {
    return static_cast<U32>(code) | (static_cast<U32>(creationGuard) << 8) | (facts << 16);
}
static_assert(Pack(Diagnostic::NotReady) == 36 && Pack(Diagnostic::Preserved, RunningFact) == 0x1001du, "Diagnostic v2 values");
static_assert(Pack(Diagnostic::Unconfirmed, RunningFact, Diagnostic::InitialIrql) == 0x10c09u, "Independent initial context evidence");
}
