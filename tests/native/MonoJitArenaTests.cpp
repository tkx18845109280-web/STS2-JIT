// Portable allocator tests: no Apple SDK, Mono, debugger, or game files needed.
// Build with C++17, -pthread, -Wall -Wextra -Werror; run the resulting executable.
#include "../../ios/jit/MonoJitArena.h"
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <random>
#include <set>
#include <thread>

namespace {
constexpr size_t page = 16384;
constexpr uintptr_t rx = (uintptr_t)0x100000000ULL;
constexpr uintptr_t rw = (uintptr_t)0x200000000ULL;

void check(bool condition, const char *message) {
    if (!condition) {
        std::fprintf(stderr, "FAIL: %s\n", message);
        std::abort();
    }
}

void geometry_and_bounds() {
    sts2::JitArena arena;
    check(!arena.allocate(page), "unprepared allocations fail");
    check(!arena.initialize(rx, rx, 8 * page, page), "aliases cannot overlap");
    check(!arena.initialize(rx + 1, rw, 8 * page, page), "base must be aligned");
    check(!arena.initialize(rx, rw, 8 * page, 3), "page size must be a power of two");
    check(!arena.initialize(UINTPTR_MAX - page + 1, rw, 2 * page, page), "address overflow rejected");
    check(arena.initialize(rx, rw, 8 * page, page), "valid geometry accepted");
    check(!arena.initialize(rx, rw, 8 * page, page), "cannot reset a live arena");
    check(!arena.allocate(0) && !arena.allocate(SIZE_MAX), "zero and overflowing allocations fail");
    check(arena.allocate(page + 1) == rx, "allocation rounds to whole pages");
    check(arena.used_bytes() == 2 * page, "rounded allocation is accounted");
    check(arena.writable(rx + 12, page) == rw + 12, "alias preserves byte offset across pages");
    check(!arena.writable(rx + page, page + 1), "writes cannot enter an unallocated page");
    check(!arena.writable(rx - 1, 2), "write cannot start before RX arena");
    check(!arena.writable(rx, SIZE_MAX), "write end overflow rejected");
    check(!arena.writable(rw, 4), "RW address is not reinterpreted as an RX address");
    check(arena.managed_range(rx - 8, 16), "cross-boundary OS operations stay managed");
    check(arena.managed_range(rw, 1), "OS operations cannot unmap the RW alias");
    check(arena.managed_range(rx, 0), "zero-length arena operation stays managed");
    check(!arena.managed_range(rx + 8 * page, 1), "range after RX is ordinary memory");
    check(!arena.release(rx + 1, page), "unaligned free rejected");
    check(!arena.release(rx, 3 * page), "free containing unused page rejected atomically");
    check(arena.used_bytes() == 2 * page, "invalid free does not change occupancy");
    check(arena.release(rx, page), "page-aligned prefix free succeeds");
    check(!arena.release(rx, page), "double free rejected");
    check(arena.release(rx + page, 1), "short final page free rounds up");
    check(arena.used_bytes() == 0, "all pages recycled");
}

void alignment_trim_and_exhaustion() {
    sts2::JitArena arena;
    check(arena.initialize(rx, rw, 8 * page, page), "initialize trim test");
    check(arena.allocate(8 * page) == rx, "entire arena allocated");
    check(!arena.allocate(1), "exhaustion cannot invent executable memory");
    // mono_valloc_aligned overallocates, then independently frees both ends.
    check(arena.release(rx, 2 * page), "aligned allocation prefix trim");
    check(arena.release(rx + 6 * page, 2 * page), "aligned allocation suffix trim");
    check(arena.writable(rx + 2 * page, 4 * page) == rw + 2 * page, "trimmed middle remains live");
    check(!arena.allocate(3 * page), "separated holes cannot satisfy a contiguous request");
    check(arena.allocate(page, rx + 6 * page, true) == rx + 6 * page, "fixed allocation inside free arena");
    check(!arena.allocate(page, rx + 2 * page, true), "fixed cannot overwrite active code");
    check(!arena.allocate(page, rx - page, true), "fixed cannot create external RX region");
    check(arena.allocate(page, rx - page, false) == rx, "out-of-arena hint permits normal first fit");
    check(arena.release(rx, page), "release hinted allocation");
    check(arena.release(rx + 6 * page, page), "release fixed allocation");
    check(arena.release(rx + 2 * page, 4 * page), "release trimmed middle");
    check(arena.allocate(8 * page) == rx, "adjacent free ranges coalesce for full reuse");
}

void randomized_reference_model() {
    constexpr size_t count = 97;
    sts2::JitArena arena;
    check(arena.initialize(rx, rw, count * page, page), "initialize random test");
    std::vector<bool> model(count, false);
    std::mt19937 random(0x53545332);
    for (size_t iteration = 0; iteration < 40000; ++iteration) {
        size_t length = 1 + random() % 12;
        size_t at = random() % (count + 2);
        if (random() % 3 == 0) {
            bool expected = at < count && length <= count - at;
            if (expected) for (size_t i = at; i < at + length; ++i) expected &= model[i];
            check(arena.release(rx + at * page, length * page) == expected, "random free matches model");
            if (expected) for (size_t i = at; i < at + length; ++i) model[i] = false;
        } else {
            bool fixed = random() % 3 == 0;
            bool hint = fixed || random() % 2;
            size_t first = count;
            auto fits = [&](size_t index) {
                if (index >= count || length > count - index) return false;
                for (size_t i = index; i < index + length; ++i) if (model[i]) return false;
                return true;
            };
            if (hint && fits(at)) first = at;
            if (first == count && !fixed) {
                for (size_t i = 0; i < count; ++i) if (fits(i)) { first = i; break; }
            }
            // Use a non-page-multiple length to exercise rounding on each pass.
            uintptr_t result = arena.allocate(length * page - 17, hint ? rx + at * page : 0, fixed);
            check(result == (first == count ? 0 : rx + first * page), "random allocation matches model");
            if (first != count) for (size_t i = first; i < first + length; ++i) model[i] = true;
        }
        size_t used = 0;
        for (size_t i = 0; i < count; ++i) {
            used += model[i] ? page : 0;
            check(arena.writable(rx + i * page + 7, 4) == (model[i] ? rw + i * page + 7 : 0),
                "random alias lookup matches live pages");
        }
        check(arena.used_bytes() == used, "random occupancy accounting matches model");
    }
}

void concurrent_allocation() {
    sts2::JitArena arena;
    check(arena.initialize(rx, rw, 512 * page, page), "initialize concurrency test");
    std::mutex ownership_mutex;
    std::set<uintptr_t> owned_pages;
    std::atomic<bool> start{false};
    std::vector<std::thread> threads;
    for (unsigned worker = 0; worker < 8; ++worker) {
        threads.emplace_back([&, worker] {
            while (!start.load(std::memory_order_acquire)) std::this_thread::yield();
            for (size_t i = 0; i < 10000; ++i) {
                size_t length = 1 + (i + worker) % 4;
                uintptr_t address = arena.allocate(length * page);
                check(address != 0, "concurrent allocations fit expected budget");
                {
                    std::lock_guard<std::mutex> guard(ownership_mutex);
                    for (size_t n = 0; n < length; ++n)
                        check(owned_pages.insert(address + n * page).second, "no page is handed to two threads");
                }
                check(arena.writable(address + 3, length * page - 3) == rw + address - rx + 3,
                    "concurrent alias lookup remains valid");
                {
                    std::lock_guard<std::mutex> guard(ownership_mutex);
                    for (size_t n = 0; n < length; ++n)
                        check(owned_pages.erase(address + n * page) == 1, "thread owns every page it releases");
                    check(arena.release(address, length * page), "concurrent free succeeds");
                }
            }
        });
    }
    start.store(true, std::memory_order_release);
    for (auto &thread : threads) thread.join();
    check(owned_pages.empty() && arena.used_bytes() == 0, "concurrent allocations fully recycled");
}
} // namespace

int main() {
    geometry_and_bounds();
    alignment_trim_and_exhaustion();
    randomized_reference_model();
    concurrent_allocation();
    std::puts("PASS: JIT arena bounds, alias ranges, partial frees, exhaustion, 40,000 model operations and 80,000 concurrent allocations");
}
