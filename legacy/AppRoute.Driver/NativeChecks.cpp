// SPDX-License-Identifier: MPL-2.0
// User-mode pure-check executable: never opens the driver or calls WFP.
#include <Windows.h>
#include <winioctl.h>
#include <cassert>
#include <cstdio>
#include <cstring>
#include <initializer_list>
#include "PolicyChecks.h"
static void Store(BYTE* bytes, unsigned offset, UINT64 value, unsigned width) {
    for (unsigned i = 0; i < width; ++i) bytes[offset + i] = static_cast<BYTE>(value >> (i * 8));
}
int main() {
    static_assert(AR_IOCTL == 0x8337e000u, "unchanged IOCTL");
    static_assert(AR_CAPABILITIES == 7, "exact capability mask");
    static_assert(AR_MAX_PUBLICATIONS == 21 && AR_MAX_RULES == 32, "20 Apply commits; ordinal remains five bits");
    static_assert(AR_MAJOR == 1 && AR_MINOR == 2, "exact native version");
    BYTE bytes[33192] = {};
    Store(bytes, 0, 0x31525241, 4); Store(bytes, 4, 1, 2); Store(bytes, 6, 2, 2);
    Store(bytes, 8, 33192, 4); Store(bytes, 12, 2, 4); Store(bytes, 16, 7, 8);
    Store(bytes, 24, 8, 8); Store(bytes, 32, 9, 8); Store(bytes, 40, 3, 4);
    Store(bytes, 128, 1234, 8); Store(bytes, 136, 0x01dd000012345678ull, 8);
    Store(bytes, 144, 31001, 2); // V6 bytes 146..147 deliberately zero.
    const UINT8 token[16] = {0x10,0x21,0x32,0x43,0x54,0x65,0x76,0x87,0x98,0xa9,0xba,0xcb,0xdc,0xed,0xfe,0x0f};
    std::memcpy(bytes + 33176, token, 16);
    AR_POLICY_V12 wire; std::memcpy(&wire, bytes, sizeof(wire));
    auto& p = wire.Policy;
    UINT8 zero[16] = {};
    assert(ArTokenNonzero(wire.PublicationId) && !ArTokenNonzero(zero));
    assert(ArTokenEqual(wire.PublicationId, token) && !ArTokenEqual(token, zero));
    for (UINT64 sequence = 1; sequence <= AR_MAX_PUBLICATIONS + 1; ++sequence) for (UINT32 ordinal = 0; ordinal < 32; ++ordinal) {
        UINT64 key = ArBindingKey(sequence, ordinal);
        assert(ArBindingSequence(key) == sequence && ArBindingOrdinal(key) == ordinal);
    }
    const UINT64 maxSequence = ~UINT64(0) >> 5;
    assert(ArBindingSequence(ArBindingKey(maxSequence, 31)) == maxSequence && ArBindingOrdinal(ArBindingKey(maxSequence, 31)) == 31);
    AR_REDIRECT_CONTEXT_V12 context = {};
    context.Context.Magic = AR_MAGIC; context.Context.Major = 1; context.Context.Size = 72;
    context.Context.Revision = 9; context.RuleOrdinal = 1;
    std::memcpy(context.PublicationId, token, 16);
    assert(context.Reserved == 0 && ArTokenEqual(context.PublicationId, wire.PublicationId));
    assert(ArExactVersion(p.Header) && ArStageFlagsValid(p.Header.Flags));
    for (UINT32 command = ArQuery; command <= ArStop; ++command) {
        auto query = p.Header; query.Command = command;
        assert(ArExactVersion(query)); query.Minor = 1; assert(!ArExactVersion(query));
    }
    assert(ArRelayFieldsValid(true, p) && ArNextRevision(p.Header.Revision, p.Header.ExpectedRevision));
    assert(p.ProxyPid == 1234 && p.ProxyCreateTime == 0x01dd000012345678ull && p.PortV4 == 31001 && !p.PortV6);
    for (UINT16 major : {UINT16(0), UINT16(2)}) { auto h = p.Header; h.Major = major; assert(!ArExactVersion(h)); }
    for (UINT16 minor : {UINT16(0), UINT16(1), UINT16(3), UINT16(65535)}) { auto h = p.Header; h.Minor = minor; assert(!ArExactVersion(h)); }
    auto h = p.Header; h.Magic ^= 1; assert(!ArExactVersion(h));
    for (UINT32 flags : {0u, 1u, 2u, 4u, 7u, 0xffffffffu}) assert(!ArStageFlagsValid(flags));
    auto bad = p; bad.PortV6 = 31002; assert(!ArRelayFieldsValid(true, bad));
    bad = p; bad.PortV4 = 0; assert(!ArRelayFieldsValid(true, bad));
    bad = p; bad.ProxyPid = 0; assert(!ArRelayFieldsValid(true, bad));
    bad = p; bad.ProxyPid = 0x100000000ull; assert(!ArRelayFieldsValid(true, bad));
    bad = p; bad.ProxyPid = 0xffffffffu; assert(ArRelayFieldsValid(true, bad));
    bad = p; bad.ProxyCreateTime = 0; assert(!ArRelayFieldsValid(true, bad));
    AR_POLICY empty = {}; assert(ArRelayFieldsValid(false, empty));
    empty.ProxyPid = 1; assert(!ArRelayFieldsValid(false, empty)); empty.ProxyPid = 0;
    empty.ProxyCreateTime = 1; assert(!ArRelayFieldsValid(false, empty)); empty.ProxyCreateTime = 0;
    empty.PortV4 = 1; assert(!ArRelayFieldsValid(false, empty)); empty.PortV4 = 0;
    empty.PortV6 = 1; assert(!ArRelayFieldsValid(false, empty));
    assert(!ArNextRevision(0, 0) && !ArNextRevision(8, 8) && !ArNextRevision(7, 8));
    assert(ArNextRevision(9, 8) && !ArNextRevision(~UINT64(0), ~UINT64(0)));
    // Same guard is called for all four actual registered layers. This exercises
    // only its pure family/action ordering, not classify, WFP or network behavior.
    for (bool v6 : {false, true}) for (UINT32 action : {1u, 2u, 3u}) {
        assert(ArFamilyGuard(true, v6, action) == ArPermitLoopback);
        assert(ArFamilyGuard(false, v6, action) == (v6 && action == 3 ? ArBlockV6Proxy : ArContinuePolicy));
    }
    std::puts("PASS: byte-layout/version/flags/relay/revision/family-guard pure checks; NOT kernel/WFP tests");
    return 0;
}
