#pragma once
#include "JitGatePolicy.h"
#include <stddef.h>
#include <stdint.h>

struct STS2DetachWaitResult {
    bool confirmed = false;
    STS2DebuggerState lastState = STS2DebuggerState::Unknown;
    uint64_t elapsedMilliseconds = 0;
    size_t observations = 0;
};

// Observe detachment after the caller's single protocol request has returned.
// This helper never requests a detach, executes a breakpoint, or runs a probe.
// Callbacks must return normally; clock() supplies monotonic milliseconds and
// pause(ms) waits on the worker queue, never on the UI thread. Zero timeout or
// polling interval is invalid. A read that finishes at/after the deadline
// cannot confirm detachment, even if its returned state is Detached.
template <typename ReadState, typename MonotonicMilliseconds, typename PauseMilliseconds>
STS2DetachWaitResult STS2WaitForDebuggerDetach(ReadState read,
        MonotonicMilliseconds clock, PauseMilliseconds pause,
        uint64_t timeoutMs = 5000, uint64_t pollIntervalMs = 25) {
    STS2DetachWaitResult result;
    if (!timeoutMs || !pollIntervalMs) return result;

    const uint64_t started = clock();
    uint64_t previous = started;
    // Also bound requested pauses if a broken clock advances more slowly than
    // the waits. Subtraction avoids overflowing an absolute deadline.
    uint64_t pauseBudget = timeoutMs;
    auto updateTime = [&]() {
        const uint64_t now = clock();
        if (now < previous) return false;
        previous = now;
        result.elapsedMilliseconds = now - started;
        return result.elapsedMilliseconds < timeoutMs;
    };

    for (;;) {
        if (!updateTime()) return result;
        result.lastState = read();
        ++result.observations;
        // Reading process information can itself take time. Do not accept a
        // stale/late successful observation or a clock that moved backwards.
        if (!updateTime()) return result;
        if (result.lastState == STS2DebuggerState::Detached) {
            result.confirmed = true;
            return result;
        }
        if (!pauseBudget) return result;

        uint64_t delay = timeoutMs - result.elapsedMilliseconds;
        if (delay > pollIntervalMs) delay = pollIntervalMs;
        if (delay > pauseBudget) delay = pauseBudget;
        const uint64_t beforePause = previous;
        pause(delay);
        pauseBudget -= delay;
        if (!updateTime()) return result;
        // At least one millisecond was requested. A non-advancing clock or a
        // pause callback that does not wait must not create an endless loop.
        if (previous == beforePause) return result;
    }
}
