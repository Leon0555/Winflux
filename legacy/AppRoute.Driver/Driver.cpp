// SPDX-License-Identifier: MPL-2.0
#include "Driver.h"
#include "DirectKeepRuntime.h"
#include <initguid.h>
DEFINE_GUID(AR_DEVICE_CLASS, 0x6904d300,0x2a22,0x4cf1,0x9a,0x56,0xb0,0x4c,0xef,0x82,0x31,0x01);
PDEVICE_OBJECT gDevice;
HANDLE gEngine, gRedirect;
KSPIN_LOCK gLock;
EX_RUNDOWN_REF gRundown;
KMUTEX gControl;
AR_POLICY_V12* gStage;
UINT64 gRevision;
ULONG gState;
BOOLEAN gTransition, gReady;
static UNICODE_STRING gLink = RTL_CONSTANT_STRING(L"\\DosDevices\\AppRoute");

// The default handler is installed for the entire dispatch table before the
// supported entries below replace it. Describe all slots for WDK analysis.
_Dispatch_type_(IRP_MJ_CREATE)
_Dispatch_type_(IRP_MJ_CREATE_NAMED_PIPE)
_Dispatch_type_(IRP_MJ_CLOSE)
_Dispatch_type_(IRP_MJ_READ)
_Dispatch_type_(IRP_MJ_WRITE)
_Dispatch_type_(IRP_MJ_QUERY_INFORMATION)
_Dispatch_type_(IRP_MJ_SET_INFORMATION)
_Dispatch_type_(IRP_MJ_QUERY_EA)
_Dispatch_type_(IRP_MJ_SET_EA)
_Dispatch_type_(IRP_MJ_FLUSH_BUFFERS)
_Dispatch_type_(IRP_MJ_QUERY_VOLUME_INFORMATION)
_Dispatch_type_(IRP_MJ_SET_VOLUME_INFORMATION)
_Dispatch_type_(IRP_MJ_DIRECTORY_CONTROL)
_Dispatch_type_(IRP_MJ_FILE_SYSTEM_CONTROL)
_Dispatch_type_(IRP_MJ_DEVICE_CONTROL)
_Dispatch_type_(IRP_MJ_INTERNAL_DEVICE_CONTROL)
_Dispatch_type_(IRP_MJ_SHUTDOWN)
_Dispatch_type_(IRP_MJ_LOCK_CONTROL)
_Dispatch_type_(IRP_MJ_CLEANUP)
_Dispatch_type_(IRP_MJ_CREATE_MAILSLOT)
_Dispatch_type_(IRP_MJ_QUERY_SECURITY)
_Dispatch_type_(IRP_MJ_SET_SECURITY)
_Dispatch_type_(IRP_MJ_POWER)
_Dispatch_type_(IRP_MJ_SYSTEM_CONTROL)
_Dispatch_type_(IRP_MJ_DEVICE_CHANGE)
_Dispatch_type_(IRP_MJ_QUERY_QUOTA)
_Dispatch_type_(IRP_MJ_SET_QUOTA)
_Dispatch_type_(IRP_MJ_PNP)
static DRIVER_DISPATCH Unsupported;
_Dispatch_type_(IRP_MJ_CREATE)
_Dispatch_type_(IRP_MJ_CLOSE)
static DRIVER_DISPATCH OpenClose;
_Dispatch_type_(IRP_MJ_CLEANUP)
static DRIVER_DISPATCH Cleanup;
_Dispatch_type_(IRP_MJ_DEVICE_CONTROL)
static DRIVER_DISPATCH Control;

