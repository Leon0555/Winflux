// SPDX-License-Identifier: MPL-2.0
#pragma once
#include "DirectKeepDiagnostics.h"
#include "DirectKeepProcesses.h"
namespace ArDirectKeep {
constexpr bool CheckOrigin(Origin origin) {
    Table table = {};
    const Identity id = {100, 200, 300, 1, 1};
    if (!table.Start(1)) return false;
    auto ticket = table.Initial(id, origin, false, true, 1, 400);
    if (!ticket.Serial || table.Eligible(ticket, id, true, true)) return false;
    if (table.AssociatedEstablished(ticket, id, 0) || table.AssociatedEstablished(ticket, id, 401)) return false;
    if (!table.AssociatedEstablished(ticket, id, 400) || !table.Eligible(ticket, id, true, true)) return false;
    if (table.Eligible(ticket, id, false, true) || table.Eligible(ticket, id, true, false)) return false;
    auto wrong = id; ++wrong.Endpoint;
    if (table.Eligible(ticket, wrong, true, true)) return false;
    wrong = id; ++wrong.ProcessCreation;
    if (table.Eligible(ticket, wrong, true, true)) return false;
    wrong = id; ++wrong.ProcessId;
    if (table.Eligible(ticket, wrong, true, true)) return false;
    wrong = id; ++wrong.Compartment;
    if (table.Eligible(ticket, wrong, true, true)) return false;
    wrong = id; wrong.Scope = 0;
    if (table.Eligible(ticket, wrong, true, true)) return false;
    // Closure's missing compartment is intentional: both bound native IDs revoke.
    table.CloseNative(id.Endpoint, 400);
    if (table.Eligible(ticket, id, true, true) || table.AssociatedEstablished(ticket, id, 400)) return false;
    if (table.Initial(id, origin, false, true, 2, 401).Serial || !table.Faulted) return false;
    table.Stop();
    if (table.Start(1) || !table.Start(2) || table.AssociatedEstablished(ticket, id, 400)) return false;
    auto pending = table.Initial(id, origin, false, true, 1, 500);
    table.CancelPending();
    return !table.AssociatedEstablished(pending, id, 500) && !table.Eligible(pending, id, true, true);
}
constexpr bool CheckTransitions() {
    if (!FixedFieldsValid(61, false) || FixedFieldsValid(61, true) || !FixedFieldsValid(63, true) ||
        FixedFieldsValid(60, false)) return false;
    if (!CheckOrigin(Origin::DefaultDirect) || !CheckOrigin(Origin::ExplicitDirect)) return false;
    PublicationGate gate = {};
    if (gate.Stable() || !gate.Commit(1) || gate.Stable()) return false;
    gate.Confirm(2);
    if (gate.Stable()) return false;
    gate.Confirm(1);
    if (!gate.Stable() || gate.After(1)) return false;
    gate.Begin();
    if (gate.Stable()) return false;
    gate.Cancel();
    if (!gate.Stable()) return false;
    gate.Begin();
    if (!gate.Commit(2) || gate.After(1)) return false;
    gate.Confirm(1);
    if (gate.After(1)) return false;
    gate.Confirm(2);
    if (!gate.After(1) || gate.After(2)) return false;
    Table table = {};
    Identity id = {100, 200, 300, 1, 1};
    if (!table.Start(1) || table.Eligible({}, id, true, true)) return false;
    auto missing = id; missing.ProcessCreation = 0;
    if (table.Initial(missing, Origin::DefaultDirect, false, true, 1, 400).Serial) return false;
    const Origin other[] = {Origin::Unknown, Origin::Proxy, Origin::Block};
    for (auto origin : other) if (table.Initial(id, origin, false, true, 1, 400).Serial) return false;
    if (table.Initial(id, Origin::DefaultDirect, true, true, 1, 400).Serial ||
        table.Initial(id, Origin::DefaultDirect, false, false, 1, 400).Serial) return false;
    auto ticket = table.Initial(id, Origin::DefaultDirect, false, true, 1, 400);
    table.AssociationFailed(ticket);
    if (!table.Faulted || table.AssociatedEstablished(ticket, id, 400)) return false;
    table.Stop();
    if (!table.Start(2)) return false;
    ticket = table.Initial(id, Origin::ExplicitDirect, false, true, 1, 400);
    if (!table.AssociatedEstablished(ticket, id, 400)) return false;
    table.ProcessExit(id.ProcessId, id.ProcessCreation + 1);
    if (!table.Eligible(ticket, id, true, true)) return false;
    table.ProcessExit(id.ProcessId, id.ProcessCreation);
    if (table.Eligible(ticket, id, true, true)) return false;
    table.Stop();
    if (!table.Start(3)) return false;
    ticket = table.Initial(id, Origin::DefaultDirect, false, true, 1, 400);
    if (!table.AssociatedEstablished(ticket, id, 400)) return false;
    table.SeenInitial(id.Endpoint);
    if (!table.Faulted || table.Eligible(ticket, id, true, true)) return false;
    table.Stop();
    if (!table.Start(4)) return false;
    for (unsigned i = 0; i < Capacity; ++i) {
        id.Endpoint = 1000 + i;
        auto item = table.Initial(id, Origin::DefaultDirect, false, true, 1, 2000 + i);
        if (!item.Serial || !table.AssociatedEstablished(item, id, 2000 + i)) return false;
        table.CloseNative(id.Endpoint, 2000 + i);
    }
    ++id.Endpoint;
    if (table.Initial(id, Origin::DefaultDirect, false, true, 1, 9000).Serial || !table.Faulted) return false;
    table.Stop();
    if (!table.Start(5)) return false;
    table.NextSerial = MaxU64;
    return !table.Initial(id, Origin::DefaultDirect, false, true, 1, 9000).Serial && table.Faulted;
}
} // namespace ArDirectKeep
