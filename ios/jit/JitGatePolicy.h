#pragma once
#include <stddef.h>
#include <stdint.h>

// Platform-independent startup policy. CS_DEBUGGED is sticky after detach;
// only a currently attached debugger may service the universal-script BRK.
enum class STS2JitPresence { Unknown = -1, Absent = 0, Present = 1 };
enum class STS2DebuggerState { Unknown = -1, Detached = 0, Attached = 1 };
enum class STS2JitPreparation {
    BlockEntitlement,
    BlockUnknownHardware,
    AwaitRequest,
    AwaitDebugger,
    AwaitDetach,
    PrepareWithScript,
    PrepareWithoutScript,
};

inline STS2JitPreparation STS2PlanJitPreparation(bool hasEntitlement,
        STS2JitPresence txm, bool requested, bool debugged, STS2DebuggerState debugger) {
    if (!hasEntitlement) return STS2JitPreparation::BlockEntitlement;
    if (txm == STS2JitPresence::Unknown) return STS2JitPreparation::BlockUnknownHardware;
    // Preserve the existing Mac/LLDB attach-then-detach path on devices where
    // TXM is positively absent. It never emits a protocol breakpoint.
    if (!requested) {
        if (txm == STS2JitPresence::Absent && debugged && debugger == STS2DebuggerState::Detached)
            return STS2JitPreparation::PrepareWithoutScript;
        return STS2JitPreparation::AwaitRequest;
    }
    if (!debugged || debugger == STS2DebuggerState::Unknown)
        return STS2JitPreparation::AwaitDebugger;
    if (txm == STS2JitPresence::Present)
        return debugger == STS2DebuggerState::Attached
            ? STS2JitPreparation::PrepareWithScript : STS2JitPreparation::AwaitDebugger;
    return debugger == STS2DebuggerState::Detached
        ? STS2JitPreparation::PrepareWithoutScript : STS2JitPreparation::AwaitDetach;
}

inline bool STS2StartupProofIsComplete(bool arenaPrepared, bool detachmentConfirmed,
        bool nativeProbePassed, STS2DebuggerState debugger) {
    return arenaPrepared && detachmentConfirmed && nativeProbePassed &&
        debugger == STS2DebuggerState::Detached;
}

enum class STS2StartupAction {
    AwaitJit,
    AwaitForeground,
    BeginSteamSetup,
    AwaitSteamSetup,
    RequireRestart,
    StartGame,
};

inline STS2StartupAction STS2NextStartupAction(bool verifiedJit, bool contentReady,
        bool bootstrapStarted, bool justInstalled, bool appActive) {
    // Installing game assemblies changes Mono's startup assembly set. Never
    // launch them in the process that initialized Mono for Steam setup, even
    // if the marker becomes visible just before the native ready callback.
    if (justInstalled) return STS2StartupAction::RequireRestart;
    if (!verifiedJit) return STS2StartupAction::AwaitJit;
    if (bootstrapStarted) return STS2StartupAction::AwaitSteamSetup;
    if (!appActive) return STS2StartupAction::AwaitForeground;
    return contentReady ? STS2StartupAction::StartGame : STS2StartupAction::BeginSteamSetup;
}

inline bool STS2ValidSha256(const char *value, size_t length) {
    if (!value || length != 64) return false;
    for (size_t index = 0; index < length; ++index) {
        char c = value[index];
        if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
    }
    return true;
}

inline bool STS2ValidManagedName(const char *name, size_t length) {
    if (!name || length < 5 || length > 180 || name[0] == '.' || name[0] == ' ' || name[length - 1] == ' ') return false;
    for (size_t index = 0; index < length; ++index) {
        unsigned char c = (unsigned char)name[index];
        if (c < 0x20 || c == 0x7f || c == '/' || c == '\\' || c == ':') return false;
    }
    return name[length - 4] == '.' && (name[length - 3] == 'd' || name[length - 3] == 'D') &&
        (name[length - 2] == 'l' || name[length - 2] == 'L') && (name[length - 1] == 'l' || name[length - 1] == 'L');
}

inline bool STS2PositiveDecimal(const char *value, size_t length, uint64_t *result) {
    if (!value || !result || length == 0 || length > 20) return false;
    uint64_t parsed = 0;
    for (size_t index = 0; index < length; ++index) {
        if (value[index] < '0' || value[index] > '9') return false;
        unsigned int digit = (unsigned int)(value[index] - '0');
        if (parsed > (UINT64_MAX - digit) / 10) return false;
        parsed = parsed * 10 + digit;
    }
    if (!parsed) return false;
    *result = parsed;
    return true;
}
