// SPDX-License-Identifier: MPL-2.0
#pragma once
// Include ntddk.h (kernel) or Windows.h + winioctl.h (user) first.
// Little endian, UTF-16LE, pack(8), no pointers, no native-size integers.
#define AR_DEVICE_TYPE 0x8337
#define AR_IOCTL CTL_CODE(AR_DEVICE_TYPE, 0x800, METHOD_BUFFERED, FILE_READ_DATA | FILE_WRITE_DATA)
#define AR_MAGIC 0x31525241u
#define AR_MAJOR 1
#define AR_MINOR 2
#define AR_MAX_RULES 32
#define AR_PATH_CHARS 512
#define AR_SID_BYTES 68
#define AR_TEST_ONLY 1u
#define AR_POLICY_V4_PROXY_ONLY 2u
#define AR_CAP_EXPERIMENTAL_TCP 1u
#define AR_CAP_PROXY_V4_ONLY_V6_BLOCK 2u
#define AR_CAP_PINNED_RULE_PUBLICATION 4u
#define AR_CAPABILITIES (AR_CAP_EXPERIMENTAL_TCP | AR_CAP_PROXY_V4_ONLY_V6_BLOCK | AR_CAP_PINNED_RULE_PUBLICATION)
#define AR_MAX_PUBLICATIONS 21 // initial Start plus at most 20 successful online Apply commits
enum AR_COMMAND { ArQuery = 1, ArStage = 2, ArActivate = 3, ArAbort = 4, ArStop = 5 };
enum AR_ACTION { ArDirect = 1, ArBlock = 2, ArProxy = 3 };
enum AR_DRIVER_STATE { ArIdle = 0, ArStaged = 1, ArExperimental = 2, ArStopped = 3 };
// No Active/Armed value exists. Supported capability mask excludes network lock.
#pragma pack(push, 8)
struct AR_HEADER {
    UINT32 Magic; UINT16 Major; UINT16 Minor;
    UINT32 Size; UINT32 Command; UINT64 RequestId;
    UINT64 ExpectedRevision; UINT64 Revision;
    UINT32 Flags; UINT32 Reserved;
};
struct AR_RULE {
    UINT32 Action; UINT32 PathBytes; // excludes final NUL; canonical lower-case NT app ID
    UINT16 Path[AR_PATH_CHARS];
};
struct AR_POLICY {
    AR_HEADER Header;
    UINT32 RuleCount; UINT32 SidBytes;
    UINT8 OwnerSid[AR_SID_BYTES]; UINT32 Reserved;
    UINT64 ProxyPid; UINT64 ProxyCreateTime; // raw Windows process FILETIME, NOT .NET ticks
    UINT16 PortV4; UINT16 PortV6; UINT32 Reserved2; // host order; V6 MUST be zero in 1.1
    AR_RULE Rules[AR_MAX_RULES];
};
struct AR_REPLY {
    AR_HEADER Header;
    UINT32 Status; UINT32 State; UINT32 Capabilities; UINT32 LockArmed;
    UINT64 StagedRevision;
};
struct AR_REDIRECT_CONTEXT {
    UINT32 Magic; UINT16 Major; UINT16 Size;
    UINT64 Revision; UINT64 ProcessId;
    UINT16 AddressFamily; UINT16 Port; // port network byte order
    UINT32 ScopeId; UINT8 Address[16];
};
// Frozen 1.1 prefixes are retained as layout types only. The current device
// accepts exactly 1.2; these types do not implement a downgrade path.
struct AR_POLICY_V12 { AR_POLICY Policy; UINT8 PublicationId[16]; };
struct AR_REPLY_V12 {
    AR_REPLY Reply;
    UINT8 ActivePublicationId[16];
    UINT8 StagedPublicationId[16];
};
struct AR_REDIRECT_CONTEXT_V12 {
    AR_REDIRECT_CONTEXT Context;
    UINT8 PublicationId[16];
    UINT32 RuleOrdinal;
    UINT32 Reserved;
};
#pragma pack(pop)
static_assert(sizeof(AR_HEADER) == 48, "header ABI");
static_assert(FIELD_OFFSET(AR_HEADER, ExpectedRevision) == 24, "revision offset");
static_assert(sizeof(AR_RULE) == 1032, "rule ABI");
static_assert(FIELD_OFFSET(AR_POLICY, Rules) == 152, "policy offset");
static_assert(sizeof(AR_POLICY) == 33176, "policy ABI");
static_assert(sizeof(AR_REPLY) == 72, "reply ABI");
static_assert(sizeof(AR_REDIRECT_CONTEXT) == 48, "context ABI");
static_assert(FIELD_OFFSET(AR_POLICY, ProxyPid) == 128, "proxy PID offset");
static_assert(FIELD_OFFSET(AR_POLICY, ProxyCreateTime) == 136, "creation time offset");
static_assert(FIELD_OFFSET(AR_POLICY, PortV4) == 144, "v4 port offset");
static_assert(FIELD_OFFSET(AR_POLICY, PortV6) == 146, "v6 port offset");
static_assert(FIELD_OFFSET(AR_REPLY, Capabilities) == 56, "capabilities offset");
static_assert(FIELD_OFFSET(AR_REPLY, StagedRevision) == 64, "staged revision offset");
static_assert(FIELD_OFFSET(AR_REDIRECT_CONTEXT, Address) == 32, "address offset");
static_assert(sizeof(AR_POLICY_V12) == 33192, "1.2 policy ABI");
static_assert(FIELD_OFFSET(AR_POLICY_V12, PublicationId) == 33176, "policy token offset");
static_assert(sizeof(AR_REPLY_V12) == 104, "1.2 reply ABI");
static_assert(FIELD_OFFSET(AR_REPLY_V12, ActivePublicationId) == 72, "active token offset");
static_assert(FIELD_OFFSET(AR_REPLY_V12, StagedPublicationId) == 88, "staged token offset");
static_assert(sizeof(AR_REDIRECT_CONTEXT_V12) == 72, "1.2 context ABI");
static_assert(FIELD_OFFSET(AR_REDIRECT_CONTEXT_V12, PublicationId) == 48, "context token offset");
static_assert(FIELD_OFFSET(AR_REDIRECT_CONTEXT_V12, RuleOrdinal) == 64, "ordinal offset");
static_assert(FIELD_OFFSET(AR_REDIRECT_CONTEXT_V12, Reserved) == 68, "context reserved offset");
