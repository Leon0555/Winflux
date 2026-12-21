// SPDX-License-Identifier: MPL-2.0
#include <Windows.h>
#include <winioctl.h>
#include "Abi.h"
#include "OwnerObservationMatch.h"
#include "DirectKeepChecks.h"
#include "OwnerFlowLifetime.h"
#include "OwnerDirectAdmission.h"
#include "OwnerDirectPolicy.h"
#include <cassert>
#include <cstdio>
int main() {
    using namespace ArDirectKeep;
    assert(ArOwnerFlowLifetime::Check() && CheckTransitions() && ArOwnerObservationMatch::Check());
    Table table={}; assert(table.Start(1));
    for (UINT64 round=1;round<=80;++round) {
        const Identity id={100,200,300,1,1};
        const auto ticket=table.Initial(id,Origin::DefaultDirect,false,true,1,400);
        assert(ticket.Serial && ticket.Slot==0);
        ArOwnerFlowLifetime::Life life={ticket.Serial,0,false,false,false};
        assert(life.Arm()); life.Complete(true);
        assert(table.AssociatedEstablished(ticket,id,400));
        const auto context=ArOwnerFlowLifetime::Cookie(ticket.Serial,ticket.Slot);
        // A raw delayed CLOSE carries no owned context: intentionally no state mutation.
        assert(table.Eligible(ticket,id,true,true));
        assert(!life.Delete(ticket.Serial+1) && life.Owned);
        assert(life.Delete(ArOwnerFlowLifetime::Serial(context)));
        table.Entries[ticket.Slot].State=Phase::Closed;
        assert(life.Reusable(true)); table.Entries[ticket.Slot]={};
        assert(!table.Eligible(ticket,id,true,true));
        const auto next=table.Initial(id,Origin::ExplicitDirect,false,true,1,400);
        assert(next.Serial>ticket.Serial);
        ArOwnerFlowLifetime::Life fresh={next.Serial,0,false,false,false};
        assert(fresh.Arm()); fresh.Complete(true); assert(table.AssociatedEstablished(next,id,400));
        assert(!fresh.Delete(ticket.Serial)); // stale context cannot revoke reused endpoint/slot/object tuple
        assert(table.Eligible(next,id,true,true));
        table.ProcessExit(id.ProcessId,id.ProcessCreation);
        assert(!table.Eligible(next,id,true,true));
        ++fresh.Pins; assert(fresh.Delete(next.Serial) && !fresh.Reusable(true));
        --fresh.Pins; assert(fresh.Reusable(true)); table.Entries[next.Slot]={};
    }
    ArOwnerFlowLifetime::Life stop={999,0,false,false,false};
    assert(stop.Arm() && stop.Busy()); stop.Complete(true);
    ++stop.Pins; assert(stop.Delete(999) && stop.Busy()); --stop.Pins;
    assert(!stop.Busy() && stop.Reusable(true));
    // Pending without FLOW still owns endpoint context: closure/delete can retire it safely.
    ArOwnerFlowLifetime::Life pending={1001,0,false,false,false};
    assert(pending.Arm()); pending.Complete(true);
    assert(!pending.SawFlow && pending.Owned && pending.Delete(1001) && pending.Reusable(true));
    static_assert(AR_MAX_PUBLICATIONS==21 && AR_CAPABILITIES==7,"D54 quota and closed production capability");
    Table crowded={}; assert(crowded.Start(1));
    for (unsigned i=0;i<Capacity;++i) {
        const Identity id={100+i,200,300,1,1};
        const auto t=crowded.Initial(id,Origin::DefaultDirect,false,true,1,400+i);
        assert(t.Serial && crowded.AssociatedEstablished(t,id,400+i));
    }
    bool resourceGap=true; // legacy 16-slot admission case; D57 owner pool/coverage is tested separately
    assert(!crowded.Faulted);
    for (const auto& e:crowded.Entries) assert(crowded.Eligible(e.Cookie,e.Id,true,true));
    crowded.Stop();
    assert(ArOwnerDirectAdmission::Check(true,false,resourceGap,false,false)==0xc000009au);
    AR_POLICY_V12 before={},after={}; before.Policy.SidBytes=after.Policy.SidBytes=8;
    const UINT8 app[]={92,0,100,0,101,0,118,0,105,0,99,0,101,0,92,0,97,0,46,0,101,0,120,0,101,0,0,0};
    assert(ArOwnerDirectPolicy::UnchangedDirect(&before,&after,app,sizeof(app))); // default -> default
    after.Policy.RuleCount=1; after.Policy.Rules[0].PathBytes=sizeof(app)-2;
    for (UINT32 i=0;i<sizeof(app)/2;++i) after.Policy.Rules[0].Path[i]=ArOwnerObservationMatch::Read(app,i);
    after.Policy.Rules[0].Action=ArDirect;
    assert(ArOwnerDirectPolicy::UnchangedDirect(&before,&after,app,sizeof(app))); // default -> explicit
    before=after;
    assert(ArOwnerDirectPolicy::UnchangedDirect(&before,&after,app,sizeof(app))); // explicit -> explicit
    after.Policy.RuleCount=0;
    assert(ArOwnerDirectPolicy::UnchangedDirect(&before,&after,app,sizeof(app))); // explicit -> default
    after=before; after.Policy.Rules[0].Action=ArProxy;
    assert(!ArOwnerDirectPolicy::UnchangedDirect(&before,&after,app,sizeof(app)));
    after.Policy.Rules[0].Action=ArBlock;
    assert(!ArOwnerDirectPolicy::UnchangedDirect(&before,&after,app,sizeof(app)));
    after=before; after.Policy.OwnerSid[0]=1;
    assert(!ArOwnerDirectPolicy::UnchangedDirect(&before,&after,app,sizeof(app)));
    assert(!ArOwnerDirectPolicy::UnchangedDirect(nullptr,&after,app,sizeof(app)));
    after=before; after.Policy.RuleCount=2; after.Policy.Rules[1]=after.Policy.Rules[0];
    after.Policy.Rules[1].Action=ArProxy;
    assert(ArOwnerDirectPolicy::UnchangedDirect(&before,&after,app,sizeof(app))); // first Direct wins
    after.Policy.Rules[0].Action=ArProxy; after.Policy.Rules[1].Action=ArDirect;
    assert(!ArOwnerDirectPolicy::UnchangedDirect(&before,&after,app,sizeof(app)));
    assert(ArOwnerDirectAdmission::Check(true,false,true,false,false)==0xc000009au); // sticky overflow remains explicit
    std::puts("PASS: 160 same-slot lifetimes, stale delete/raw close, endpoint/object tuple reuse, process exit and sync/async drain pins; NOT WFP evidence");
}
