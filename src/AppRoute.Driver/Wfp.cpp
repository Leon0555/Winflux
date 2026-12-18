// SPDX-License-Identifier: MPL-2.0
#include <ntifs.h>
// Instantiate the public WFP GUIDs in this translation unit before fwpmk.h.
#include <initguid.h>
#include "Driver.h"
#include "AleObservation.h"
#include "AuthResultTrace.h"
#include "DirectKeepRuntime.h"
#include "LifetimeObservation.h"
DEFINE_GUID(AR_PROVIDER,0x6904d301,0x2a22,0x4cf1,0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01);
DEFINE_GUID(AR_SUBLAYER,0x6904d302,0x2a22,0x4cf1,0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01);
static const GUID Keys[4] = {
 {0x6904d310,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}},
 {0x6904d311,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}},
 {0x6904d312,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}},
 {0x6904d313,0x2a22,0x4cf1,{0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01}} };
static const GUID* Layers[4] = { &FWPM_LAYER_ALE_CONNECT_REDIRECT_V4,
 &FWPM_LAYER_ALE_CONNECT_REDIRECT_V6, &FWPM_LAYER_ALE_AUTH_CONNECT_V4, &FWPM_LAYER_ALE_AUTH_CONNECT_V6 };
static UINT32 Callouts[4];
static UINT64 Filters[AR_MAX_RULES * 4];
static ULONG FilterCount;

struct AR_PUBLICATION {
    AR_POLICY_V12 Wire; // immutable after insertion
    PEPROCESS RelayProcess; // referenced until publication destruction
    UINT64 Sequence; // never reused, even after a rejected transaction
    volatile LONG References; // one root reference plus classify references
    BOOLEAN Committed; // guarded by gLock
    BOOLEAN RelayExited; // guarded by gLock, latched
};
static AR_PUBLICATION* Publications[AR_MAX_PUBLICATIONS];
static AR_PUBLICATION* ActivePublication;
static ULONG PublishedCount;
static UINT64 NextSequence;
static BOOLEAN PublicationFault;
static UINT8 AcceptedTokens[256][16];
static ULONG AcceptedTokenCount;

