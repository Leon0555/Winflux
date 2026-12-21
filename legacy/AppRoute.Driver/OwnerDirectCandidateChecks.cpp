// SPDX-License-Identifier: MPL-2.0
#include <Windows.h>
#include <winioctl.h>
#include "Abi.h"
#include "OwnerObservationMatch.h"
#include "OwnerDirectAdmission.h"
#include "DirectKeepChecks.h"
#include <cstdio>
int main() {
    if (!ArOwnerObservationMatch::Check() || !ArDirectKeep::CheckTransitions() || !ArDirectKeep::CheckProcessTable()) return 1;
    for (unsigned bits=0;bits<32;++bits) {
        const auto status=ArOwnerDirectAdmission::Check((bits&1)!=0,(bits&2)!=0,(bits&4)!=0,(bits&8)!=0,(bits&16)!=0);
        if ((!status)!=(bits==1)) return 2;
    }
    std::puts("PASS: owner Direct shared lifetime/order/identity vectors and 32 admission combinations; NOT native WFP evidence");
    return 0;
}
