#pragma once
#include <CoreFoundation/CoreFoundation.h>
#include <errno.h>
#include <dlfcn.h>
#include <mach/mach.h>
#include <stdint.h>
#include <sys/types.h>
#include <sys/sysctl.h>
#include <unistd.h>
#include "JitGatePolicy.h"

extern "C" int csops(pid_t, unsigned int, void *, size_t);

inline bool STS2HasDebuggedFlag() {
    uint32_t flags = 0;
    return csops(getpid(), 0, &flags, sizeof(flags)) == 0 && (flags & 0x10000000) != 0;
}

struct STS2DebuggerObservation {
    STS2DebuggerState state = STS2DebuggerState::Unknown;
    int queryResult = 0;
    int queryError = 0;
    size_t returnedBytes = 0;
    int processFlags = 0;
};

inline STS2DebuggerObservation STS2ObserveDebugger() {
    int mib[] = {CTL_KERN, KERN_PROC, KERN_PROC_PID, getpid()};
    struct kinfo_proc process = {};
    size_t length = sizeof(process);
    STS2DebuggerObservation observation;
    errno = 0;
    observation.queryResult = sysctl(mib, 4, &process, &length, nullptr, 0);
    observation.queryError = observation.queryResult == 0 ? 0 : errno;
    observation.returnedBytes = length;
    if (observation.queryResult != 0 || length != sizeof(process)) return observation;
    observation.processFlags = process.kp_proc.p_flag;
    observation.state = (observation.processFlags & P_TRACED) != 0
        ? STS2DebuggerState::Attached : STS2DebuggerState::Detached;
    return observation;
}

inline STS2DebuggerState STS2CurrentDebugger() {
    return STS2ObserveDebugger().state;
}

inline bool STS2HasGetTaskAllow() {
    // Match StikJIT's entitlement gate without embedding its self-debug helper.
    static void *security = dlopen("/System/Library/Frameworks/Security.framework/Security", RTLD_NOW | RTLD_LOCAL);
    if (!security) return false;
    auto create = reinterpret_cast<void *(*)(CFAllocatorRef)>(dlsym(security, "SecTaskCreateFromSelf"));
    auto copy = reinterpret_cast<CFTypeRef (*)(void *, CFStringRef, CFErrorRef *)>(
        dlsym(security, "SecTaskCopyValueForEntitlement"));
    if (!create || !copy) return false;
    void *task = create(kCFAllocatorDefault);
    if (!task) return false;
    CFTypeRef value = copy(task, CFSTR("get-task-allow"), nullptr);
    bool allowed = value && CFGetTypeID(value) == CFBooleanGetTypeID() && CFBooleanGetValue((CFBooleanRef)value);
    if (value) CFRelease(value);
    CFRelease(task);
    return allowed;
}

inline STS2JitPresence STS2TXMPresence() {
    // Same registry query as StikJIT's ProcessInfo+TXM.swift. Failure is unknown,
    // never evidence that the older, script-free path is safe.
    static void *iokit = dlopen("/System/Library/Frameworks/IOKit.framework/IOKit", RTLD_NOW | RTLD_LOCAL);
    if (!iokit) return STS2JitPresence::Unknown;
    auto entry = reinterpret_cast<mach_port_t (*)(mach_port_t, const char *)>(dlsym(iokit, "IORegistryEntryFromPath"));
    auto property = reinterpret_cast<CFTypeRef (*)(mach_port_t, CFStringRef, CFAllocatorRef, uint32_t)>(
        dlsym(iokit, "IORegistryEntryCreateCFProperty"));
    auto release = reinterpret_cast<kern_return_t (*)(mach_port_t)>(dlsym(iokit, "IOObjectRelease"));
    if (!entry || !property || !release) return STS2JitPresence::Unknown;
    mach_port_t memoryMap = entry(MACH_PORT_NULL, "IODeviceTree:/chosen/memory-map");
    if (!memoryMap) return STS2JitPresence::Unknown;
    CFTypeRef keys = property(memoryMap, CFSTR("IORegistryEntryPropertyKeys"), kCFAllocatorDefault, 0);
    release(memoryMap);
    if (!keys) return STS2JitPresence::Unknown;
    STS2JitPresence result = STS2JitPresence::Unknown;
    if (CFGetTypeID(keys) == CFArrayGetTypeID()) {
        CFArrayRef array = (CFArrayRef)keys;
        bool stringsOnly = true;
        for (CFIndex index = 0; index < CFArrayGetCount(array); ++index) {
            CFTypeRef key = CFArrayGetValueAtIndex(array, index);
            if (!key || CFGetTypeID(key) != CFStringGetTypeID()) { stringsOnly = false; break; }
        }
        if (stringsOnly)
            result = CFArrayContainsValue(array, CFRangeMake(0, CFArrayGetCount(array)), CFSTR("TXM"))
                ? STS2JitPresence::Present : STS2JitPresence::Absent;
    }
    CFRelease(keys);
    return result;
}
