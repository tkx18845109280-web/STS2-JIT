#import <Foundation/Foundation.h>
#include <CommonCrypto/CommonDigest.h>
#include <atomic>
#include <dlfcn.h>
#include <fcntl.h>
#include <mutex>
#include <mono/jit/jit.h>
#include <mono/utils/mono-logger.h>
#include <mach/mach.h>
#include <errno.h>
#include <unistd.h>
#include <sys/stat.h>
#include "MonoJitMemory.h"
#include "JitStartupChecks.h"

extern "C" int coreclr_initialize(const char *, const char *, int, const char **, const char **, void **, unsigned int *);
extern "C" int coreclr_create_delegate(void *, unsigned int, const char *, const char *, const char *, void **);

static bool initialized;
static bool installerRuntime;
static void *runtime;
static unsigned int domain;
static std::atomic<bool> startupVerified{false};
static const char *startupError = "Executable memory has not been verified.";
static std::once_flag installationCheck;
static int installationStatus;
static const char *installationError = "";
static NSString *verifiedManagedDirectory;

static int InvalidInstallation(const char *reason) {
    installationError = reason;
    return -1;
}

static bool PositiveJsonInteger(id value, uint64_t *result) {
    if (![value isKindOfClass:NSNumber.class] || CFGetTypeID((__bridge CFTypeRef)value) == CFBooleanGetTypeID()) return false;
    NSData *utf8 = [[value stringValue] dataUsingEncoding:NSUTF8StringEncoding];
    return STS2PositiveDecimal((const char *)utf8.bytes, utf8.length, result);
}

static bool ValidHash(id value) {
    if (![value isKindOfClass:NSString.class]) return false;
    NSData *utf8 = [value dataUsingEncoding:NSUTF8StringEncoding];
    return STS2ValidSha256((const char *)utf8.bytes, utf8.length);
}

static NSString *HashInstalledFile(NSString *path) {
    int file = open(path.fileSystemRepresentation, O_RDONLY | O_CLOEXEC | O_NOFOLLOW);
    if (file < 0) return nil;
    struct stat before = {}, after = {};
    bool ok = fstat(file, &before) == 0 && S_ISREG(before.st_mode) && before.st_size > 0;
    CC_SHA256_CTX context;
    CC_SHA256_Init(&context);
    unsigned char buffer[64 * 1024];
    while (ok) {
        ssize_t bytes = read(file, buffer, sizeof(buffer));
        if (bytes < 0 && errno == EINTR) continue;
        if (bytes < 0) { ok = false; break; }
        if (bytes == 0) break;
        CC_SHA256_Update(&context, buffer, (CC_LONG)bytes);
    }
    ok = ok && fstat(file, &after) == 0 && before.st_size == after.st_size &&
        before.st_mtimespec.tv_sec == after.st_mtimespec.tv_sec && before.st_mtimespec.tv_nsec == after.st_mtimespec.tv_nsec;
    close(file);
    if (!ok) return nil;
    unsigned char digest[CC_SHA256_DIGEST_LENGTH];
    CC_SHA256_Final(digest, &context);
    NSMutableString *hex = [NSMutableString stringWithCapacity:CC_SHA256_DIGEST_LENGTH * 2];
    for (unsigned char byte : digest) [hex appendFormat:@"%02x", (unsigned int)byte];
    return hex;
}

