// SPDX-License-Identifier: MPL-2.0
#include <Windows.h>
#include <winioctl.h>
#include "Abi.h"
#include "DriverCapabilities.h"
static_assert(sizeof(AR_REPLY_V12)==104 && AR_MAX_PUBLICATIONS==21,"Unchanged wire and publication quota");
static_assert(AR_CAPABILITIES==7,"Legacy/diagnostic ABI baseline");
static_assert(ArDriverReplyCapabilities==(AR_ENABLE_DAILY_APPLY_CANDIDATE?15:7),"Only the isolated owner lifetime build pairs as 0xF");
int main() { return 0; }
