// SPDX-License-Identifier: MPL-2.0
#pragma once
#include <ntifs.h>
// WFP declarations reference NDIS 6 NET_BUFFER_LIST even without packet injection.
#define NDIS630 1
#include <ndis.h>
#include <fwpsk.h>
#include <fwpmk.h>
#include <ws2ipdef.h>
#include <wdmsec.h>
#include "Abi.h"
#include "DriverCapabilities.h"
#include "PolicyChecks.h"
#ifndef AR_ENABLE_OWNER_DIRECT_CANDIDATE
#define AR_ENABLE_OWNER_DIRECT_CANDIDATE 0
#endif
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE != 0 && AR_ENABLE_OWNER_DIRECT_CANDIDATE != 1
#error AR_ENABLE_OWNER_DIRECT_CANDIDATE must be 0 or 1
#endif
#if AR_ENABLE_OWNER_DIRECT_CANDIDATE
void ArOwnerDirectRevoke();
void ArOwnerDirectProcessExit(PEPROCESS process);
NTSTATUS ArOwnerDirectStop();
void ArOwnerDirectWaitStop();
#endif
// Checked in both real kernel compilations, independent of logged CL arguments.
static_assert(NTDDI_VERSION == NTDDI_WIN10_CO, "Reviewed Windows 11 CO compilation baseline required");
static_assert(_WIN32_WINNT == 0x0A00, "Reviewed WIN32 target required");
#define AR_TAG 'rRpA'
extern PDEVICE_OBJECT gDevice;
extern HANDLE gEngine, gRedirect;
extern KSPIN_LOCK gLock;
extern EX_RUNDOWN_REF gRundown;
extern KMUTEX gControl;
extern AR_POLICY_V12* gStage;
extern UINT64 gRevision;
extern ULONG gState;
extern BOOLEAN gTransition, gReady;
// IRP failure, not a definite structured rejection. Query is unavailable until
// controlled teardown if BFE transaction state cannot be established.
#define AR_OUTCOME_UNKNOWN STATUS_TRANSACTION_INTEGRITY_VIOLATED
NTSTATUS ArWfpStart();
void ArWfpStop();
NTSTATUS ArInstall(const AR_POLICY_V12* policy);
NTSTATUS ArAdmitStage(const AR_POLICY_V12* policy);
BOOLEAN ArPublicationStateKnown();
void ArActivePublicationId(UINT8* token);
void ArPublicationProcessExit(PEPROCESS process);
void ArSuspend();
void NTAPI ArProcessNotify(PEPROCESS process, HANDLE pid, PPS_CREATE_NOTIFY_INFO info);