BOOLEAN ArPublicationStateKnown() { return !PublicationFault; } // control mutex held
void ArActivePublicationId(UINT8* token) {
    if (ActivePublication) RtlCopyMemory(token, ActivePublication->Wire.PublicationId, 16);
    else RtlZeroMemory(token, 16);
}
void ArPublicationProcessExit(PEPROCESS process) {
    KIRQL irql; KeAcquireSpinLock(&gLock, &irql);
    for (ULONG i = 0; i < AR_MAX_PUBLICATIONS; ++i) {
        auto publication = Publications[i];
        if (publication && publication->RelayProcess == process) {
            publication->RelayExited = TRUE;
            if (publication == ActivePublication) {
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
                ArOwnerDirectRevoke();
#endif
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
                ArDirectKeepRevoke(); // lock order gLock -> keeper; never reversed
#endif
                gReady = FALSE; gState = ArStopped;
            }
        }
    }
    KeReleaseSpinLock(&gLock, irql);
}
static NTSTATUS ReferenceRelay(const AR_POLICY& p, PEPROCESS* process) {
    *process = nullptr;
    if (!p.ProxyPid) return STATUS_SUCCESS;
    NTSTATUS status = PsLookupProcessByProcessId(reinterpret_cast<HANDLE>(p.ProxyPid), process);
    if (!NT_SUCCESS(status)) return status;
    if (static_cast<UINT64>(PsGetProcessCreateTimeQuadPart(*process)) != p.ProxyCreateTime ||
        PsGetProcessExitStatus(*process) != STATUS_PENDING) {
        ObDereferenceObject(*process); *process = nullptr; return STATUS_INVALID_CID;
    }
    return STATUS_SUCCESS;
}
NTSTATUS ArAdmitStage(const AR_POLICY_V12* wire) {
    if (!ArTokenNonzero(wire->PublicationId)) return STATUS_INVALID_PARAMETER;
    if (PublicationFault) return AR_OUTCOME_UNKNOWN;
    if (PublishedCount >= AR_MAX_PUBLICATIONS || AcceptedTokenCount >= RTL_NUMBER_OF(AcceptedTokens))
        return STATUS_QUOTA_EXCEEDED;
    BOOLEAN available = FALSE;
    for (ULONG i = 0; i < AR_MAX_PUBLICATIONS; ++i) if (!Publications[i]) available = TRUE;
    if (!available || NextSequence == (~UINT64(0) >> 5)) return STATUS_QUOTA_EXCEEDED;
    for (ULONG i = 0; i < AcceptedTokenCount; ++i)
        if (ArTokenEqual(AcceptedTokens[i], wire->PublicationId)) return STATUS_DUPLICATE_OBJECTID;
    for (ULONG i = 0; i < AR_MAX_PUBLICATIONS; ++i) {
        auto old = Publications[i];
        if (!old || !old->Committed) continue;
        const auto& a = old->Wire.Policy; const auto& b = wire->Policy;
        if (a.SidBytes != b.SidBytes || RtlCompareMemory(a.OwnerSid, b.OwnerSid, a.SidBytes) != a.SidBytes)
            return STATUS_INVALID_OWNER;
        if (a.ProxyPid && b.ProxyPid && (a.ProxyPid != b.ProxyPid ||
            a.ProxyCreateTime != b.ProxyCreateTime || a.PortV4 != b.PortV4))
            return STATUS_INVALID_PARAMETER;
    }
    PEPROCESS process = nullptr;
    NTSTATUS status = ReferenceRelay(wire->Policy, &process);
    if (process) ObDereferenceObject(process);
    if (!NT_SUCCESS(status)) return status;
    RtlCopyMemory(AcceptedTokens[AcceptedTokenCount++], wire->PublicationId, 16);
    return STATUS_SUCCESS;
}
static AR_PUBLICATION* AcquirePublication(UINT64 key, ULONG* ordinal) {
    *ordinal = ArBindingOrdinal(key);
    AR_PUBLICATION* found = nullptr;
    KIRQL irql; KeAcquireSpinLock(&gLock, &irql);
    for (ULONG i = 0; i < AR_MAX_PUBLICATIONS; ++i) {
        auto p = Publications[i];
        if (p && p->Sequence == ArBindingSequence(key) && *ordinal < p->Wire.Policy.RuleCount) {
            InterlockedIncrement(&p->References); found = p; break;
        }
    }
    KeReleaseSpinLock(&gLock, irql);
    return found;
}
static void ReleasePublication(AR_PUBLICATION* p) { InterlockedDecrement(&p->References); }
static void FreePublication(AR_PUBLICATION* p) {
    NT_ASSERT(p->References == 1);
    if (p->RelayProcess) ObDereferenceObject(p->RelayProcess);
    ExFreePoolWithTag(p, AR_TAG);
}
static BOOLEAN ProxyReady(AR_PUBLICATION* p) {
    return p->Committed && !p->RelayExited && !PublicationFault && gReady && !gTransition;
}
static BOOLEAN TrustedRedirectContext(const void* raw) {
    if (!raw) return FALSE;
    // Only read contexts returned for this instance's own redirect handle.
    const auto* wire = static_cast<const AR_REDIRECT_CONTEXT_V12*>(raw);
    if (wire->Context.Magic != AR_MAGIC || wire->Context.Major != AR_MAJOR ||
        wire->Context.Size != sizeof(*wire) || wire->Reserved ||
        wire->Context.AddressFamily != AF_INET || !ArTokenNonzero(wire->PublicationId)) return FALSE;
    BOOLEAN found = FALSE;
    KIRQL irql; KeAcquireSpinLock(&gLock, &irql);
    for (ULONG i = 0; i < AR_MAX_PUBLICATIONS; ++i) {
        const auto* p = Publications[i];
        if (p && p->Committed && p->Wire.Policy.Header.Revision == wire->Context.Revision &&
            ArTokenEqual(p->Wire.PublicationId, wire->PublicationId) &&
            wire->RuleOrdinal < p->Wire.Policy.RuleCount &&
            p->Wire.Policy.Rules[wire->RuleOrdinal].Action == ArProxy) { found = TRUE; break; }
    }
    KeReleaseSpinLock(&gLock, irql);
    return found;
}

