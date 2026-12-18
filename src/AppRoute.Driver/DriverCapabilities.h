// SPDX-License-Identifier: MPL-2.0
#pragma once
// ABI 1.2 layout stays fixed. Only this isolated build advertises owner lifetime Apply.
#ifndef AR_ENABLE_DAILY_APPLY_CANDIDATE
#define AR_ENABLE_DAILY_APPLY_CANDIDATE 0
#endif
#if AR_ENABLE_DAILY_APPLY_CANDIDATE != 0 && AR_ENABLE_DAILY_APPLY_CANDIDATE != 1
#error AR_ENABLE_DAILY_APPLY_CANDIDATE must be 0 or 1
#endif
#if AR_ENABLE_DAILY_APPLY_CANDIDATE
#if !AR_ENABLE_OWNER_DIRECT_CANDIDATE || !AR_ENABLE_OWNER_OBSERVATION
#error Daily Apply requires the owner AUTH/FLOW/CLOSE, admission and drain implementation
#endif
#if AR_ENABLE_AUTH_RESULT_TRACE || AR_ENABLE_ALE_OBSERVATION || AR_ENABLE_DIRECT_KEEP_EXPERIMENT || AR_ENABLE_LIFETIME_OBSERVATION
#error Daily Apply cannot include diagnostic tracing or fixed-fixture experiments
#endif
#endif
constexpr UINT32 AR_CAP_OWNER_EXACT_V4_DIRECT_LIFETIME_APPLY=0x8u;
constexpr UINT32 ArDriverReplyCapabilities=AR_CAPABILITIES |
    (AR_ENABLE_DAILY_APPLY_CANDIDATE ? AR_CAP_OWNER_EXACT_V4_DIRECT_LIFETIME_APPLY : 0u);
static_assert(ArDriverReplyCapabilities==(AR_ENABLE_DAILY_APPLY_CANDIDATE?0xFu:0x7u),"Exact paired capability mask");
