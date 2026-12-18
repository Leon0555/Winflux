// SPDX-License-Identifier: MPL-2.0
#pragma once
namespace ArOwnerDirectPolicy {
constexpr UINT32 Role(const AR_POLICY_V12* p,const UINT8* app,UINT32 bytes) {
    if (!p || !ArOwnerObservationMatch::ValidApp(app,bytes)) return 0;
    const auto i=ArOwnerObservationMatch::First(p->Policy.Rules,p->Policy.RuleCount,app,bytes);
    return i==ArOwnerObservationMatch::None ? 4u : p->Policy.Rules[i].Action;
}
constexpr bool Direct(UINT32 role) { return role==ArDirect || role==4; }
constexpr bool SameOwner(const AR_POLICY_V12* a,const AR_POLICY_V12* b) {
    if (!a || !b || a->Policy.SidBytes<8 || a->Policy.SidBytes>AR_SID_BYTES || a->Policy.SidBytes!=b->Policy.SidBytes) return false;
    for (UINT32 i=0;i<a->Policy.SidBytes;++i) if (a->Policy.OwnerSid[i]!=b->Policy.OwnerSid[i]) return false;
    return true;
}
constexpr bool UnchangedDirect(const AR_POLICY_V12* before,const AR_POLICY_V12* after,const UINT8* app,UINT32 bytes) {
    return SameOwner(before,after) && Direct(Role(before,app,bytes)) && Direct(Role(after,app,bytes));
}
}
