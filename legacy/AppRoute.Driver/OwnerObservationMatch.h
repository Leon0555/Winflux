// SPDX-License-Identifier: MPL-2.0
#pragma once
namespace ArOwnerObservationMatch {
constexpr UINT32 None=~UINT32(0);
constexpr UINT16 Read(const UINT8* app, UINT32 index) {
    return static_cast<UINT16>(app[2*index] | (static_cast<UINT16>(app[2*index+1])<<8));
}
constexpr bool ValidApp(const UINT8* app, UINT32 bytes) {
    if (!app || bytes<20 || (bytes&1) || bytes>AR_PATH_CHARS*2) return false;
    const UINT16 prefix[]={92,100,101,118,105,99,101,92};
    for (UINT32 i=0;i<8;++i) if (Read(app,i)!=prefix[i]) return false;
    if (Read(app,bytes/2-1)) return false;
    for (UINT32 i=0;i+1<bytes/2;++i) {
        const UINT16 c=Read(app,i);
        if (!c || c==47 || c==42 || c==63 || (c>=65 && c<=90)) return false;
    }
    return true;
}
constexpr UINT32 First(const AR_RULE* rules, UINT32 count, const UINT8* app, UINT32 bytes) {
    if (!app || bytes<2 || (bytes&1) || bytes>AR_PATH_CHARS*2) return None;
    for (UINT32 i=0;i<count;++i) {
        if (rules[i].PathBytes+2!=bytes) continue;
        bool equal=true;
        for (UINT32 j=0;j<bytes/2;++j) if (rules[i].Path[j]!=Read(app,j)) { equal=false; break; }
        if (equal) return i;
    }
    return None;
}
constexpr bool Check() {
    AR_RULE rules[3]={};
    const UINT8 a[]={92,0,97,0,0,0}, b[]={92,0,98,0,0,0}, shortName[]={97,0,0,0};
    for (UINT32 i=0;i<3;++i) {
        rules[i].PathBytes=4;
        rules[i].Path[0]=92; rules[i].Path[1]=i==0?98:97;
    }
    rules[0].Action=ArBlock; rules[1].Action=ArDirect; rules[2].Action=ArProxy;
    if (First(rules,3,a,6)!=1 || First(rules,3,b,6)!=0 || First(rules,0,a,6)!=None) return false;
    if (First(rules,3,shortName,4)!=None || First(rules,3,a,5)!=None || First(rules,3,nullptr,6)!=None) return false;
    rules[1].Path[1]=99;
    const UINT8 native[]={92,0,100,0,101,0,118,0,105,0,99,0,101,0,92,0,97,0,0,0};
    return First(rules,3,a,6)==2 && ValidApp(native,sizeof(native)) &&
        !ValidApp(native,sizeof(native)-1) && !ValidApp(a,sizeof(a)) && !ValidApp(nullptr,20);
}
static_assert(Check(), "Exact first match, order, default, typed path and no basename fallback");
}
