// SPDX-License-Identifier: MPL-2.0
#pragma once
#ifndef AR_ENABLE_DIRECT_KEEP_EXPERIMENT
#define AR_ENABLE_DIRECT_KEEP_EXPERIMENT 0
#endif
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT != 0 && AR_ENABLE_DIRECT_KEEP_EXPERIMENT != 1
#error AR_ENABLE_DIRECT_KEEP_EXPERIMENT must be 0 or 1
#endif
#if AR_ENABLE_DIRECT_KEEP_EXPERIMENT
#include "DirectKeepDiagnostics.h"
namespace ArAleObservation { struct Sample; }
void ArDirectKeepStart();
void ArDirectKeepRevoke();
void ArDirectKeepStop();
void ArDirectKeepBeginTransition();
void ArDirectKeepFinishTransition(const AR_POLICY_V12* wire, BOOLEAN committed);
void ArDirectKeepConfirm(UINT64 revision, const UINT8* token);
UINT32 ArDirectKeepObserve(UINT32 kind, const ArAleObservation::Sample* sample, UINT32 presence, UINT32 directionType, UINT32 direction);
UINT32 ArDirectKeepExplicitPermit(const ArAleObservation::Sample* sample, const AR_POLICY_V12* wire, UINT32 ordinal);
BOOLEAN ArDirectKeepTryPreserve(const ArAleObservation::Sample* sample, const AR_POLICY_V12* wire, UINT32 ordinal, FWPS_CLASSIFY_OUT0* out, UINT32* diagnostic);
void ArDirectKeepProcessExit(PEPROCESS process);
void ArDirectKeepProcessCreate(PEPROCESS process, PPS_CREATE_NOTIFY_INFO info);
UINT32 ArDirectKeepNotifySources();
#endif