void ArSuspend() {
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
    ArOwnerDirectRevoke();
#endif
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
    ArDirectKeepRevoke();
#endif
    KIRQL irql; KeAcquireSpinLock(&gLock, &irql);
    gReady = FALSE; gState = ArStopped;
    KeReleaseSpinLock(&gLock, irql);
}
void NTAPI ArProcessNotify(PEPROCESS process, HANDLE, PPS_CREATE_NOTIFY_INFO info) {
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
    if (info) ArDirectKeepProcessCreate(process, info);
#endif
    if (info) return;
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
    ArOwnerDirectProcessExit(process);
#endif
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
    ArDirectKeepProcessExit(process);
#endif
    ArPublicationProcessExit(process);
}
static NTSTATUS Validate(const AR_POLICY* p) {
    if (!ArStageFlagsValid(p->Header.Flags) || p->Reserved || p->Reserved2 ||
        p->RuleCount > AR_MAX_RULES || !p->RuleCount || p->SidBytes < 8 ||
        p->SidBytes > AR_SID_BYTES || !ArNextRevision(p->Header.Revision, gRevision))
        return STATUS_INVALID_PARAMETER;
    // RtlValidSid must never inspect a subauthority beyond the fixed wire buffer.
    auto sid = reinterpret_cast<const SID*>(p->OwnerSid);
    if (sid->SubAuthorityCount > SID_MAX_SUB_AUTHORITIES ||
        (8u + 4u * sid->SubAuthorityCount) != p->SidBytes ||
        !RtlValidSid(const_cast<UINT8*>(p->OwnerSid))) return STATUS_INVALID_SID;
    for (ULONG j = p->SidBytes; j < AR_SID_BYTES; ++j)
        if (p->OwnerSid[j]) return STATUS_INVALID_PARAMETER;
    BOOLEAN proxy = FALSE;
    for (ULONG i = 0; i < AR_MAX_RULES; ++i) {
        const auto& r = p->Rules[i];
        if (i >= p->RuleCount) {
            const auto* b = reinterpret_cast<const UCHAR*>(&r);
            for (ULONG j = 0; j < sizeof(r); ++j) if (b[j]) return STATUS_INVALID_PARAMETER;
            continue;
        }
        if (r.Action < ArDirect || r.Action > ArProxy || r.PathBytes < 20 ||
            r.PathBytes > (AR_PATH_CHARS - 1) * 2 || (r.PathBytes & 1)) return STATUS_INVALID_PARAMETER;
        UNICODE_STRING path; path.Buffer = reinterpret_cast<PWCH>(const_cast<UINT16*>(r.Path));
        path.Length = static_cast<USHORT>(r.PathBytes); path.MaximumLength = path.Length;
        UNICODE_STRING prefix = RTL_CONSTANT_STRING(L"\\device\\");
        if (!RtlPrefixUnicodeString(&prefix, &path, FALSE)) return STATUS_INVALID_PARAMETER;
        for (ULONG j = 0; j < r.PathBytes / 2; ++j) {
            WCHAR c = r.Path[j];
            if (!c || c == L'/' || c == L'*' || c == L'?' || RtlDowncaseUnicodeChar(c) != c)
                return STATUS_INVALID_PARAMETER;
        }
        for (ULONG j = r.PathBytes / 2; j < AR_PATH_CHARS; ++j)
            if (r.Path[j]) return STATUS_INVALID_PARAMETER;
        proxy |= (r.Action == ArProxy);
    }
    if (!ArRelayFieldsValid(proxy != FALSE, *p)) return STATUS_INVALID_PARAMETER;
    return STATUS_SUCCESS;
}
static NTSTATUS Complete(PIRP irp, NTSTATUS status, ULONG bytes = 0) {
    irp->IoStatus.Status = status; irp->IoStatus.Information = bytes;
    IoCompleteRequest(irp, IO_NO_INCREMENT); return status;
}
_Use_decl_annotations_
static NTSTATUS Unsupported(PDEVICE_OBJECT, PIRP irp) { return Complete(irp, STATUS_INVALID_DEVICE_REQUEST); }
_Use_decl_annotations_
static NTSTATUS OpenClose(PDEVICE_OBJECT, PIRP irp) { return Complete(irp, STATUS_SUCCESS); }
_Use_decl_annotations_
static NTSTATUS Cleanup(PDEVICE_OBJECT, PIRP irp) {
    KeWaitForSingleObject(&gControl, Executive, KernelMode, FALSE, nullptr);
    ArSuspend();
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
    const NTSTATUS cleanupStatus=ArOwnerDirectStop();
#endif
    if (gStage) { ExFreePoolWithTag(gStage, AR_TAG); gStage = nullptr; }
    KeReleaseMutex(&gControl, FALSE);
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
    if (!NT_SUCCESS(cleanupStatus)) return Complete(irp,cleanupStatus);
#endif
    return Complete(irp, STATUS_SUCCESS);
}
_Use_decl_annotations_
static NTSTATUS Control(PDEVICE_OBJECT, PIRP irp) {
    if (KeGetCurrentIrql() != PASSIVE_LEVEL) return Complete(irp, STATUS_INVALID_DEVICE_STATE);
    auto s = IoGetCurrentIrpStackLocation(irp);
    ULONG in = s->Parameters.DeviceIoControl.InputBufferLength;
    ULONG out = s->Parameters.DeviceIoControl.OutputBufferLength;
    if (s->Parameters.DeviceIoControl.IoControlCode != AR_IOCTL)
        return Complete(irp, STATUS_INVALID_DEVICE_REQUEST);
    if (in < sizeof(AR_HEADER) || out != sizeof(AR_REPLY_V12) || !irp->AssociatedIrp.SystemBuffer)
        return Complete(irp, STATUS_INFO_LENGTH_MISMATCH);
    AR_HEADER h = *static_cast<AR_HEADER*>(irp->AssociatedIrp.SystemBuffer);
    if (!ArExactVersion(h))
        return Complete(irp, STATUS_REVISION_MISMATCH);
    ULONG size = h.Command == ArStage ? sizeof(AR_POLICY_V12) : sizeof(AR_HEADER);
    if (in != size || h.Size != size || !h.RequestId || h.Reserved ||
        (h.Command != ArStage && h.Flags) || h.Command < ArQuery || h.Command > ArStop)
        return Complete(irp, STATUS_INVALID_PARAMETER);
    KeWaitForSingleObject(&gControl, Executive, KernelMode, FALSE, nullptr);
    if (!ArPublicationStateKnown()) {
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
        if (h.Command!=ArStop) {
#endif
        KeReleaseMutex(&gControl, FALSE);
        return Complete(irp, AR_OUTCOME_UNKNOWN);
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
        }
#endif
    }
    NTSTATUS status = STATUS_SUCCESS;
    if (h.Command != ArQuery && h.ExpectedRevision != gRevision) status = STATUS_REVISION_MISMATCH;
    else if (h.Command == ArStage) {
        auto p = static_cast<AR_POLICY_V12*>(irp->AssociatedIrp.SystemBuffer);
        status = Validate(&p->Policy);
        if (NT_SUCCESS(status)) {
            if (gStage) status = STATUS_DEVICE_BUSY;
            else {
                gStage = static_cast<AR_POLICY_V12*>(ExAllocatePool2(POOL_FLAG_NON_PAGED, sizeof(AR_POLICY_V12), AR_TAG));
                if (!gStage) status = STATUS_INSUFFICIENT_RESOURCES;
                else {
                    status = ArAdmitStage(p);
                    if (NT_SUCCESS(status)) RtlCopyMemory(gStage, p, sizeof(*p));
                    else { ExFreePoolWithTag(gStage, AR_TAG); gStage = nullptr; }
                }
            }
        }
    } else if (h.Command == ArActivate) {
        if (!gStage || h.Revision != gStage->Policy.Header.Revision) status = STATUS_INVALID_DEVICE_STATE;
        else {
            status = ArInstall(gStage);
            if (NT_SUCCESS(status)) { ExFreePoolWithTag(gStage, AR_TAG); gStage = nullptr; }
        }
    } else if (h.Command == ArAbort) {
        if (!gStage || h.Revision != gStage->Policy.Header.Revision) status = STATUS_INVALID_DEVICE_STATE;
        else { ExFreePoolWithTag(gStage, AR_TAG); gStage = nullptr; }
    } else if (h.Command == ArStop) {
        if (h.Revision != gRevision) status = STATUS_REVISION_MISMATCH;
        else {
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
            status=ArOwnerDirectStop();
            if (NT_SUCCESS(status)) {
#endif
            ArSuspend(); if (gStage) { ExFreePoolWithTag(gStage, AR_TAG); gStage = nullptr; }
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
            }
#endif
        }
    }
    if (status == AR_OUTCOME_UNKNOWN) {
        KeReleaseMutex(&gControl, FALSE);
        return Complete(irp, status); // Do not label an uncertain commit a rejection.
    }
    AR_REPLY_V12 completeReply = {};
    auto& reply = completeReply.Reply;
    reply.Header = h; reply.Header.Size = sizeof(completeReply); reply.Header.Flags = 0;
    reply.Header.Revision = gRevision; reply.Status = static_cast<UINT32>(status);
    KIRQL irql; KeAcquireSpinLock(&gLock, &irql);
    reply.State = gState; KeReleaseSpinLock(&gLock, irql);
    if (gStage && reply.State == ArIdle) reply.State = ArStaged;
    reply.Capabilities = ArDriverReplyCapabilities; reply.LockArmed = 0;
    reply.StagedRevision = gStage ? gStage->Policy.Header.Revision : 0;
    ArActivePublicationId(completeReply.ActivePublicationId);
    if (gStage) RtlCopyMemory(completeReply.StagedPublicationId, gStage->PublicationId, 16);
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
    if (h.Command == ArQuery && NT_SUCCESS(status) && reply.State == ArExperimental && !gStage)
        ArDirectKeepConfirm(gRevision, completeReply.ActivePublicationId);
#endif
    RtlCopyMemory(irp->AssociatedIrp.SystemBuffer, &completeReply, sizeof(completeReply));
    KeReleaseMutex(&gControl, FALSE);
    // Valid envelopes always return a structured operation status; malformed envelopes fail the IRP.
    return Complete(irp, STATUS_SUCCESS, sizeof(completeReply));
}
static void Unload(PDRIVER_OBJECT) {
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
    KeWaitForSingleObject(&gControl,Executive,KernelMode,FALSE,nullptr);
    ArOwnerDirectWaitStop(); // void unload cannot decline or return while callbacks remain
#endif
    ArSuspend();
    PsSetCreateProcessNotifyRoutineEx(ArProcessNotify, TRUE);
    ArWfpStop();
    if (gStage) ExFreePoolWithTag(gStage, AR_TAG);
    IoDeleteSymbolicLink(&gLink);
    if (gDevice) IoDeleteDevice(gDevice);
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
    KeReleaseMutex(&gControl,FALSE);
#endif
}
extern "C" DRIVER_INITIALIZE DriverEntry;
extern "C" NTSTATUS DriverEntry(PDRIVER_OBJECT driver, PUNICODE_STRING) {
    KeInitializeSpinLock(&gLock); KeInitializeMutex(&gControl, 0); ExInitializeRundownProtection(&gRundown);
    UNICODE_STRING name = RTL_CONSTANT_STRING(L"\\Device\\AppRoute");
    UNICODE_STRING sddl = RTL_CONSTANT_STRING(L"D:P(A;;GA;;;SY)");
    NTSTATUS status = IoCreateDeviceSecure(driver, 0, &name, AR_DEVICE_TYPE,
        FILE_DEVICE_SECURE_OPEN, TRUE, &sddl, &AR_DEVICE_CLASS, &gDevice);
    if (!NT_SUCCESS(status)) return status;
    for (ULONG i = 0; i <= IRP_MJ_MAXIMUM_FUNCTION; ++i) driver->MajorFunction[i] = Unsupported;
    driver->MajorFunction[IRP_MJ_CREATE] = OpenClose;
    driver->MajorFunction[IRP_MJ_CLOSE] = OpenClose;
    driver->MajorFunction[IRP_MJ_CLEANUP] = Cleanup;
    driver->MajorFunction[IRP_MJ_DEVICE_CONTROL] = Control;
    status = PsSetCreateProcessNotifyRoutineEx(ArProcessNotify, FALSE);
    if (!NT_SUCCESS(status)) { IoDeleteDevice(gDevice); return status; }
    status = ArWfpStart();
    if (NT_SUCCESS(status)) status = IoCreateSymbolicLink(&gLink, &name);
    if (!NT_SUCCESS(status)) {
        PsSetCreateProcessNotifyRoutineEx(ArProcessNotify, TRUE); ArWfpStop();
        IoDeleteDevice(gDevice); return status;
    }
    driver->DriverUnload = Unload;
    gDevice->Flags &= ~DO_DEVICE_INITIALIZING;
    return STATUS_SUCCESS;
}
