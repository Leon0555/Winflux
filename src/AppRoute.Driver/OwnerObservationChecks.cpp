// SPDX-License-Identifier: MPL-2.0
#include <Windows.h>
#include <winioctl.h>
#include "Abi.h"
#include "OwnerObservationMatch.h"
#include <cstdio>
int main() {
    if (!ArOwnerObservationMatch::Check()) return 1;
    std::puts("PASS: owner observation exact first match/order/default/path validation; NOT WFP evidence");
    return 0;
}
