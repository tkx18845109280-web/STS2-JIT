#pragma once
#include <stddef.h>

#define STS2_JIT_DEFAULT_ARENA_BYTES ((size_t)256 * 1024 * 1024)

#if defined(__GNUC__)
#define STS2_JIT_API __attribute__((visibility("default")))
#else
#define STS2_JIT_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

/* Call once before Mono starts. With requires_script != 0, the universal JIT
 * debugger script must currently be attached. It prepares the entire RX arena
 * before any allocations, so no subsequent allocation needs a debugger.
 * Returns 1 on success, 0 on failure (also sets errno and last_error).
 * The caller owns the detach protocol and the execution probe. */
STS2_JIT_API int sts2_jit_prepare_arena(size_t bytes, int requires_script);
/* This means allocator PREPARED, not "safe to launch": detach and the execution
 * probe must still succeed. The startup gate owns that stronger state. */
STS2_JIT_API int sts2_jit_arena_ready(void);
STS2_JIT_API const char *sts2_jit_last_error(void);

/* Allocate/free page-rounded executable ranges without remapping or decommitting
 * prepared pages. Free accepts page-aligned subranges, as mono_valloc_aligned
 * trims its leading/trailing padding. Exhaustion fails; it never maps new RX. */
STS2_JIT_API void *sts2_jit_alloc(size_t size);
STS2_JIT_API void *sts2_jit_alloc_at(void *preferred, size_t size, int fixed);
STS2_JIT_API int sts2_jit_free(void *address, size_t size);

/* True if the range intersects either arena alias, including freed pages. Used
 * before OS free/protect calls so even an invalid range cannot unmap the arena. */
STS2_JIT_API int sts2_jit_managed_range(const void *address, size_t size);
/* Preserve physical RX/RW protections. Only logical RX/RWX code protection is
 * supported; writes still MUST go through sts2_jit_writable. prot uses POSIX
 * PROT_* values. Discard zeroes through RW without destroying prepared pages. */
STS2_JIT_API int sts2_jit_protect(void *address, size_t size, int prot, int discard);

/* Mono keeps execution addresses; emitters translate only write destinations.
 * Ordinary temporary data buffers pass through unchanged. An invalid arena
 * write (freed pages or a crossing range) fails closed instead of writing RX. */
STS2_JIT_API void *sts2_jit_writable(void *address, size_t size);
STS2_JIT_API void sts2_jit_flush(void *address, size_t size);

#ifdef __cplusplus
}
#endif
