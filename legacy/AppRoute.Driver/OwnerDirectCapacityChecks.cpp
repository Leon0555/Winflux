// SPDX-License-Identifier: MPL-2.0
#include <Windows.h>
#include <winioctl.h>
#include "Abi.h"
#include "OwnerObservationMatch.h"
#include "DirectKeepChecks.h"
#include "OwnerFlowLifetime.h"
#include "OwnerDirectPolicy.h"
#include "OwnerDirectCoverage.h"
#include <cassert>
#include <cstdio>

static void Rule(AR_POLICY_V12& p,UINT32 ordinal,const UINT8* app,UINT32 bytes,UINT32 action) {
    assert(ordinal<AR_MAX_RULES && ArOwnerObservationMatch::ValidApp(app,bytes));
    p.Policy.RuleCount=ordinal+1;
    auto& r=p.Policy.Rules[ordinal]; r.PathBytes=bytes-2; r.Action=action;
    for (UINT32 i=0;i<bytes/2;++i) r.Path[i]=ArOwnerObservationMatch::Read(app,i);
}
int main() {
    using namespace ArDirectKeep;
    constexpr unsigned slots=ArOwnerFlowLifetime::Capacity;
    static_assert(slots==256 && Capacity==16 && AR_MAX_PUBLICATIONS==21 && AR_CAPABILITIES==7,"variant limits");
    static TableStorage<slots> table={};
    static ArOwnerFlowLifetime::Life life[slots]={};
    assert(table.Start(1) && CheckTransitions() && ArOwnerFlowLifetime::Check());
    for (unsigned i=0;i<slots;++i) {
        const Identity id={100+i,200,300,1,1};
        const auto t=table.Initial(id,i%2?Origin::ExplicitDirect:Origin::DefaultDirect,false,true,1,400+i);
        assert(t.Serial && t.Slot==i);
        life[i]={t.Serial,0,false,false,false}; assert(life[i].Arm()); life[i].Complete(true);
        assert(table.AssociatedEstablished(t,id,400+i));
        assert(table.Eligible(t,id,true,true)); // includes 17 concurrent, both origins
    }
    // Runtime preflights a full table: no Table.Initial call, eviction or global fault.
    bool available=false; for (const auto& e:table.Entries) available |= e.State==Phase::Free;
    assert(!available && !table.Faulted);
    const UINT8 a[]={92,0,100,0,101,0,118,0,105,0,99,0,101,0,92,0,97,0,0,0};
    const UINT8 b[]={92,0,100,0,101,0,118,0,105,0,99,0,101,0,92,0,98,0,0,0};
    static AR_POLICY_V12 before={},after={}; before.Policy.SidBytes=after.Policy.SidBytes=8;
    ArOwnerDirectCoverage::Evidence evidence={}; evidence.Add(a,sizeof(a),true); // first untracked app at full pool
    assert(evidence.Resources.MayContain(a,sizeof(a)) && !evidence.Resources.MayContain(b,sizeof(b)));
    Rule(after,0,b,sizeof(b),ArProxy);
    assert(evidence.Check(&before,&after)==0); // unrelated app update succeeds
    Rule(after,1,a,sizeof(a),ArProxy);
    assert(evidence.Check(&before,&after)==0xc000009au);
    after.Policy.Rules[1].Action=ArBlock;
    assert(evidence.Check(&before,&after)==0xc000009au);
    after.Policy.Rules[1].Action=ArDirect;
    assert(evidence.Check(&before,&after)==0); // default -> explicit Direct preserves route
    before=after; after.Policy.Rules[1].Action=ArProxy;
    assert(evidence.Check(&before,&after)==0xc000009au); // explicit -> Proxy still refused
    after=before; Rule(after,2,a,sizeof(a),ArProxy);
    assert(evidence.Check(&before,&after)==0); // later duplicate cannot beat first Direct
    after.Policy.Rules[1].Action=ArProxy; after.Policy.Rules[2].Action=ArDirect;
    assert(evidence.Check(&before,&after)==0xc000009au); // reordered first match changes route
    ArOwnerDirectCoverage::Evidence gap={}; gap.Add(a,sizeof(a));
    assert(gap.Check(&before,&after)==0xc00000bbu);
    // Native-owned end proof frees one slot. A delayed old cookie cannot delete the replacement.
    const auto old=table.Entries[0].Cookie;
    assert(life[0].Delete(old.Serial)); table.Entries[0].State=Phase::Closed;
    assert(life[0].Reusable(true)); table.Entries[0]={}; life[0]={};
    const Identity reused={100,200,300,1,1};
    const auto next=table.Initial(reused,Origin::DefaultDirect,false,true,2,400);
    assert(next.Serial>old.Serial && next.Slot==0);
    life[0]={next.Serial,0,false,false,false}; assert(life[0].Arm()); life[0].Complete(true);
    assert(!life[0].Delete(old.Serial) && table.AssociatedEstablished(next,reused,400));
    assert(table.Eligible(next,reused,true,true));
    // Lost app A still has no end proof: freeing other slots must not erase its refusal evidence.
    assert(evidence.Check(&before,&after)==0xc000009au);
    for (const auto& e:table.Entries) assert(table.Eligible(e.Cookie,e.Id,true,true));
    table.ProcessExit(300,200);
    for (const auto& e:table.Entries) assert(!table.Eligible(e.Cookie,e.Id,true,true));
    // Stop: all ownership remains busy until authoritative Delete and caller pins drain.
    for (unsigned i=0;i<slots;++i) {
        ++life[i].Pins; assert(life[i].Delete(table.Entries[i].Cookie.Serial));
        assert(life[i].Busy() && !life[i].Reusable(true));
        --life[i].Pins; assert(life[i].Reusable(true));
    }
    table.Stop(); assert(!table.Running);
    // Unknown path and hash saturation can only cause conservative refusals.
    gap.Add(nullptr,0); assert(gap.Check(&before,&after)==0xc00000bbu);
    for (auto& word:evidence.Resources.Words) word=~UINT64(0);
    assert(evidence.Check(&before,&after)==0xc000009au);
    assert(evidence.Check(&before,&before)==0); // even saturated evidence does not reject unchanged Direct routes
    std::printf("PASS: 17/256 concurrent, full-pool scoped refusal, unrelated first-match update, native retirement/reuse, late delete, process exit and Stop pins; table=%zu bytes; NOT WFP evidence\n",sizeof(table));
}
