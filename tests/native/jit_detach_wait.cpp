#include "JitDetachWait.h"
#include <cassert>
#include <cstdio>
#include <cstdint>
#include <initializer_list>
#include <limits>
#include <vector>

using Debugger = STS2DebuggerState;

struct FakeWait {
    uint64_t now = 10000;
    uint64_t readDelay = 0;
    uint64_t oversleep = 0;
    bool frozen = false;
    bool rewindOnPause = false;
    bool rewindOnRead = false;
    size_t reads = 0;
    size_t clocks = 0;
    std::vector<Debugger> states;
    std::vector<uint64_t> pauses;

    FakeWait(std::initializer_list<Debugger> sequence) : states(sequence) {
        assert(!states.empty());
    }

    STS2DetachWaitResult run(uint64_t timeout = 5000, uint64_t interval = 25) {
        return STS2WaitForDebuggerDetach([&]() {
            const size_t index = reads < states.size() ? reads : states.size() - 1;
            ++reads;
            if (rewindOnRead) --now;
            else now += readDelay;
            return states[index];
        }, [&]() {
            ++clocks;
            return now;
        }, [&](uint64_t milliseconds) {
            pauses.push_back(milliseconds);
            if (rewindOnPause) --now;
            else if (!frozen) now += milliseconds + oversleep;
        }, timeout, interval);
    }
};

int main() {
    unsigned cases = 0;
    {
        FakeWait wait{Debugger::Detached};
        auto result = wait.run();
        assert(result.confirmed && result.lastState == Debugger::Detached);
        assert(result.observations == 1 && result.elapsedMilliseconds == 0);
        assert(wait.pauses.empty());
        ++cases;
    }
    for (Debugger initial : {Debugger::Attached, Debugger::Unknown}) {
        FakeWait wait{initial, initial, Debugger::Detached};
        auto result = wait.run();
        assert(result.confirmed && result.lastState == Debugger::Detached);
        assert(result.observations == 3 && result.elapsedMilliseconds == 50);
        assert((wait.pauses == std::vector<uint64_t>{25, 25}));
        ++cases;
    }
    for (Debugger persistent : {Debugger::Attached, Debugger::Unknown}) {
        FakeWait wait{persistent};
        auto result = wait.run(100, 25);
        assert(!result.confirmed && result.lastState == persistent);
        assert(result.observations == 4 && result.elapsedMilliseconds == 100);
        assert((wait.pauses == std::vector<uint64_t>{25, 25, 25, 25}));
        ++cases;
    }
    {
        // A detach that would be observed after an oversleep cannot succeed.
        FakeWait wait{Debugger::Attached, Debugger::Detached};
        wait.oversleep = 100;
        auto result = wait.run(100, 25);
        assert(!result.confirmed && result.lastState == Debugger::Attached);
        assert(result.observations == 1 && result.elapsedMilliseconds == 125);
        assert((wait.pauses == std::vector<uint64_t>{25}));
        ++cases;
    }
    for (uint64_t readDelay : {99, 100, 101}) {
        FakeWait wait{Debugger::Detached};
        wait.readDelay = readDelay;
        auto result = wait.run(100, 25);
        assert(result.confirmed == (readDelay < 100));
        assert(result.lastState == Debugger::Detached && result.observations == 1);
        assert(result.elapsedMilliseconds == readDelay && wait.pauses.empty());
        ++cases;
    }
    {
        // The last requested pause is capped to the remaining deadline.
        FakeWait wait{Debugger::Attached};
        auto result = wait.run(60, 25);
        assert(!result.confirmed && result.elapsedMilliseconds == 60);
        assert(result.observations == 3);
        assert((wait.pauses == std::vector<uint64_t>{25, 25, 10}));
        ++cases;
    }
    {
        FakeWait wait{Debugger::Unknown};
        auto result = wait.run(10, 100);
        assert(!result.confirmed && result.elapsedMilliseconds == 10);
        assert(result.observations == 1);
        assert((wait.pauses == std::vector<uint64_t>{10}));
        ++cases;
    }
    {
        FakeWait wait{Debugger::Attached, Debugger::Detached};
        wait.frozen = true;
        auto result = wait.run();
        assert(!result.confirmed && result.lastState == Debugger::Attached);
        assert(result.observations == 1 && result.elapsedMilliseconds == 0);
        assert((wait.pauses == std::vector<uint64_t>{25}));
        ++cases;
    }
    {
        FakeWait wait{Debugger::Attached, Debugger::Detached};
        wait.rewindOnPause = true;
        auto result = wait.run();
        assert(!result.confirmed && result.lastState == Debugger::Attached);
        assert(result.observations == 1 && result.elapsedMilliseconds == 0);
        assert(wait.pauses.size() == 1);
        ++cases;
    }
    {
        FakeWait wait{Debugger::Detached};
        wait.rewindOnRead = true;
        auto result = wait.run();
        assert(!result.confirmed && result.lastState == Debugger::Detached);
        assert(result.observations == 1 && result.elapsedMilliseconds == 0);
        assert(wait.pauses.empty());
        ++cases;
    }
    for (bool zeroTimeout : {true, false}) {
        FakeWait wait{Debugger::Detached};
        auto result = wait.run(zeroTimeout ? 0 : 100, zeroTimeout ? 25 : 0);
        assert(!result.confirmed && result.lastState == Debugger::Unknown);
        assert(result.observations == 0 && result.elapsedMilliseconds == 0);
        assert(wait.reads == 0 && wait.clocks == 0 && wait.pauses.empty());
        ++cases;
    }
    {
        // Do not compute an absolute deadline that could wrap uint64_t.
        FakeWait wait{Debugger::Attached, Debugger::Detached};
        wait.now = std::numeric_limits<uint64_t>::max() - 50;
        auto result = wait.run(100, 25);
        assert(result.confirmed && result.elapsedMilliseconds == 25);
        assert(result.observations == 2);
        ++cases;
    }
    {
        // Even a monotonically advancing but slow clock has a finite pause
        // budget. No OS sleep, debugger, breakpoint or native probe is used.
        uint64_t now = 0;
        size_t pauses = 0;
        auto result = STS2WaitForDebuggerDetach([]() { return Debugger::Attached; },
            [&]() { return now; }, [&](uint64_t delay) {
                assert(delay == 25);
                ++pauses;
                ++now;
            }, 100, 25);
        assert(!result.confirmed && result.lastState == Debugger::Attached);
        assert(pauses == 4 && result.observations == 5);
        assert(result.elapsedMilliseconds == 4);
        ++cases;
    }
    std::printf("JIT detach wait: %u deterministic cases passed\n", cases);
}
