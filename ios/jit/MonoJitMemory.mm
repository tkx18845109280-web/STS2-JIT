#include <sys/mman.h>
#include <sys/sysctl.h>
#include <sys/proc.h>
#include <mach/mach.h>
#include <libkern/OSCacheControl.h>
#include <unistd.h>
#include <atomic>
#include <mutex>
#include <new>
#include <errno.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <stdint.h>
#include "MonoJitMemory.h"
#include "MonoJitArena.h"

#if !defined(__APPLE__) || !defined(__aarch64__)
#error "The native JIT mapping backend requires Apple arm64; test MonoJitArena.h separately on other hosts."
#endif

// iPhoneOS exposes the vm_* interface; mach_vm.h is explicitly unsupported.
// This backend is arm64-only, so these SDK types must hold every arena address
// and length without narrowing when calling vm_region_64/vm_remap/vm_deallocate.
static_assert(sizeof(vm_address_t) == sizeof(uintptr_t) && sizeof(vm_address_t) == 8,
    "The iOS JIT backend requires 64-bit vm_address_t");
static_assert(sizeof(vm_size_t) == sizeof(size_t) && sizeof(vm_size_t) == 8,
    "The iOS JIT backend requires 64-bit vm_size_t");

extern "C" int csops(pid_t, unsigned int, void *, size_t);

namespace {

sts2::JitArena arena;
std::mutex preparation_mutex;
std::atomic<bool> prepared{false};
std::atomic<const char *> last_error{"The JIT arena has not been prepared."};
size_t prepared_bytes;
int prepared_with_script;

int fail(const char *message, int error) {
    last_error.store(message, std::memory_order_release);
    errno = error;
    fprintf(stderr, "[JIT arena] %s\n", message);
    return 0;
}

// Matching https://github.com/StikDebug/StikJIT/blob/main/INTEGRATION.md.
// x0/x1 are the requested address/length; the script returns the RX address in x0.
// Never invoke this after the script has detached. All future allocations reuse
// the pages prepared by this single call.
__attribute__((noinline, optnone, naked))
void *prepare_region(void *, size_t) {
    __asm__("mov x16, #1\n"
            "brk #0xf00d\n"
            "ret\n");
}

bool debugged() {
    uint32_t flags = 0;
    return csops(getpid(), 0, &flags, sizeof(flags)) == 0 && (flags & 0x10000000u);
}

bool debugger_attached() {
    // CS_DEBUGGED is sticky after detach. P_TRACED is the current attachment;
    // both are required before the protocol breakpoint. Unknown fails closed.
    struct kinfo_proc process = {};
    size_t size = sizeof(process);
    int query[] = {CTL_KERN, KERN_PROC, KERN_PROC_PID, getpid()};
    return sysctl(query, 4, &process, &size, nullptr, 0) == 0 &&
        size == sizeof(process) && (process.kp_proc.p_flag & P_TRACED);
}

bool has_permissions(uintptr_t address, size_t size, vm_prot_t expected) {
    uintptr_t end = address + size;
    while (address < end) {
        vm_address_t region = (vm_address_t)address;
        vm_size_t length = 0;
        vm_region_basic_info_data_64_t info = {};
        mach_msg_type_number_t count = VM_REGION_BASIC_INFO_COUNT_64;
        mach_port_t object = MACH_PORT_NULL;
        kern_return_t result = vm_region_64(mach_task_self(), &region, &length,
            VM_REGION_BASIC_INFO_64, (vm_region_info_t)&info, &count, &object);
        if (object != MACH_PORT_NULL) mach_port_deallocate(mach_task_self(), object);
        if (result != KERN_SUCCESS || region > address || !length ||
            length > UINTPTR_MAX - region || region + length <= address ||
            info.protection != expected) return false;
        address = (uintptr_t)(region + length);
    }
    return true;
}

void release_mapping(uintptr_t address, size_t size) {
    if (address) vm_deallocate(mach_task_self(), (vm_address_t)address, (vm_size_t)size);
}

} // namespace

