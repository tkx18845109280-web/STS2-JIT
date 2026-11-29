#pragma once

// Portable page bookkeeping for the prepared JIT arena. This class never maps,
// protects or touches executable memory; MonoJitMemory.mm owns the OS mappings.
// Freed pages retain their backing and debugger preparation for process life.
#include <algorithm>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <limits>
#include <mutex>
#include <vector>

namespace sts2 {

class JitArena {
public:
    bool initialize(uintptr_t rx, uintptr_t rw, size_t bytes, size_t page_size) {
        std::lock_guard<std::mutex> lock(mutex_);
        if (bytes_ || !rx || !rw || !page_size || (page_size & (page_size - 1)) ||
            !bytes || bytes % page_size || rx % page_size || rw % page_size ||
            bytes > UINTPTR_MAX - rx || bytes > UINTPTR_MAX - rw ||
            overlaps(rx, bytes, rw, bytes)) return false;
        // Allocate metadata before publishing the initialized arena.
        std::vector<std::atomic<unsigned char>> pages(bytes / page_size);
        for (auto &item : pages) item.store(0, std::memory_order_relaxed);
        pages_.swap(pages);
        rx_ = rx;
        rw_ = rw;
        bytes_ = bytes;
        page_size_ = page_size;
        initialized_.store(true, std::memory_order_release);
        return true;
    }

    uintptr_t allocate(size_t bytes, uintptr_t preferred = 0, bool fixed = false) {
        std::lock_guard<std::mutex> lock(mutex_);
        size_t count;
        if (!page_count(bytes, count)) return 0;
        size_t first;
        if (preferred >= rx_ && preferred - rx_ < bytes_ && preferred % page_size_ == 0) {
            first = (preferred - rx_) / page_size_;
            if (free_pages(first, count)) return claim(first, count);
        }
        if (fixed) return 0;
        // First-fit over a small preallocated bitmap. Adjacent frees coalesce
        // naturally, including both trims made by mono_valloc_aligned.
        size_t run = 0;
        for (size_t i = 0; i < pages_.size(); ++i) {
            run = pages_[i].load(std::memory_order_relaxed) ? 0 : run + 1;
            if (run == count) return claim(i + 1 - count, count);
        }
        return 0;
    }

    bool release(uintptr_t address, size_t bytes) {
        std::lock_guard<std::mutex> lock(mutex_);
        size_t count;
        if (!page_count(bytes, count) || address < rx_ || address % page_size_ ||
            address - rx_ >= bytes_) return false;
        size_t first = (address - rx_) / page_size_;
        if (count > pages_.size() - first) return false;
        for (size_t i = first; i < first + count; ++i)
            if (!pages_[i].load(std::memory_order_relaxed)) return false;
        for (size_t i = first; i < first + count; ++i) pages_[i].store(0, std::memory_order_release);
        used_pages_ -= count;
        return true;
    }

    uintptr_t writable(uintptr_t address, size_t bytes) const {
        if (!live_range(address, bytes)) return 0;
        return rw_ + (address - rx_);
    }

    bool managed_range(uintptr_t address, size_t bytes) const {
        if (!initialized_.load(std::memory_order_acquire)) return false;
        // A zero-sized request at an arena address still must not reach an OS
        // protection/unmap path. Overflowing ranges are treated conservatively.
        size_t extent = bytes ? bytes : 1;
        return overlaps(address, extent, rx_, bytes_) || overlaps(address, extent, rw_, bytes_);
    }

    size_t rounded_size(size_t bytes) const {
        size_t count;
        return page_count(bytes, count) ? count * page_size_ : 0;
    }

    size_t used_bytes() const {
        std::lock_guard<std::mutex> lock(mutex_);
        return used_pages_ * page_size_;
    }

private:
    static bool overlaps(uintptr_t a, size_t a_size, uintptr_t b, size_t b_size) {
        // Subtraction avoids an overflowing end-address calculation.
        return a <= b ? b - a < a_size : a - b < b_size;
    }

    bool page_count(size_t bytes, size_t &count) const {
        if (!initialized_.load(std::memory_order_acquire) || !bytes || bytes > bytes_) return false;
        count = 1 + (bytes - 1) / page_size_;
        return count <= pages_.size();
    }

    bool free_pages(size_t first, size_t count) const {
        if (first >= pages_.size() || count > pages_.size() - first) return false;
        for (size_t i = first; i < first + count; ++i)
            if (pages_[i].load(std::memory_order_relaxed)) return false;
        return true;
    }

    uintptr_t claim(size_t first, size_t count) {
        for (size_t i = first; i < first + count; ++i) pages_[i].store(1, std::memory_order_release);
        used_pages_ += count;
        return rx_ + first * page_size_;
    }

    bool live_range(uintptr_t address, size_t bytes) const {
        if (!initialized_.load(std::memory_order_acquire) || !bytes || address < rx_ || address - rx_ >= bytes_ ||
            bytes > bytes_ - (address - rx_)) return false;
        size_t first = (address - rx_) / page_size_;
        size_t last = (address - rx_ + bytes - 1) / page_size_;
        for (size_t i = first; i <= last; ++i)
            if (!pages_[i].load(std::memory_order_acquire)) return false;
        return true;
    }

    mutable std::mutex mutex_;
    // The hot emission/patch lookup path must not hold an unregistered native
    // mutex that Mono's preemptive GC could suspend. Mapping geometry is immutable
    // after publication and page liveness uses lock-free byte atomics. Alloc/free
    // are serialized; their Mono call sites wrap the lock in a critical region.
    static_assert(std::atomic<unsigned char>::is_always_lock_free, "Byte atomics must be lock-free");
    std::atomic<bool> initialized_{false};
    uintptr_t rx_ = 0, rw_ = 0;
    size_t bytes_ = 0, page_size_ = 0, used_pages_ = 0;
    std::vector<std::atomic<unsigned char>> pages_;
};

} // namespace sts2