#if AR_ENABLE_OWNER_OBSERVATION
#include "OwnerObservationMatch.h"
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
#include "OwnerDirectCandidate.h"
void ArOwnerDirectRevoke() { ArOwnerDirect::Revoke(); }
void ArOwnerDirectProcessExit(PEPROCESS process) { ArOwnerDirect::ProcessExit(process); }
#endif
#include "OwnerObservation.h"
#endif
static void Block(FWPS_CLASSIFY_OUT0* out) {
    out->actionType = FWP_ACTION_BLOCK; out->rights &= ~FWPS_RIGHT_ACTION_WRITE;
}
static void Permit(FWPS_CLASSIFY_OUT0* out) {
    out->actionType = FWP_ACTION_PERMIT;
    // End this ordered rule list; other WFP sublayers still arbitrate normally.
    out->rights &= ~FWPS_RIGHT_ACTION_WRITE;
}
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
static BOOLEAN KeepDirectAuth(const FWPS_INCOMING_VALUES0* values, const FWPS_INCOMING_METADATA_VALUES0* meta,
    const FWPS_FILTER1* filter, const AR_POLICY_V12* publication, UINT32 ordinal, FWPS_CLASSIFY_OUT0* out, UINT32* diagnostic) {
    *diagnostic = ArDirectKeep::Pack(ArDirectKeep::Diagnostic::ScopeMismatch);
    if (!ArAuthResultTrace::InScope(values, publication, ordinal)) return FALSE;
    auto state = FWPS_CONNECTION_NOT_REDIRECTED;
    void* prior = nullptr;
    if (FWPS_IS_METADATA_FIELD_PRESENT(meta, FWPS_METADATA_FIELD_REDIRECT_RECORD_HANDLE))
        state = FwpsQueryConnectionRedirectState0(meta->redirectRecords, gRedirect, &prior);
    // Never turn another provider's redirect or an untrusted Proxy context into Direct.
    if (state != FWPS_CONNECTION_NOT_REDIRECTED) {
        *diagnostic = ArDirectKeep::Pack(state == FWPS_CONNECTION_REDIRECTED_BY_OTHER ? ArDirectKeep::Diagnostic::OtherRedirect :
            ((state == FWPS_CONNECTION_REDIRECTED_BY_SELF || state == FWPS_CONNECTION_PREVIOUSLY_REDIRECTED_BY_SELF) ?
                ArDirectKeep::Diagnostic::SelfRedirect : ArDirectKeep::Diagnostic::UnknownRedirect));
        return FALSE;
    }
    ArAleObservation::Sample sample = {};
    ArAleObservation::Fill(sample, values, meta, filter, publication, ordinal);
    return ArDirectKeepTryPreserve(&sample, publication, ordinal, out, diagnostic);
}
#endif
static void NTAPI Classify(const FWPS_INCOMING_VALUES0* values,
    const FWPS_INCOMING_METADATA_VALUES0* meta, void*, const void* classifyContext,
    const FWPS_FILTER1* filter, UINT64, FWPS_CLASSIFY_OUT0* out) {
    if (!(out->rights & FWPS_RIGHT_ACTION_WRITE)) return;
    if (!ExAcquireRundownProtection(&gRundown)) { Block(out); return; }
    if (values->layerId != FWPS_LAYER_ALE_CONNECT_REDIRECT_V4 &&
        values->layerId != FWPS_LAYER_ALE_CONNECT_REDIRECT_V6 &&
        values->layerId != FWPS_LAYER_ALE_AUTH_CONNECT_V4 &&
        values->layerId != FWPS_LAYER_ALE_AUTH_CONNECT_V6) {
        Block(out); ExReleaseRundownProtection(&gRundown); return;
    }
    BOOLEAN v6 = values->layerId == FWPS_LAYER_ALE_CONNECT_REDIRECT_V6 ||
        values->layerId == FWPS_LAYER_ALE_AUTH_CONNECT_V6;
    BOOLEAN redirect = values->layerId == FWPS_LAYER_ALE_CONNECT_REDIRECT_V4 ||
        values->layerId == FWPS_LAYER_ALE_CONNECT_REDIRECT_V6;
    ULONG protocolIndex, flagsIndex;
    if (redirect) {
        protocolIndex = v6 ? FWPS_FIELD_ALE_CONNECT_REDIRECT_V6_IP_PROTOCOL : FWPS_FIELD_ALE_CONNECT_REDIRECT_V4_IP_PROTOCOL;
        flagsIndex = v6 ? FWPS_FIELD_ALE_CONNECT_REDIRECT_V6_FLAGS : FWPS_FIELD_ALE_CONNECT_REDIRECT_V4_FLAGS;
    } else {
        protocolIndex = v6 ? FWPS_FIELD_ALE_AUTH_CONNECT_V6_IP_PROTOCOL : FWPS_FIELD_ALE_AUTH_CONNECT_V4_IP_PROTOCOL;
        flagsIndex = v6 ? FWPS_FIELD_ALE_AUTH_CONNECT_V6_FLAGS : FWPS_FIELD_ALE_AUTH_CONNECT_V4_FLAGS;
    }
    ULONG flags = values->incomingValue[flagsIndex].value.uint32;
    UINT8 protocol = values->incomingValue[protocolIndex].value.uint8;
    ULONG ordinal = 0;
    auto publication = AcquirePublication(filter->context, &ordinal);
    if (!publication) { Block(out); ExReleaseRundownProtection(&gRundown); return; }
    const auto& policy = publication->Wire.Policy;
    KIRQL irql; KeAcquireSpinLock(&gLock, &irql);
    BOOLEAN changing = gTransition || PublicationFault || !publication->Committed;
    BOOLEAN ready = ProxyReady(publication);
    KeReleaseSpinLock(&gLock, irql);
    const UINT64 pid = policy.ProxyPid, revision = policy.Header.Revision;
    const USHORT port = policy.PortV4;
    ULONG action = policy.Rules[ordinal].Action;
#if AR_ENABLE_AUTH_RESULT_TRACE
    UINT32 traceBranch = ArAuthResultTrace::Unknown;
#endif
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
    UINT32 keepDiagnostic = 0;
#endif
#if AR_ENABLE_ALE_OBSERVATION
    // Read-only, bounded observation; return value cannot steer this decision.
    ArAleObservation::Capture(values, meta, filter, &publication->Wire, ordinal);
#endif
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
    if (!redirect && !v6) {
        const UINT32 kept=ArOwnerDirect::DataAuth(values,meta,out,action==ArDirect);
        if (kept) { if (kept==1) { AR_TRACE_BRANCH(RetainedDirect); } else { AR_TRACE_BRANCH(TransitionOrProtocol); } goto done; }
    }
#endif
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
    if (!v6 && action==ArDirect && ArOwnerDirect::UnchangedRule(values,&publication->Wire,ordinal)) {
        AR_TRACE_BRANCH(Direct); Permit(out); goto done;
    }
#endif
    // Loopback exemption is intentional product policy, not private-network bypass.
    switch (ArFamilyGuard((flags & FWP_CONDITION_FLAG_IS_LOOPBACK) != 0, v6 != FALSE, action)) {
    case ArPermitLoopback: AR_TRACE_BRANCH(Loopback); Permit(out); goto done;
    // Applies in BOTH V6 callout layers, before PID/self-redirect exemptions.
    case ArBlockV6Proxy: AR_TRACE_BRANCH(FamilyGuard); Block(out); goto done;
    default: break;
    }
    if (changing || protocol != IPPROTO_TCP) { AR_TRACE_BRANCH(TransitionOrProtocol); Block(out); goto done; }
    if (action == ArDirect) { AR_TRACE_BRANCH(Direct); Permit(out); goto done; }
    if (action != ArProxy || !ready || !port || !FWPS_IS_METADATA_FIELD_PRESENT(meta, FWPS_METADATA_FIELD_PROCESS_ID)) {
        AR_TRACE_BRANCH(ProxyUnavailable);
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
        if (!redirect && !v6 && action == ArBlock && ready && KeepDirectAuth(values, meta, filter, &publication->Wire, ordinal, out, &keepDiagnostic)) {
            AR_TRACE_BRANCH(RetainedDirect); goto done;
        }
#endif
        Block(out); goto done;
    }
    // PID remains exempt only while the pinned process is alive. Exit notification
    // clears Ready under the same lock; creation-time validation happens at activate.
    if (meta->processId == pid) { AR_TRACE_BRANCH(Relay); Permit(out); goto done; }
    {
        auto state = FWPS_CONNECTION_NOT_REDIRECTED;
        void* priorContext = nullptr;
        if (FWPS_IS_METADATA_FIELD_PRESENT(meta, FWPS_METADATA_FIELD_REDIRECT_RECORD_HANDLE))
            state = FwpsQueryConnectionRedirectState0(meta->redirectRecords, gRedirect, &priorContext);
        if (!redirect) {
            AR_TRACE_BRANCH(AuthRedirectCheck);
            if ((state == FWPS_CONNECTION_REDIRECTED_BY_SELF || state == FWPS_CONNECTION_PREVIOUSLY_REDIRECTED_BY_SELF) &&
                TrustedRedirectContext(priorContext))
                Permit(out);
            else
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
                if (!v6 && ready && KeepDirectAuth(values, meta, filter, &publication->Wire, ordinal, out, &keepDiagnostic)) {
                    AR_TRACE_BRANCH(RetainedDirect);
                } else
#endif
                Block(out);
            goto done;
        }
        if (state == FWPS_CONNECTION_REDIRECTED_BY_SELF || state == FWPS_CONNECTION_PREVIOUSLY_REDIRECTED_BY_SELF) {
            if (TrustedRedirectContext(priorContext)) Permit(out); else Block(out);
            goto done;
        }
        // Conservative coexistence: do not overwrite another provider's redirect.
        if (state != FWPS_CONNECTION_NOT_REDIRECTED) { Block(out); goto done; }
        UINT64 handle = 0;
        NTSTATUS status = FwpsAcquireClassifyHandle0(const_cast<void*>(classifyContext), 0, &handle);
        if (!NT_SUCCESS(status)) { Block(out); goto done; }
        auto wireContext = static_cast<AR_REDIRECT_CONTEXT_V12*>(ExAllocatePool2(POOL_FLAG_NON_PAGED, sizeof(AR_REDIRECT_CONTEXT_V12), AR_TAG));
        if (!wireContext) { FwpsReleaseClassifyHandle0(handle); Block(out); goto done; }
        auto context = &wireContext->Context;
        // ExAllocatePool2 already zeroes by default; make every wire byte explicit,
        // especially IPv4 address tail and scope, before handing it to user mode.
        RtlZeroMemory(wireContext, sizeof(*wireContext));
        FWPS_CONNECT_REQUEST0* request = nullptr;
        status = FwpsAcquireWritableLayerDataPointer0(handle, filter->filterId, 0,
            reinterpret_cast<void**>(&request), out);
        if (!NT_SUCCESS(status)) {
            ExFreePoolWithTag(wireContext, AR_TAG); FwpsReleaseClassifyHandle0(handle); Block(out); goto done;
        }
        // Recheck loss/transition after potentially expensive acquisition. There is
        // no claim that this ends already forwarded sessions (service responsibility).
        KeAcquireSpinLock(&gLock, &irql);
        ready = ProxyReady(publication);
        KeReleaseSpinLock(&gLock, irql);
        if (!ready || request->remoteAddressAndPort.ss_family != AF_INET ||
            (request->previousVersion && request->previousVersion->localRedirectHandle)) {
            ExFreePoolWithTag(wireContext, AR_TAG);
            FwpsApplyModifiedLayerData0(handle, request, 0);
            Block(out);
        } else {
            context->Magic = AR_MAGIC; context->Major = AR_MAJOR; context->Size = sizeof(*wireContext);
            context->Revision = revision; context->ProcessId = meta->processId;
            RtlCopyMemory(wireContext->PublicationId, publication->Wire.PublicationId, 16);
            wireContext->RuleOrdinal = ordinal;
            context->AddressFamily = AF_INET;
            {
                auto address = reinterpret_cast<SOCKADDR_IN*>(&request->remoteAddressAndPort);
                context->Port = address->sin_port; RtlCopyMemory(context->Address, &address->sin_addr, 4);
                RtlZeroMemory(address, sizeof(*address)); address->sin_family = AF_INET;
                address->sin_addr.S_un.S_addr = RtlUlongByteSwap(0x7f000001);
                address->sin_port = RtlUshortByteSwap(port);
            }
            // Stage validation rejects ProxyPid > MAXULONG before publication.
            request->localRedirectTargetPID = static_cast<ULONG>(pid);
            request->localRedirectHandle = gRedirect;
            request->localRedirectContext = wireContext;
            request->localRedirectContextSize = sizeof(*wireContext);
            // WFP owns context after apply on Windows 8+. Never free it here.
            FwpsApplyModifiedLayerData0(handle, request, 0);
            Permit(out);
        }
        FwpsReleaseClassifyHandle0(handle);
    }
done:
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
    if (!redirect && !v6 && action==ArDirect && out->actionType==FWP_ACTION_PERMIT) {
        ArOwnerDirect::Explicit(values,meta,&publication->Wire,out);
        if (out->actionType==FWP_ACTION_BLOCK) { AR_TRACE_BRANCH(TransitionOrProtocol); }
    }
#endif
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
    if (!redirect && !v6 && action == ArDirect && out->actionType == FWP_ACTION_PERMIT &&
        ArAuthResultTrace::InScope(values, &publication->Wire, ordinal)) {
        ArAleObservation::Sample directSample = {};
        ArAleObservation::Fill(directSample, values, meta, filter, &publication->Wire, ordinal);
        keepDiagnostic = ArDirectKeepExplicitPermit(&directSample, &publication->Wire, ordinal);
    }
#endif
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
    ArAuthResultTrace::Write(values, meta, filter, &publication->Wire, ordinal, out, traceBranch, changing, ready, keepDiagnostic);
#elif AR_ENABLE_AUTH_RESULT_TRACE
    ArAuthResultTrace::Write(values, meta, filter, &publication->Wire, ordinal, out, traceBranch, changing, ready);
#endif
    ReleasePublication(publication);
    ExReleaseRundownProtection(&gRundown);
}
static NTSTATUS NTAPI Notify(FWPS_CALLOUT_NOTIFY_TYPE, const GUID*, FWPS_FILTER1*) { return STATUS_SUCCESS; }