static int InspectInstalledGame() {
    NSFileManager *files = NSFileManager.defaultManager;
    NSString *documents = NSSearchPathForDirectoriesInDomains(NSDocumentDirectory, NSUserDomainMask, YES).firstObject;
    NSString *marker = [documents stringByAppendingPathComponent:@"StS2.ready.json"];
    if (![files fileExistsAtPath:marker]) return 0; // First-run Steam setup or the separate Mac-prepared path.
    NSDictionary *markerInfo = [files attributesOfItemAtPath:marker error:nil];
    if (![[markerInfo fileType] isEqualToString:NSFileTypeRegular] || [markerInfo fileSize] > 1024 * 1024)
        return InvalidInstallation("The installed game marker is invalid. Back up saves and reinstall the game content.");
    NSData *data = [NSData dataWithContentsOfFile:marker];
    NSDictionary *metadata = data ? [NSJSONSerialization JSONObjectWithData:data options:0 error:nil] : nil;
    if (![metadata isKindOfClass:NSDictionary.class])
        return InvalidInstallation("The installed game marker is unreadable. Back up saves and reinstall the game content.");
    uint64_t manifest = 0, packBytes = 0;
    NSDictionary *hashes = metadata[@"ManagedSha256"];
    if (!PositiveJsonInteger(metadata[@"Manifest"], &manifest) || !PositiveJsonInteger(metadata[@"PackBytes"], &packBytes) ||
            !ValidHash(metadata[@"AssemblySha256"]) || !ValidHash(metadata[@"ReleaseInfoSha256"]) ||
            ![hashes isKindOfClass:NSDictionary.class] || hashes.count == 0 || hashes.count > 4096 ||
            !ValidHash(hashes[@"sts2.dll"]) || !ValidHash(hashes[@"0Harmony.dll"]) ||
            [hashes[@"sts2.dll"] caseInsensitiveCompare:metadata[@"AssemblySha256"]] != NSOrderedSame)
        return InvalidInstallation("The game installation metadata is incomplete or from an older launcher. Back up saves and reinstall the game content.");
    NSString *install = [documents stringByAppendingPathComponent:
        [NSString stringWithFormat:@"steam-game-installs/%llu", (unsigned long long)manifest]];
    NSString *managed = [install stringByAppendingPathComponent:@"Managed"];
    NSDictionary *packInfo = [files attributesOfItemAtPath:[documents stringByAppendingPathComponent:@"StS2.pck"] error:nil];
    if (![[packInfo fileType] isEqualToString:NSFileTypeRegular] || [packInfo fileSize] != packBytes)
        return InvalidInstallation("The installed game pack does not match its completion marker.");
    NSDictionary *directoryInfo = [files attributesOfItemAtPath:managed error:nil];
    if (![[directoryInfo fileType] isEqualToString:NSFileTypeDirectory])
        return InvalidInstallation("The installed managed assembly directory is missing or invalid.");
    NSMutableSet<NSString *> *expected = [NSMutableSet set];
    NSMutableSet<NSString *> *caseFolded = [NSMutableSet set];
    for (id name in hashes) {
        if (![name isKindOfClass:NSString.class] || !ValidHash(hashes[name]))
            return InvalidInstallation("The managed assembly integrity manifest is invalid.");
        NSData *utf8 = [name dataUsingEncoding:NSUTF8StringEncoding];
        if (!STS2ValidManagedName((const char *)utf8.bytes, utf8.length) || [caseFolded containsObject:[name lowercaseString]])
            return InvalidInstallation("The managed assembly manifest contains an invalid or duplicate filename.");
        [expected addObject:name];
        [caseFolded addObject:[name lowercaseString]];
    }
    NSArray<NSString *> *entries = [files contentsOfDirectoryAtPath:managed error:nil];
    if (!entries) return InvalidInstallation("The managed assembly directory could not be read.");
    NSMutableSet<NSString *> *actual = [NSMutableSet set];
    for (NSString *name in entries) {
        if ([name.pathExtension.lowercaseString isEqualToString:@"dll"]) [actual addObject:name];
    }
    if (![actual isEqualToSet:expected])
        return InvalidInstallation("Installed managed assemblies differ from the verified installation manifest.");
    for (NSString *name in expected) {
        NSString *digest = HashInstalledFile([managed stringByAppendingPathComponent:name]);
        if (!digest || [digest caseInsensitiveCompare:hashes[name]] != NSOrderedSame)
            return InvalidInstallation("An installed managed assembly failed its SHA-256 integrity check. Back up saves and reinstall the game content.");
    }
    NSString *releaseInfo = [install stringByAppendingPathComponent:@"release_info.json"];
    NSDictionary *releaseAttributes = [files attributesOfItemAtPath:releaseInfo error:nil];
    if ([releaseAttributes fileSize] == 0 || [releaseAttributes fileSize] > 64 * 1024)
        return InvalidInstallation("The installed release information is missing or invalid.");
    NSString *releaseHash = HashInstalledFile(releaseInfo);
    NSData *releaseData = [NSData dataWithContentsOfFile:releaseInfo];
    id releaseJson = releaseData ? [NSJSONSerialization JSONObjectWithData:releaseData options:0 error:nil] : nil;
    if (!releaseHash || [releaseHash caseInsensitiveCompare:metadata[@"ReleaseInfoSha256"]] != NSOrderedSame ||
            ![releaseJson isKindOfClass:NSDictionary.class] || [releaseJson count] == 0)
        return InvalidInstallation("The installed release information failed its integrity or format check.");
    if (![data isEqualToData:[NSData dataWithContentsOfFile:marker]])
        return InvalidInstallation("The game installation changed during validation. Restart the app and try again.");
    verifiedManagedDirectory = managed;
    return 1;
}

