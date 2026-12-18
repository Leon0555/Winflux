// SPDX-License-Identifier: MPL-2.0
#pragma once
namespace ArOwnerDirectAdmission {
constexpr UINT32 Check(bool running, bool gap, bool resources, bool pending, bool barrier) {
    if (!running || gap) return 0xc00000bbu;
    if (resources) return 0xc000009au;
    if (pending || barrier) return 0x80000011u;
    return 0;
}
static_assert(Check(true,false,false,false,false)==0 &&
    Check(true,true,false,false,false)==0xc00000bbu &&
    Check(true,false,true,false,false)==0xc000009au &&
    Check(true,false,false,true,false)==0x80000011u &&
    Check(true,false,false,false,true)==0x80000011u &&
    Check(false,false,false,false,false)==0xc00000bbu, "Pre-BFE admission statuses");
}
