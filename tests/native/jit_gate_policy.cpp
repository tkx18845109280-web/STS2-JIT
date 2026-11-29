#include "JitGatePolicy.h"
#include <cassert>
#include <cstdio>
#include <initializer_list>

int main() {
    using Presence = STS2JitPresence;
    using Debugger = STS2DebuggerState;
    using Plan = STS2JitPreparation;
    const Presence hardware[] = {Presence::Unknown, Presence::Absent, Presence::Present};
    const Debugger debugger[] = {Debugger::Unknown, Debugger::Detached, Debugger::Attached};
    unsigned states = 0;
    for (bool entitlement : {false, true})
    for (Presence txm : hardware)
    for (bool requested : {false, true})
    for (bool debugged : {false, true})
    for (Debugger attachment : debugger) {
        ++states;
        Plan plan = STS2PlanJitPreparation(entitlement, txm, requested, debugged, attachment);
        if (!entitlement) assert(plan == Plan::BlockEntitlement);
        if (entitlement && txm == Presence::Unknown) assert(plan == Plan::BlockUnknownHardware);
        if (plan == Plan::PrepareWithScript) {
            assert(entitlement && requested && debugged);
            assert(txm == Presence::Present && attachment == Debugger::Attached);
        }
        if (plan == Plan::PrepareWithoutScript) {
            assert(entitlement && debugged);
            assert(txm == Presence::Absent && attachment == Debugger::Detached);
        }
        if (!debugged || attachment == Debugger::Unknown) {
            assert(plan != Plan::PrepareWithScript && plan != Plan::PrepareWithoutScript);
        }
        if (!requested) assert(plan != Plan::PrepareWithScript);
    }
    // The process flag survives a previous detach, but cannot authorize BRK.
    assert(STS2PlanJitPreparation(true, Presence::Present, true, true, Debugger::Detached)
        == Plan::AwaitDebugger);
    // Even a live debugger must not cause an unsolicited protocol request.
    assert(STS2PlanJitPreparation(true, Presence::Present, false, true, Debugger::Attached)
        == Plan::AwaitRequest);
    assert(STS2PlanJitPreparation(true, Presence::Present, true, true, Debugger::Attached)
        == Plan::PrepareWithScript);
    assert(STS2PlanJitPreparation(true, Presence::Absent, true, true, Debugger::Attached)
        == Plan::AwaitDetach);
    assert(STS2PlanJitPreparation(true, Presence::Absent, true, true, Debugger::Detached)
        == Plan::PrepareWithoutScript);
    // Preserve the earlier signed Mac/LLDB launch path only on non-TXM devices.
    assert(STS2PlanJitPreparation(true, Presence::Absent, false, true, Debugger::Detached)
        == Plan::PrepareWithoutScript);
    assert(STS2PlanJitPreparation(true, Presence::Absent, false, true, Debugger::Attached)
        == Plan::AwaitRequest);

    unsigned proofs = 0;
    for (bool arena : {false, true})
    for (bool detached : {false, true})
    for (bool nativeProbe : {false, true})
    for (Debugger attachment : debugger) {
        ++proofs;
        bool ready = STS2StartupProofIsComplete(arena, detached, nativeProbe, attachment);
        // A missing memory, detach, or native proof must independently block.
        if (!arena || !detached || !nativeProbe || attachment != Debugger::Detached) assert(!ready);
        else assert(ready);
    }
    using Action = STS2StartupAction;
    unsigned routes = 0;
    for (bool verified : {false, true})
    for (bool content : {false, true})
    for (bool installing : {false, true})
    for (bool installedNow : {false, true})
    for (bool active : {false, true}) {
        ++routes;
        Action action = STS2NextStartupAction(verified, content, installing, installedNow, active);
        if (installedNow) assert(action == Action::RequireRestart);
        else if (!verified) assert(action == Action::AwaitJit);
        else if (installing) assert(action == Action::AwaitSteamSetup);
        else if (!active) assert(action == Action::AwaitForeground);
        else if (content) assert(action == Action::StartGame);
        else assert(action == Action::BeginSteamSetup);
        if (action == Action::BeginSteamSetup || action == Action::StartGame)
            assert(verified && active && !installing && !installedNow);
    }
    // A clean install must acquire JIT without requiring game content first.
    assert(STS2NextStartupAction(false, false, false, false, true) == Action::AwaitJit);
    assert(STS2NextStartupAction(true, false, false, false, true) == Action::BeginSteamSetup);
    // Marker publication may beat the ready callback. Keep the installer's
    // already initialized Mono process alive, never boot the new assemblies.
    assert(STS2NextStartupAction(true, true, true, false, true) == Action::AwaitSteamSetup);
    assert(STS2NextStartupAction(true, true, true, true, true) == Action::RequireRestart);
    // A fresh process must prove JIT again before loading its installed game.
    assert(STS2NextStartupAction(false, true, false, false, true) == Action::AwaitJit);
    assert(STS2NextStartupAction(true, true, false, false, true) == Action::StartGame);
    std::printf("JIT gate policy: %u acquisition states, %u startup proofs and %u install routes passed\n",
        states, proofs, routes);
}