extern "C" __attribute__((visibility("default"))) int sts2_installed_game_status() {
    // Cached for this process: the Steam installer publishes a new marker only
    // after Mono has started, and explicitly requires a fresh process to use it.
    std::call_once(installationCheck, [] { @autoreleasepool { installationStatus = InspectInstalledGame(); } });
    return installationStatus;
}

extern "C" __attribute__((visibility("default"))) const char *sts2_installed_game_error() {
    return installationError;
}

extern "C" __attribute__((visibility("default"))) void sts2_jit_log(const char *message) {
    fprintf(stderr, "%s\n", message);
}

extern "C" __attribute__((visibility("default"))) int sts2_jit_patch(
        void *target, const void *source, int size, void *backup, int backupSize) {
    if (!target || !source || size <= 0) return EINVAL;
    void *alias = sts2_jit_writable(target, size);
    if (alias && alias != target) {
        if (backup && backupSize >= size) memcpy(backup, target, size);
        memcpy(alias, source, size);
        sts2_jit_flush(target, size);
        return 0;
    }
    // Native executable detours need a separate backend; never revoke execute
    // permission from pages that another thread may currently be running.
    return ENOTSUP;
}

static bool HasMemoryProtection(void *memory, size_t size, vm_prot_t required, vm_prot_t forbidden) {
    vm_address_t address = (vm_address_t)memory;
    vm_size_t regionSize = 0;
    vm_region_basic_info_data_64_t info = {};
    mach_msg_type_number_t count = VM_REGION_BASIC_INFO_COUNT_64;
    mach_port_t object = MACH_PORT_NULL;
    kern_return_t queried = vm_region_64(mach_task_self(), &address, &regionSize, VM_REGION_BASIC_INFO_64, (vm_region_info_t)&info, &count, &object);
    if (object != MACH_PORT_NULL) mach_port_deallocate(mach_task_self(), object);
    return queried == KERN_SUCCESS && address <= (vm_address_t)memory &&
        (vm_address_t)memory - address <= regionSize && size <= regionSize - ((vm_address_t)memory - address) &&
        (info.protection & required) == required && (info.protection & forbidden) == 0;
}

extern "C" __attribute__((visibility("default"))) const char *sts2_jit_startup_error() {
    return startupError;
}