NTSTATUS ArWfpStart() {
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
    ArOwnerDirect::Start();
#endif
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
    ArDirectKeepStart();
#endif
#if AR_ENABLE_AUTH_RESULT_TRACE
    ArAuthResultTrace::Start();
#endif
    FWPM_SESSION0 session = {}; session.flags = FWPM_SESSION_FLAG_DYNAMIC;
    NTSTATUS status = FwpmEngineOpen0(nullptr, RPC_C_AUTHN_WINNT, nullptr, &session, &gEngine);
    if (!NT_SUCCESS(status)) return status;
    status = FwpsRedirectHandleCreate0(&AR_PROVIDER, 0, &gRedirect);
    if (!NT_SUCCESS(status)) return status;
    status = FwpmTransactionBegin0(gEngine, 0);
    if (!NT_SUCCESS(status)) return status;
    FWPM_PROVIDER0 provider = {}; provider.providerKey = AR_PROVIDER;
    provider.displayData.name = const_cast<PWCHAR>(L"AppRoute experimental");
    status = FwpmProviderAdd0(gEngine, &provider, nullptr);
    FWPM_SUBLAYER0 sub = {}; sub.subLayerKey = AR_SUBLAYER; sub.providerKey = const_cast<GUID*>(&AR_PROVIDER);
    sub.displayData.name = provider.displayData.name; sub.weight = 0x8000;
    if (NT_SUCCESS(status)) status = FwpmSubLayerAdd0(gEngine, &sub, nullptr);
    for (ULONG i = 0; i < 4 && NT_SUCCESS(status); ++i) {
        FWPS_CALLOUT1 callout = {}; callout.calloutKey = Keys[i];
        callout.classifyFn = Classify; callout.notifyFn = Notify;
        status = FwpsCalloutRegister1(gDevice, &callout, &Callouts[i]);
        if (!NT_SUCCESS(status)) break;
        FWPM_CALLOUT0 managed = {}; managed.calloutKey = Keys[i]; managed.providerKey = const_cast<GUID*>(&AR_PROVIDER);
        managed.displayData.name = provider.displayData.name; managed.applicableLayer = *Layers[i];
        status = FwpmCalloutAdd0(gEngine, &managed, nullptr, nullptr);
    }
#if AR_ENABLE_LIFETIME_OBSERVATION
    if (NT_SUCCESS(status)) status = ArLifetimeObservation::Add(gEngine, &AR_PROVIDER, gDevice);
#endif
#if AR_ENABLE_OWNER_OBSERVATION
    if (NT_SUCCESS(status)) status = ArOwnerObservation::Add(gEngine, &AR_PROVIDER, gDevice);
#endif
    if (NT_SUCCESS(status)) {
        status = FwpmTransactionCommit0(gEngine);
        if (!NT_SUCCESS(status)) FwpmTransactionAbort0(gEngine);
    } else FwpmTransactionAbort0(gEngine);
    return status;
}
NTSTATUS ArInstall(const AR_POLICY_V12* wire) {
    // Control mutex held. Only one policy transaction can exist.
    // Pinned publications fix attribution, NOT ALE reauthorization of old flows.
    // Product online Apply remains gated on that separate implementation/VM gate.
    const auto* p = &wire->Policy;
    if (PublicationFault) return AR_OUTCOME_UNKNOWN;
    ULONG slot = AR_MAX_PUBLICATIONS;
    for (ULONG i = 0; i < AR_MAX_PUBLICATIONS; ++i) if (!Publications[i]) { slot = i; break; }
    if (slot == AR_MAX_PUBLICATIONS || PublishedCount >= AR_MAX_PUBLICATIONS || NextSequence == (~UINT64(0) >> 5))
        return STATUS_QUOTA_EXCEEDED;
    auto publication = static_cast<AR_PUBLICATION*>(ExAllocatePool2(POOL_FLAG_NON_PAGED, sizeof(AR_PUBLICATION), AR_TAG));
    if (!publication) return STATUS_INSUFFICIENT_RESOURCES;
    RtlCopyMemory(&publication->Wire, wire, sizeof(*wire));
    publication->Sequence = ++NextSequence; publication->References = 1;
    NTSTATUS status = ReferenceRelay(*p, &publication->RelayProcess);
    if (!NT_SUCCESS(status)) { FreePublication(publication); return status; }
    // Build a bounded self-relative SD granting only this SID MATCH_FILTER.
    UCHAR aclBuffer[sizeof(ACL) + sizeof(ACCESS_ALLOWED_ACE) + AR_SID_BYTES] = {};
    UCHAR sdBuffer[256] = {};
    SECURITY_DESCRIPTOR absolute = {};
    auto acl = reinterpret_cast<PACL>(aclBuffer);
    status = RtlCreateAcl(acl, sizeof(aclBuffer), ACL_REVISION);
    if (NT_SUCCESS(status)) status = RtlAddAccessAllowedAce(acl, ACL_REVISION,
        FWP_ACTRL_MATCH_FILTER, const_cast<UINT8*>(p->OwnerSid));
    if (NT_SUCCESS(status)) status = RtlCreateSecurityDescriptor(&absolute, SECURITY_DESCRIPTOR_REVISION);
    if (NT_SUCCESS(status)) status = RtlSetDaclSecurityDescriptor(&absolute, TRUE, acl, FALSE);
    ULONG sdSize = sizeof(sdBuffer);
    if (NT_SUCCESS(status)) status = RtlAbsoluteToSelfRelativeSD(&absolute, sdBuffer, &sdSize);
    if (!NT_SUCCESS(status)) { FreePublication(publication); return status; }
    UINT64 newIds[AR_MAX_RULES * 4] = {}; ULONG count = 0;
    BOOLEAN retain = FALSE;
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
    status=ArOwnerDirect::Admit(&publication->Wire);
    if (!NT_SUCCESS(status)) { FreePublication(publication); return status; }
#endif
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
    ArDirectKeepBeginTransition();
#endif
    KIRQL irql; KeAcquireSpinLock(&gLock, &irql);
    Publications[slot] = publication; gTransition = TRUE;
    KeReleaseSpinLock(&gLock, irql);
    // Catch an exit before insertion; exits after insertion latch in the notify.
    if (publication->RelayProcess && PsGetProcessExitStatus(publication->RelayProcess) != STATUS_PENDING) {
        KeAcquireSpinLock(&gLock, &irql); publication->RelayExited = TRUE; KeReleaseSpinLock(&gLock, irql);
        status = STATUS_INVALID_CID; goto finish;
    }
    status = FwpmTransactionBegin0(gEngine, 0);
    if (!NT_SUCCESS(status)) {
        // Cannot distinguish an unavailable/lost BFE session from a harmless
        // rejection here. Do not assert that old enforcement is still present.
        status = AR_OUTCOME_UNKNOWN; retain = TRUE; goto finish;
    }
#if AR_ENABLE_OWNER_OBSERVATION
    status = ArOwnerObservation::Prepare(gEngine, *p);
#endif
    for (ULONG i = 0; i < FilterCount && NT_SUCCESS(status); ++i)
        status = FwpmFilterDeleteById0(gEngine, Filters[i]);
    for (ULONG i = 0; i < p->RuleCount && NT_SUCCESS(status); ++i) {
        for (ULONG layer = 0; layer < 4 && NT_SUCCESS(status); ++layer) {
            FWP_BYTE_BLOB path = { p->Rules[i].PathBytes + 2,
                reinterpret_cast<UINT8*>(const_cast<UINT16*>(p->Rules[i].Path)) };
            FWP_BYTE_BLOB sd = { sdSize, sdBuffer };
            FWPM_FILTER_CONDITION0 conditions[2] = {};
            conditions[0].fieldKey = FWPM_CONDITION_ALE_APP_ID; conditions[0].matchType = FWP_MATCH_EQUAL;
            conditions[0].conditionValue.type = FWP_BYTE_BLOB_TYPE; conditions[0].conditionValue.byteBlob = &path;
            conditions[1].fieldKey = FWPM_CONDITION_ALE_USER_ID; conditions[1].matchType = FWP_MATCH_EQUAL;
            conditions[1].conditionValue.type = FWP_SECURITY_DESCRIPTOR_TYPE; conditions[1].conditionValue.sd = &sd;
            FWPM_FILTER0 f = {}; f.providerKey = const_cast<GUID*>(&AR_PROVIDER); f.subLayerKey = AR_SUBLAYER;
            f.displayData.name = const_cast<PWCHAR>(L"AppRoute exact executable experiment");
            f.layerKey = *Layers[layer]; f.numFilterConditions = 2; f.filterCondition = conditions;
            UINT64 weight = AR_MAX_RULES - i; f.weight.type = FWP_UINT64; f.weight.uint64 = &weight;
            f.action.type = FWP_ACTION_CALLOUT_TERMINATING; f.action.calloutKey = Keys[layer];
            f.rawContext = ArBindingKey(publication->Sequence, i);
            status = FwpmFilterAdd0(gEngine, &f, nullptr, &newIds[count]);
            if (NT_SUCCESS(status)) ++count;
        }
    }
    if (NT_SUCCESS(status)) {
        status = FwpmTransactionCommit0(gEngine);
        if (!NT_SUCCESS(status)) {
            // A failed commit is conservatively uncertain even if abort reports
            // no live transaction. Keep candidate and prior roots, never replay.
            FwpmTransactionAbort0(gEngine); status = AR_OUTCOME_UNKNOWN; retain = TRUE;
        }
    } else if (!NT_SUCCESS(FwpmTransactionAbort0(gEngine))) {
        status = AR_OUTCOME_UNKNOWN; retain = TRUE;
    }
    if (NT_SUCCESS(status)) {
        RtlCopyMemory(Filters, newIds, sizeof(Filters)); FilterCount = count;
        KeAcquireSpinLock(&gLock, &irql);
        publication->Committed = TRUE; ActivePublication = publication;
        gRevision = p->Header.Revision;
        gReady = FALSE;
        KeReleaseSpinLock(&gLock, irql);
        BOOLEAN alive = !publication->RelayProcess || PsGetProcessExitStatus(publication->RelayProcess) == STATUS_PENDING;
        KeAcquireSpinLock(&gLock, &irql);
        gReady = alive && !publication->RelayExited; gState = gReady ? ArExperimental : ArStopped;
        KeReleaseSpinLock(&gLock, irql);
        ++PublishedCount; retain = TRUE;
    }
finish:
    KeAcquireSpinLock(&gLock, &irql);
    if (status == AR_OUTCOME_UNKNOWN) {
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
        ArDirectKeepRevoke();
#endif
        PublicationFault = TRUE; gReady = FALSE; gState = ArStopped;
    }
    // No committed or uncertain publication is reclaimed during this instance.
    if (!retain && publication->References == 1) Publications[slot] = nullptr;
    else retain = TRUE;
    gTransition = PublicationFault;
    KeReleaseSpinLock(&gLock, irql);
#if AR_ENABLE_OWNER_OBSERVATION
    ArOwnerObservation::Finish(status);
#endif
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
    if (status != AR_OUTCOME_UNKNOWN) ArDirectKeepFinishTransition(wire, NT_SUCCESS(status));
#endif
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
    KeAcquireSpinLock(&gLock,&irql);
    ArOwnerDirect::Finish(ActivePublication?&ActivePublication->Wire:nullptr,status,gReady!=FALSE);
    KeReleaseSpinLock(&gLock,irql);
#endif
    if (!retain) FreePublication(publication);
    return status;
}
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
NTSTATUS ArOwnerDirectStop() {
    // PASSIVE control path. Failed removal/unregister retains every remaining ID and root.
    ArSuspend();
    NTSTATUS status=ArOwnerDirect::Drain();
    if (!NT_SUCCESS(status)) return status;
    if (gEngine) {
        status=FwpmEngineClose0(gEngine);
        if (!NT_SUCCESS(status)) return status;
        gEngine=nullptr;
    }
    status=ArOwnerObservation::TryUnregister();
    if (!NT_SUCCESS(status)) return status;
    for (unsigned i=4;i>0;--i) if (Callouts[i-1]) {
        status=FwpsCalloutUnregisterById0(Callouts[i-1]);
        if (!NT_SUCCESS(status)) return status;
        Callouts[i-1]=0;
    }
    return STATUS_SUCCESS; // original stopped reply retains its publication identity until unload
}
void ArOwnerDirectWaitStop() {
    // DriverEntry rollback and void Unload must not return on incomplete unregistration.
    // Ordinary IOCTL Stop uses the bounded single-attempt function above instead.
    while (!NT_SUCCESS(ArOwnerDirectStop())) {
        LARGE_INTEGER delay; delay.QuadPart=-2500000;
        KeDelayExecutionThread(KernelMode,FALSE,&delay);
    }
}
#endif
void ArWfpStop() {
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
    ArOwnerDirectWaitStop();
#endif
    // Closing dynamic session removes filters before unregistering runtime callouts.
    if (gEngine) { FwpmEngineClose0(gEngine); gEngine = nullptr; }
#if AR_ENABLE_OWNER_OBSERVATION
    ArOwnerObservation::Unregister();
#endif
#if AR_ENABLE_LIFETIME_OBSERVATION
    ArLifetimeObservation::Unregister();
#endif
    for (ULONG i = 0; i < 4; ++i) if (Callouts[i]) { FwpsCalloutUnregisterById0(Callouts[i]); Callouts[i] = 0; }
    ExWaitForRundownProtectionRelease(&gRundown);
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
    ArOwnerDirect::Revoke();
#endif
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
    ArDirectKeepStop();
#endif
#if AR_ENABLE_AUTH_RESULT_TRACE
    ArAuthResultTrace::Stop();
#endif
    if (gRedirect) { FwpsRedirectHandleDestroy0(gRedirect); gRedirect = nullptr; }
    // Process notify is unregistered by the caller before this function. All
    // filter roots survive engine close, callout unregister and callback drain.
    for (ULONG i = 0; i < AR_MAX_PUBLICATIONS; ++i) {
        if (Publications[i]) { FreePublication(Publications[i]); Publications[i] = nullptr; }
    }
    ActivePublication = nullptr;
}
