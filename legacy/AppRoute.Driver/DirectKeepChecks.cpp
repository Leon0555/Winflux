// SPDX-License-Identifier: MPL-2.0
#include "DirectKeepChecks.h"
#include <cstdio>
static_assert(ArDirectKeep::CheckTransitions(), "Direct lifetime state transitions must fail closed");
int main() {
    if (!ArDirectKeep::CheckTransitions() || !ArDirectKeep::CheckProcessTable()) return 1;
    std::puts("PASS: Direct state and exact-object process lifetime/reuse/capacity; synthetic identities, NOT WFP evidence");
    return 0;
}