extern "C" __attribute__((visibility("default"))) int sts2_jit_verify_startup() {
    // The gate has already prepared the entire arena and completed universal
    // operation 0. Never create or mprotect a new executable mapping here.
    if (!STS2HasGetTaskAllow() || !STS2HasDebuggedFlag()) {
        startupError = "The process is missing its debug entitlement or JIT permission.";
        return 0;
    }
    if (STS2CurrentDebugger() != STS2DebuggerState::Detached) {
        startupError = "The debugger has not verifiably detached.";
        return 0;
    }
    if (!sts2_jit_arena_ready()) {
        startupError = "The executable arena has not been prepared.";
        return 0;
    }
    if (startupVerified.load(std::memory_order_acquire)) return 1;
#if defined(__aarch64__)
    const size_t size = (size_t)getpagesize();
    void *memory = sts2_jit_alloc(size);
    if (!memory) {
        startupError = sts2_jit_last_error();
        return 0;
    }
    void *alias = sts2_jit_writable(memory, size);
    bool ok = alias && alias != memory &&
        HasMemoryProtection(memory, size, VM_PROT_READ | VM_PROT_EXECUTE, VM_PROT_WRITE) &&
        HasMemoryProtection(alias, size, VM_PROT_READ | VM_PROT_WRITE, VM_PROT_EXECUTE);
    if (ok) {
        const uint32_t code[] = {0x52800540, 0xd65f03c0}; // mov w0, #42; ret
        memcpy(alias, code, sizeof(code));
        sts2_jit_flush(memory, sizeof(code));
        ok = ((int (*)())memory)() == 42;
        if (ok) {
            *(uint32_t *)alias = 0x52800560; // mov w0, #43
            sts2_jit_flush(memory, sizeof(code));
            ok = ((int (*)())memory)() == 43;
        }
    }
    if (sts2_jit_free(memory, size) != 0) ok = false;
    if (!ok) {
        startupError = "The prepared executable memory or writable alias failed its native test.";
        return 0;
    }
    startupError = "";
    startupVerified.store(true, std::memory_order_release);
    fprintf(stderr, "[JIT] Prepared arena executed 42, then 43 through its writable alias after detach.\n");
    return 1;
#else
    startupError = "The JIT startup probe requires an arm64 iOS device.";
    return 0;
#endif
}

static bool InitializeRuntime() {
    if (initialized) return true;
    if (!startupVerified.load(std::memory_order_acquire) || !sts2_jit_verify_startup()) {
        fprintf(stderr, "[JIT] Startup gate has not verified current executable-memory readiness: %s\n", startupError);
        return false;
    }
    fprintf(stderr, "[JIT] Starting Mono with verified prepared executable memory.\n");
    mono_trace_set_log_handler([](const char *domain, const char *level, const char *message, mono_bool fatal, void *) {
        fprintf(stderr, "[Mono/%s] %s: %s\n", level ?: "", domain ?: "", message ?: "");
        if (fatal) abort();
    }, nullptr);
    NSString *managed = [NSBundle.mainBundle.resourcePath stringByAppendingPathComponent:@"Managed"];
    NSString *frameworks = NSBundle.mainBundle.privateFrameworksPath;
    NSMutableArray<NSString *> *assemblies = [NSMutableArray array];
    for (NSString *file in [NSFileManager.defaultManager contentsOfDirectoryAtPath:managed error:nil]) {
        if ([file.pathExtension.lowercaseString isEqualToString:@"dll"])
            [assemblies addObject:[managed stringByAppendingPathComponent:file]];
    }
    // The app can start without a game installed. On a later launch, use the
    // verified manifest-scoped managed DLLs from Documents instead of bundling
    // any proprietary game assembly in the IPA. Keep the host's iOS BCL first.
    int installedStatus = sts2_installed_game_status();
    if (installedStatus < 0) {
        fprintf(stderr, "[Installation] %s\n", sts2_installed_game_error());
        return false;
    }
    NSString *installed = installedStatus == 1 ? verifiedManagedDirectory : nil;
    NSMutableSet<NSString *> *known = [NSMutableSet set];
    for (NSString *path in assemblies) [known addObject:path.lastPathComponent];
    if (installed) {
        for (NSString *file in [NSFileManager.defaultManager contentsOfDirectoryAtPath:installed error:nil]) {
            if (![file.pathExtension.lowercaseString isEqualToString:@"dll"]) continue;
            BOOL gameOrHarmony = [file isEqualToString:@"sts2.dll"] || [file isEqualToString:@"0Harmony.dll"];
            if ([known containsObject:file] && !gameOrHarmony) continue;
            if (gameOrHarmony) {
                NSIndexSet *duplicates = [assemblies indexesOfObjectsPassingTest:
                    ^BOOL(NSString *path, NSUInteger index, BOOL *stop) {
                        return [path.lastPathComponent isEqualToString:file];
                    }];
                [assemblies removeObjectsAtIndexes:duplicates];
            }
            [assemblies addObject:[installed stringByAppendingPathComponent:file]];
        }
    }
    NSString *tpa = [assemblies componentsJoinedByString:@":"];
    NSString *appPaths = installed ? [managed stringByAppendingFormat:@":%@", installed] : managed;
    setenv("MONO_THREADS_SUSPEND", "preemptive", 1);
    const char *keys[] = {"TRUSTED_PLATFORM_ASSEMBLIES", "APP_PATHS", "APP_CONTEXT_BASE_DIRECTORY",
        "NATIVE_DLL_SEARCH_DIRECTORIES", "System.Globalization.Invariant", "System.Diagnostics.Tracing.EventSource.IsSupported"};
    const char *values[] = {tpa.UTF8String, appPaths.UTF8String, managed.UTF8String,
        frameworks.UTF8String, "false", "false"};
    int result = coreclr_initialize(nullptr, "StS2Jit", 6, keys, values, &runtime, &domain);
    if (result != 0) {
        fprintf(stderr, "[JIT] Runtime initialization failed: %x\n", result);
        return false;
    }
    initialized = true;
    return true;
}

