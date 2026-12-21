// SPDX-License-Identifier: MPL-2.0
#pragma once
#include "Abi.h"
// Pure checks shared with native user-mode review vectors. No WFP emulation.
inline bool ArExactVersion(const AR_HEADER& h) {
    return h.Magic == AR_MAGIC && h.Major == AR_MAJOR && h.Minor == AR_MINOR;
}
inline bool ArStageFlagsValid(UINT32 flags) {
    return flags == (AR_TEST_ONLY | AR_POLICY_V4_PROXY_ONLY);
}
inline bool ArRelayFieldsValid(bool proxy, const AR_POLICY& p) {
    if (!proxy) return !p.ProxyPid && !p.ProxyCreateTime && !p.PortV4 && !p.PortV6;
    return p.ProxyPid && p.ProxyPid <= 0xffffffffu && p.ProxyCreateTime && p.PortV4 && !p.PortV6;
}
inline bool ArNextRevision(UINT64 candidate, UINT64 active) {
    return candidate != 0 && candidate > active;
}
inline bool ArTokenNonzero(const UINT8* token) {
    UINT8 bits = 0; for (unsigned i = 0; i < 16; ++i) bits |= token[i];
    return bits != 0;
}
inline bool ArTokenEqual(const UINT8* a, const UINT8* b) {
    UINT8 difference = 0; for (unsigned i = 0; i < 16; ++i) difference = static_cast<UINT8>(difference | (a[i] ^ b[i]));
    return difference == 0;
}
inline UINT64 ArBindingKey(UINT64 sequence, UINT32 ordinal) { return (sequence << 5) | ordinal; }
inline UINT32 ArBindingOrdinal(UINT64 key) { return static_cast<UINT32>(key & 31); }
inline UINT64 ArBindingSequence(UINT64 key) { return key >> 5; }
enum AR_FAMILY_GUARD { ArContinuePolicy, ArPermitLoopback, ArBlockV6Proxy };
inline AR_FAMILY_GUARD ArFamilyGuard(bool loopback, bool v6, UINT32 action) {
    if (loopback) return ArPermitLoopback;
    if (v6 && action == ArProxy) return ArBlockV6Proxy;
    return ArContinuePolicy;
}