extern "C" int sts2_jit_prepare_arena(size_t bytes, int requires_script) {
    std::lock_guard<std::mutex> lock(preparation_mutex);
    if (!bytes) bytes = STS2_JIT_DEFAULT_ARENA_BYTES;
    size_t page = (size_t)getpagesize();
    if (!page || (page & (page - 1)) || bytes < page ||
        bytes > (size_t)1024 * 1024 * 1024 || bytes > SIZE_MAX - (page - 1))
        return fail("Invalid arena size (supported range: one page through 1 GiB).", EINVAL);
    bytes = (bytes + page - 1) & ~(page - 1);
    requires_script = !!requires_script;
    if (prepared.load(std::memory_order_acquire)) {
        if (bytes == prepared_bytes && requires_script == prepared_with_script) return 1;
        return fail("The prepared arena cannot be resized or change JIT mode in this process.", EALREADY);
    }
    if (!debugged()) return fail("The process is not debug-enabled; enable JIT before preparing memory.", EPERM);
    if (requires_script && !debugger_attached())
        return fail("The universal JIT script must be currently attached before preparing the arena.", EPERM);

    uintptr_t rx = 0;
    if (requires_script) {
        // debugserver allocates RX and prepares EVERY page before returning.
        // Requesting a new region (x0 == NULL) also makes a skipped/unsupported
        // breakpoint fail with NULL rather than accepting an unchanged input.
        rx = (uintptr_t)prepare_region(nullptr, bytes);
        if (!rx || rx == UINTPTR_MAX || rx % page || bytes > UINTPTR_MAX - rx)
            return fail("The universal JIT script did not return a valid executable arena.", EACCES);
    } else {
        // Legacy path is selected only when the gate establishes TXM absence.
        // Materialize zero-fill pages before aliasing, as in the upstream port.
        void *mapping = mmap(nullptr, bytes, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANON, -1, 0);
        if (mapping == MAP_FAILED) return fail("Could not allocate the legacy JIT arena.", ENOMEM);
        rx = (uintptr_t)mapping;
        memset(mapping, 0, bytes);
        if (mprotect(mapping, bytes, PROT_READ | PROT_EXEC) != 0) {
            int error = errno;
            release_mapping(rx, bytes);
            return fail("Could not make the legacy JIT arena executable.", error);
        }
    }
    if (!has_permissions(rx, bytes, VM_PROT_READ | VM_PROT_EXECUTE)) {
        release_mapping(rx, bytes);
        return fail("JIT preparation did not produce a complete read/execute mapping.", EACCES);
    }

    vm_address_t rw = 0;
    vm_prot_t current = 0, maximum = 0;
    kern_return_t remapped = vm_remap(mach_task_self(), &rw, (vm_size_t)bytes, 0, VM_FLAGS_ANYWHERE,
        mach_task_self(), (vm_address_t)rx, false, &current, &maximum, VM_INHERIT_NONE);
    if (remapped != KERN_SUCCESS) {
        release_mapping(rx, bytes);
        return fail("Could not create a shared writable alias of the prepared arena.", ENOMEM);
    }
    if (mprotect((void *)rw, bytes, PROT_READ | PROT_WRITE) != 0 ||
        !has_permissions((uintptr_t)rw, bytes, VM_PROT_READ | VM_PROT_WRITE) ||
        !has_permissions(rx, bytes, VM_PROT_READ | VM_PROT_EXECUTE)) {
        release_mapping((uintptr_t)rw, bytes);
        release_mapping(rx, bytes);
        return fail("The prepared arena could not retain separate RX and RW protections.", EACCES);
    }
    try {
        if (!arena.initialize(rx, (uintptr_t)rw, bytes, page)) {
            release_mapping((uintptr_t)rw, bytes);
            release_mapping(rx, bytes);
            return fail("The prepared arena addresses or page geometry are invalid.", EINVAL);
        }
    } catch (const std::bad_alloc &) {
        release_mapping((uintptr_t)rw, bytes);
        release_mapping(rx, bytes);
        return fail("Could not allocate JIT arena bookkeeping.", ENOMEM);
    }
    prepared_bytes = bytes;
    prepared_with_script = requires_script;
    last_error.store("", std::memory_order_release);
    prepared.store(true, std::memory_order_release);
    fprintf(stderr, "[JIT arena] Prepared %zu MiB with separate RX/RW aliases (%s). Detach and probe still required.\n",
        bytes / (1024 * 1024), requires_script ? "universal protocol" : "legacy");
    return 1;
}