// Invoked by the native UIKit first-launch screen, before Godot has loaded.
// The standalone SteamKit2 bootstrap must be present in bundle/Managed; it
// downloads, verifies and prepares game assets without needing sts2.dll.
extern "C" __attribute__((visibility("default"))) int sts2_bootstrap_start() {
    installerRuntime = true;
    if (!InitializeRuntime()) return -1;
    int (*begin)() = nullptr;
    int result = coreclr_create_delegate(runtime, domain, "STS2SteamBootstrap",
        "STS2SteamBootstrap.Entry", "Begin", (void **)&begin);
    if (result != 0 || !begin) {
        fprintf(stderr, "[Bootstrap] Could not start standalone SteamKit2 installer: %x\n", result);
        return result ?: -2;
    }
    return begin();
}

extern "C" __attribute__((visibility("default"))) bool godotsharp_game_main_init(
        void *godot, void *callbacks, void *interop, int size) {
    if (installerRuntime) {
        fprintf(stderr, "[JIT] Restart the process after Steam installation before loading game assemblies.\n");
        return false;
    }
    NSString *logPath = [NSSearchPathForDirectoriesInDomains(NSDocumentDirectory, NSUserDomainMask, YES).firstObject stringByAppendingPathComponent:@"jit-game.log"];
    freopen(logPath.fileSystemRepresentation, "w", stdout);
    dup2(fileno(stdout), fileno(stderr));
    setbuf(stdout, nullptr);
    setbuf(stderr, nullptr);
    if (!InitializeRuntime()) return false;
    bool (*entry)(void *, void *, void *, int) = nullptr;
    int result = coreclr_create_delegate(runtime, domain, "sts2", "GodotPlugins.Game.Main", "InitializeFromGameProject", (void **)&entry);
    if (result != 0 || !entry || !entry(godot ?: dlopen(nullptr, RTLD_NOW), callbacks, interop, size)) return false;
    int (*start)() = nullptr;
    result = coreclr_create_delegate(runtime, domain, "STS2Jit", "STS2Jit.Entry", "Start", (void **)&start);
    return result == 0 && start && start() == 0;
}
