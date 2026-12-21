// SPDX-License-Identifier: MPL-2.0
#pragma once
namespace ArOwnerDirectCoverage {
// Refusal evidence only. Collisions may reject an update, never grant a flow.
// shortcut: evidence persists until Stop; retire it only with owned end proof.
struct Paths {
    UINT64 Words[128]; // 8192 bits, no allocation or path retention
    bool Unknown;
    static constexpr UINT64 Hash(const UINT8* app,UINT32 bytes) {
        UINT64 h=14695981039346656037ull;
        for (UINT32 i=0;i<bytes;++i) { h^=app[i]; h*=1099511628211ull; }
        return h;
    }
    constexpr void Add(const UINT8* app,UINT32 bytes) {
        if (!ArOwnerObservationMatch::ValidApp(app,bytes)) { Unknown=true; return; }
        const UINT64 h=Hash(app,bytes);
        Words[(h&8191)/64] |= UINT64(1)<<(h&63);
        const UINT64 other=(h>>32)&8191;
        Words[other/64] |= UINT64(1)<<(other&63);
    }
    constexpr bool MayContain(const UINT8* app,UINT32 bytes) const {
        if (Unknown || !ArOwnerObservationMatch::ValidApp(app,bytes)) return true;
        const UINT64 h=Hash(app,bytes), other=(h>>32)&8191;
        return (Words[(h&8191)/64] & (UINT64(1)<<(h&63))) && (Words[other/64] & (UINT64(1)<<(other&63)));
    }
};
struct Evidence {
    Paths Gap, Resources;
    constexpr void Add(const UINT8* app,UINT32 bytes,bool resource=false) {
        if (resource) Resources.Add(app,bytes); else Gap.Add(app,bytes);
    }
    UINT32 Check(const AR_POLICY_V12* before,const AR_POLICY_V12* after) const {
        if (!ArOwnerDirectPolicy::SameOwner(before,after)) return 0xc00000bbu;
        // Unmatched remains Direct. Every Direct -> non-Direct change must have
        // an exact first Proxy/Block rule in the new immutable snapshot.
        for (UINT32 i=0;i<after->Policy.RuleCount;++i) {
            const auto& rule=after->Policy.Rules[i];
            if (rule.Action!=ArProxy && rule.Action!=ArBlock) continue;
            const auto app=reinterpret_cast<const UINT8*>(rule.Path);
            const UINT32 bytes=rule.PathBytes+2;
            if (ArOwnerObservationMatch::First(after->Policy.Rules,after->Policy.RuleCount,app,bytes)!=i ||
                !ArOwnerDirectPolicy::Direct(ArOwnerDirectPolicy::Role(before,app,bytes))) continue;
            if (Gap.MayContain(app,bytes)) return 0xc00000bbu;
            if (Resources.MayContain(app,bytes)) return 0xc000009au;
        }
        return 0;
    }
};
}