extern "C" int sts2_jit_arena_ready(void) {
    return prepared.load(std::memory_order_acquire) ? 1 : 0;
}

extern "C" const char *sts2_jit_last_error(void) {
    return last_error.load(std::memory_order_acquire);
}

extern "C" void *sts2_jit_alloc_at(void *preferred, size_t size, int fixed) {
    if (!sts2_jit_arena_ready()) {
        fail("Executable allocation requested before arena preparation.", EPERM);
        return nullptr;
    }
    uintptr_t address = arena.allocate(size, (uintptr_t)preferred, !!fixed);
    if (!address) {
        fail("Prepared JIT arena exhausted or requested range unavailable; no unprepared RX fallback is allowed.", ENOMEM);
        return nullptr;
    }
    size_t rounded = arena.rounded_size(size);
    void *alias = (void *)arena.writable(address, rounded);
    // A newly claimed range is private to this caller until we return.
    memset(alias, 0, rounded);
    return (void *)address;
}

extern "C" void *sts2_jit_alloc(size_t size) {
    return sts2_jit_alloc_at(nullptr, size, 0);
}

extern "C" int sts2_jit_free(void *address, size_t size) {
    if (!arena.release((uintptr_t)address, size)) {
        fail("Invalid JIT free: the range is unaligned, unallocated, or outside the RX arena.", EINVAL);
        return -1;
    }
    // Do not munmap, madvise, or revoke execute: recycled pages must retain the
    // backing that the debugger prepared before detach.
    return 0;
}

extern "C" int sts2_jit_managed_range(const void *address, size_t size) {
    return arena.managed_range((uintptr_t)address, size) ? 1 : 0;
}

extern "C" void *sts2_jit_writable(void *address, size_t size) {
    if (!size) return address;
    if (!arena.managed_range((uintptr_t)address, size)) return address;
    uintptr_t alias = arena.writable((uintptr_t)address, size);
    if (!alias) {
        fail("Invalid JIT write: the range crosses the arena boundary or includes freed pages.", EFAULT);
        abort();
    }
    return (void *)alias;
}

extern "C" void sts2_jit_flush(void *address, size_t size) {
    if (!size) return;
    void *alias = sts2_jit_writable(address, size);
    // The data cache was dirtied through RW; the instruction cache executes RX.
    // Invalidating only the RX virtual address does not express that ordering.
    std::atomic_thread_fence(std::memory_order_seq_cst);
    sys_dcache_flush(alias, size);
    sys_icache_invalidate(address, size);
    std::atomic_thread_fence(std::memory_order_seq_cst);
}

extern "C" int sts2_jit_protect(void *address, size_t size, int prot, int discard) {
    size_t page = (size_t)getpagesize();
    uintptr_t alias = arena.writable((uintptr_t)address, size);
    if (!alias || (uintptr_t)address % page || size % page ||
        (prot != (PROT_READ | PROT_EXEC) && prot != (PROT_READ | PROT_WRITE | PROT_EXEC))) {
        fail("Unsupported JIT protection request; prepared RX/RW mappings are immutable.", ENOTSUP);
        return -1;
    }
    if (discard) {
        memset((void *)alias, 0, size);
        sts2_jit_flush(address, size);
    }
    // Mono's logical RWX request is serviced by two disjoint aliases. We never
    // apply RWX to either one, nor introduce new executable mappings here.
    return 0;
}
