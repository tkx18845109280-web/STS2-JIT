#import <UIKit/UIKit.h>
#import <objc/runtime.h>
#import <CoreImage/CoreImage.h>
#include <dispatch/dispatch.h>
#include <dlfcn.h>
#include <unistd.h>
#include "MonoJitMemory.h"
#include "JitStartupChecks.h"

static BOOL (*originalLaunch)(id, SEL, UIApplication *, NSDictionary *);
static NSMutableDictionary<NSString *, NSValue *> *lifecycleMethods;
static BOOL engineStarted;

// The framework is embedded by prepare_xcode.py, then also loaded by Godot.
// Resolve it here without changing the host's Godot/Mono link relationship.
static struct {
    void *handle;
    int (*prepare)(size_t, int);
    int (*arenaReady)();
    int (*verify)();
    const char *(*memoryError)();
    const char *(*startupError)();
    int (*installedGameStatus)();
    const char *(*installedGameError)();
} runtimeJit;

static NSString *LoadRuntimeJit() {
    if (runtimeJit.handle) return nil;
    NSString *path = [NSBundle.mainBundle.privateFrameworksPath stringByAppendingPathComponent:@"sts2.framework/sts2"];
    void *handle = dlopen(path.fileSystemRepresentation, RTLD_NOW | RTLD_GLOBAL);
    if (!handle) return @"The bundled JIT runtime could not be loaded. Rebuild and re-sign the complete app.";
    runtimeJit.prepare = reinterpret_cast<int (*)(size_t, int)>(dlsym(handle, "sts2_jit_prepare_arena"));
    runtimeJit.arenaReady = reinterpret_cast<int (*)()>(dlsym(handle, "sts2_jit_arena_ready"));
    runtimeJit.verify = reinterpret_cast<int (*)()>(dlsym(handle, "sts2_jit_verify_startup"));
    runtimeJit.memoryError = reinterpret_cast<const char *(*)()>(dlsym(handle, "sts2_jit_last_error"));
    runtimeJit.startupError = reinterpret_cast<const char *(*)()>(dlsym(handle, "sts2_jit_startup_error"));
    runtimeJit.installedGameStatus = reinterpret_cast<int (*)()>(dlsym(handle, "sts2_installed_game_status"));
    runtimeJit.installedGameError = reinterpret_cast<const char *(*)()>(dlsym(handle, "sts2_installed_game_error"));
    if (!runtimeJit.prepare || !runtimeJit.arenaReady || !runtimeJit.verify ||
            !runtimeJit.memoryError || !runtimeJit.startupError || !runtimeJit.installedGameStatus || !runtimeJit.installedGameError) {
        dlclose(handle);
        runtimeJit = {};
        return @"The bundled runtime does not implement this JIT startup protocol. Rebuild the complete app.";
    }
    runtimeJit.handle = handle; // Keep the arena and verification state alive.
    return nil;
}

#if defined(__aarch64__)
// StikJIT universal.js operation 0; only call while that script is attached.
__attribute__((noinline, optnone, naked)) static void DetachPreparedJit() {
    __asm__("mov x16, #0\n"
            "brk #0xf00d\n"
            "ret\n");
}
#endif

@interface STS2JitGate : NSObject
@property(nonatomic, strong) id service;
@property(nonatomic, strong) UIApplication *application;
@property(nonatomic, copy) NSDictionary *launchOptions;
@property(nonatomic, strong) UIWindow *window;
@property(nonatomic, strong) UILabel *notice;
@property(nonatomic, strong) UIButton *enableButton;
@property(nonatomic, strong) UIImageView *qr;
@property(nonatomic, strong) UIButton *retry;
@property(nonatomic) BOOL bootstrapStarted;
@property(nonatomic) BOOL justInstalled;
@property(nonatomic, strong) NSTimer *timer;
@property(nonatomic, copy) NSString *documents;
@property(nonatomic, copy) NSString *failure;
@property(nonatomic, copy) NSString *hint;
@property(nonatomic) STS2JitPresence txm;
@property(nonatomic) BOOL acquisitionRequested;
@property(nonatomic) BOOL preparing;
@property(nonatomic) BOOL jitReady;
@property(nonatomic) BOOL checkingInstallation;
@property(nonatomic) BOOL installationChecked;
@property(nonatomic) int installationStatus;
@property(nonatomic) UIBackgroundTaskIdentifier backgroundTask;
@property(nonatomic, strong) NSDate *requestTime;
- (void)start;
- (void)checkReadiness;
- (void)enableJit;
- (BOOL)contentReady;
- (void)beginBootstrap;
- (void)retryBootstrap;
- (void)launchGame;
- (void)checkInstalledGame;
- (void)prepareJitWithScript:(BOOL)requiresScript;
- (void)endBackgroundTime;
@end

static STS2JitGate *startupGate;

static BOOL LaunchWhenReady(id service, SEL selector, UIApplication *application, NSDictionary *options) {
    startupGate = [STS2JitGate new];
    startupGate.service = service;
    startupGate.application = application;
    startupGate.launchOptions = options;
    [startupGate start];
    return YES;
}

static void ForwardLifecycle(id service, SEL selector, UIApplication *application) {
    // Godot's lifecycle callbacks dereference its OS singleton before checking it.
    if (!engineStarted) {
        if (selector == @selector(applicationDidBecomeActive:)) [startupGate checkReadiness];
        return;
    }
    auto original = (void (*)(id, SEL, UIApplication *))lifecycleMethods[NSStringFromSelector(selector)].pointerValue;
    original(service, selector, application);
}

@implementation STS2JitGate
+ (void)load {
    // Main::setup loads the PCK during didFinishLaunching, before setupView runs.
    Class service = NSClassFromString(@"GDTAppDelegateService");
    Method launch = class_getInstanceMethod(service, @selector(application:didFinishLaunchingWithOptions:));
    if (!launch) abort();
    originalLaunch = (BOOL (*)(id, SEL, UIApplication *, NSDictionary *))method_setImplementation(launch, (IMP)LaunchWhenReady);
    lifecycleMethods = [NSMutableDictionary new];
    for (NSString *name in @[@"applicationDidBecomeActive:", @"applicationWillResignActive:",
             @"applicationDidEnterBackground:", @"applicationWillEnterForeground:",
             @"applicationDidReceiveMemoryWarning:", @"applicationWillTerminate:"]) {
        Method method = class_getInstanceMethod(service, NSSelectorFromString(name));
        if (!method) abort();
        lifecycleMethods[name] = [NSValue valueWithPointer:(const void *)method_setImplementation(method, (IMP)ForwardLifecycle)];
    }
}

- (void)start {
    self.backgroundTask = UIBackgroundTaskInvalid;
    self.txm = STS2JitPresence::Unknown;
    self.documents = NSSearchPathForDirectoriesInDomains(NSDocumentDirectory, NSUserDomainMask, YES).firstObject;
    UIViewController *controller = [UIViewController new];
    controller.view.backgroundColor = UIColor.systemBackgroundColor;
    UIScrollView *scroll = [UIScrollView new];
    scroll.translatesAutoresizingMaskIntoConstraints = NO;
    [controller.view addSubview:scroll];
    UILabel *title = [UILabel new];
    title.text = @"StS2 JIT";
    title.font = [UIFont preferredFontForTextStyle:UIFontTextStyleTitle1];
    title.textAlignment = NSTextAlignmentCenter;
    self.notice = [UILabel new];
    self.notice.textColor = UIColor.labelColor;
    self.notice.font = [UIFont preferredFontForTextStyle:UIFontTextStyleBody];
    self.notice.textAlignment = NSTextAlignmentCenter;
    self.notice.numberOfLines = 0;
    self.enableButton = [UIButton buttonWithType:UIButtonTypeSystem];
    [self.enableButton setTitle:@"Open StikDebug to enable JIT" forState:UIControlStateNormal];
    [self.enableButton addTarget:self action:@selector(enableJit) forControlEvents:UIControlEventTouchUpInside];
    self.enableButton.enabled = NO;
    self.qr = [UIImageView new];
    self.qr.translatesAutoresizingMaskIntoConstraints = NO;
    self.qr.contentMode = UIViewContentModeScaleAspectFit;
    self.qr.hidden = YES;
    self.retry = [UIButton buttonWithType:UIButtonTypeSystem];
    [self.retry setTitle:@"Retry Steam setup" forState:UIControlStateNormal];
    [self.retry addTarget:self action:@selector(retryBootstrap) forControlEvents:UIControlEventTouchUpInside];
    self.retry.hidden = YES;
    UILabel *help = [UILabel new];
    help.font = [UIFont preferredFontForTextStyle:UIFontTextStyleFootnote];
    help.textColor = UIColor.secondaryLabelColor;
    help.numberOfLines = 0;
    help.textAlignment = NSTextAlignmentCenter;
    help.text = @"Set up your pairing file in StikDebug and connect its supported tunnel before continuing. "
        @"LocalDevVPN supplies the tunnel; StikDebug performs JIT setup. "
        @"Keep Developer Mode enabled. JIT must be enabled again after this app process restarts.";
    if (getenv("LC_HOME_PATH")) help.text = [help.text stringByAppendingString:
        @" In StikDebug, enable ‘Use LiveContainer’s Bundle ID’ for this LiveContainer launch."];
    UIStackView *stack = [[UIStackView alloc] initWithArrangedSubviews:@[title, self.notice, self.qr, self.retry, self.enableButton, help]];
    stack.axis = UILayoutConstraintAxisVertical;
    stack.spacing = 18;
    stack.translatesAutoresizingMaskIntoConstraints = NO;
    [scroll addSubview:stack];
    UILayoutGuide *area = controller.view.safeAreaLayoutGuide;
    [NSLayoutConstraint activateConstraints:@[
        [scroll.topAnchor constraintEqualToAnchor:area.topAnchor],
        [scroll.bottomAnchor constraintEqualToAnchor:area.bottomAnchor],
        [scroll.leadingAnchor constraintEqualToAnchor:area.leadingAnchor],
        [scroll.trailingAnchor constraintEqualToAnchor:area.trailingAnchor],
        [stack.topAnchor constraintEqualToAnchor:scroll.contentLayoutGuide.topAnchor constant:24],
        [stack.bottomAnchor constraintEqualToAnchor:scroll.contentLayoutGuide.bottomAnchor constant:-24],
        [stack.leadingAnchor constraintEqualToAnchor:scroll.contentLayoutGuide.leadingAnchor constant:24],
        [stack.trailingAnchor constraintEqualToAnchor:scroll.contentLayoutGuide.trailingAnchor constant:-24],
        [stack.widthAnchor constraintEqualToAnchor:scroll.frameLayoutGuide.widthAnchor constant:-48],
        [self.qr.heightAnchor constraintEqualToConstant:220],
    ]];
    self.window = [[UIWindow alloc] initWithFrame:UIScreen.mainScreen.bounds];
    self.window.rootViewController = controller;
    [self.service setValue:self.window forKey:@"window"];
    [self.window makeKeyAndVisible];

    NSError *error = nil;
    NSFileManager *files = NSFileManager.defaultManager;
    NSString *mods = [self.documents stringByAppendingPathComponent:@"mods"];
    NSString *readme = [self.documents stringByAppendingPathComponent:@"SETUP.txt"];
    NSString *instructions = @"StS2 JIT\n\nEnable JIT, then approve Steam QR sign-in to download your owned game on this device.\n"
        @"Keep the app open while Steam downloads and prepares the game.\n"
        @"After installation, close the app fully, reopen it and enable JIT again.\n"
        @"Copy mod folders into mods. Keep their original filenames.\n"
        @"To restore saves, copy default and mod_configs here as well.\n\n"
        @"Install a correctly signed app with get-task-allow and enable Developer Mode.\n"
        @"Set up a pairing file in StikDebug and connect its supported tunnel.\n"
        @"LocalDevVPN only supplies a tunnel; it does not itself enable JIT.\n"
        @"Return here and tap Open StikDebug to enable JIT.\n"
        @"Keep StikDebug's bundled universal.js available; this app selects the required script.\n"
        @"JIT must be enabled again whenever the app process restarts.\n";
    if (![files createDirectoryAtPath:mods withIntermediateDirectories:YES attributes:nil error:&error] ||
        (![files fileExistsAtPath:readme] && ![instructions writeToFile:readme atomically:YES encoding:NSUTF8StringEncoding error:&error])) {
        self.failure = [@"Could not prepare the Files folder.\n" stringByAppendingString:error.localizedDescription];
    }
    __weak STS2JitGate *gate = self;
    self.timer = [NSTimer scheduledTimerWithTimeInterval:0.25 repeats:YES block:^(NSTimer *timer) {
        [gate checkReadiness];
    }];
    [self checkReadiness];
}

- (BOOL)contentReady {
    NSString *pack = [self.documents stringByAppendingPathComponent:@"StS2.pck"];
    NSFileManager *files = NSFileManager.defaultManager;
    NSDictionary *attributes = [files attributesOfItemAtPath:pack error:nil];
    unsigned long long expectedSize = [NSBundle.mainBundle.infoDictionary[@"STS2ContentSize"] unsignedLongLongValue];
    NSString *marker = [self.documents stringByAppendingPathComponent:@"StS2.ready.json"];
    if ([files fileExistsAtPath:marker]) {
        NSData *data = [NSData dataWithContentsOfFile:marker];
        NSDictionary *ready = data ? [NSJSONSerialization JSONObjectWithData:data options:0 error:nil] : nil;
        if (![ready isKindOfClass:NSDictionary.class]) return NO;
        id bytes = ready[@"PackBytes"], manifest = ready[@"Manifest"];
        if (![bytes respondsToSelector:@selector(unsignedLongLongValue)] ||
                ![manifest respondsToSelector:@selector(unsignedLongLongValue)] ||
                [bytes unsignedLongLongValue] == 0 || [manifest unsignedLongLongValue] == 0) return NO;
        NSString *managed = [self.documents stringByAppendingPathComponent:
            [NSString stringWithFormat:@"steam-game-installs/%llu/Managed/sts2.dll", [manifest unsignedLongLongValue]]];
        NSDictionary *game = [files attributesOfItemAtPath:managed error:nil];
        if (![[game fileType] isEqualToString:NSFileTypeRegular] || [game fileSize] == 0) return NO;
        expectedSize = [bytes unsignedLongLongValue];
    }
    return [[attributes fileType] isEqualToString:NSFileTypeRegular] && expectedSize > 0 && [attributes fileSize] == expectedSize;
}

- (void)retryBootstrap {
    if (!self.jitReady || self.justInstalled || self.failure) { [self checkReadiness]; return; }
    [self beginBootstrap];
}

- (void)endBackgroundTime {
    if (self.backgroundTask == UIBackgroundTaskInvalid) return;
    [self.application endBackgroundTask:self.backgroundTask];
    self.backgroundTask = UIBackgroundTaskInvalid;
}

- (void)enableJit {
    if (self.acquisitionRequested || self.preparing || self.jitReady || self.failure) return;
    self.hint = nil;
    if (!STS2HasGetTaskAllow()) { [self checkReadiness]; return; }
    self.txm = STS2TXMPresence();
    if (self.txm == STS2JitPresence::Unknown) { [self checkReadiness]; return; }
    if (STS2CurrentDebugger() != STS2DebuggerState::Detached) {
        self.hint = @"A debugger is already attached, or its status could not be read. "
            @"Disconnect that session before requesting JIT in StikDebug.";
        [self checkReadiness];
        return;
    }
    NSString *bundleID = NSBundle.mainBundle.bundleIdentifier;
    if (!bundleID.length) { self.failure = @"This app has no bundle identifier. Rebuild and re-sign it."; [self checkReadiness]; return; }
    NSURLComponents *request = [NSURLComponents new];
    request.scheme = @"stikdebug";
    request.host = @"enable-jit";
    NSMutableArray<NSURLQueryItem *> *items = [NSMutableArray arrayWithArray:@[
        [NSURLQueryItem queryItemWithName:@"bundle-id" value:bundleID],
        [NSURLQueryItem queryItemWithName:@"pid" value:[NSString stringWithFormat:@"%d", getpid()]],
    ]];
    if (self.txm == STS2JitPresence::Present)
        [items addObject:[NSURLQueryItem queryItemWithName:@"script-name" value:@"universal.js"]];
    request.queryItems = items;
    NSURL *url = request.URL;
    if (!url || ![self.application canOpenURL:url]) {
        self.hint = @"StikDebug is not available. Install and configure StikDebug with its universal.js script, then try again.";
        [self checkReadiness];
        return;
    }
    NSString *runtimeError = LoadRuntimeJit();
    if (runtimeError) { self.failure = runtimeError; [self checkReadiness]; return; }
    __weak STS2JitGate *gate = self;
    self.backgroundTask = [self.application beginBackgroundTaskWithName:@"Prepare StS2 JIT" expirationHandler:^{
        STS2JitGate *strongGate = gate;
        if (!strongGate) return;
        strongGate.failure = @"JIT setup exceeded the time iOS allowed this app to run in the background. "
            @"Finish or cancel the StikDebug session, then restart this app and try again.";
        [strongGate endBackgroundTime];
        [strongGate checkReadiness];
    }];
    if (self.backgroundTask == UIBackgroundTaskInvalid) {
        self.hint = @"iOS did not grant background time for JIT setup. Keep this app open and try again.";
        [self checkReadiness];
        return;
    }
    self.acquisitionRequested = YES;
    self.requestTime = [NSDate date];
    self.enableButton.enabled = NO;
    self.notice.text = @"Waiting for StikDebug. Confirm its request and keep the tunnel connected.";
    [self.application openURL:url options:@{} completionHandler:^(BOOL accepted) {
        dispatch_async(dispatch_get_main_queue(), ^{
            STS2JitGate *strongGate = gate;
            if (strongGate && !accepted) {
                strongGate.acquisitionRequested = NO;
                [strongGate endBackgroundTime];
                strongGate.hint = @"iOS could not open StikDebug. Check its installation and try again.";
                [strongGate checkReadiness];
            }
            // Accepted means only that iOS opened the URL, never that JIT is ready.
        });
    }];
}

- (void)prepareJitWithScript:(BOOL)requiresScript {
    self.preparing = YES;
    self.notice.text = @"Preparing executable memory. Keep StikDebug and the tunnel available.";
    // A BRK waits for the external script. Do not block the UI/main run loop;
    // the finite background task keeps this process runnable during the handoff.
    static dispatch_queue_t preparationQueue = dispatch_queue_create("dev.sts2.jit.preparation", DISPATCH_QUEUE_SERIAL);
    dispatch_async(preparationQueue, ^{
        NSString *failure = nil;
        bool prepared = runtimeJit.prepare(STS2_JIT_DEFAULT_ARENA_BYTES, requiresScript ? 1 : 0) && runtimeJit.arenaReady();
        bool detached = false;
        bool verified = false;
        if (!prepared) failure = [NSString stringWithUTF8String:runtimeJit.memoryError()] ?: @"Executable memory preparation failed.";
        if (requiresScript) {
            if (!STS2HasDebuggedFlag() || STS2CurrentDebugger() != STS2DebuggerState::Attached) {
                if (!failure) failure = @"The debugger detached before the memory preparation protocol completed.";
            } else {
#if defined(__aarch64__)
                // Also finish the external session after a failed preparation;
                // its error still prevents the game from starting.
                DetachPreparedJit();
                detached = STS2CurrentDebugger() == STS2DebuggerState::Detached;
#else
                failure = @"This JIT setup requires an arm64 iOS device.";
#endif
            }
        } else detached = STS2CurrentDebugger() == STS2DebuggerState::Detached;
        if (!failure) {
            // Operation 0 must have returned and the current attachment must be
            // gone. A sticky CS_DEBUGGED flag alone is not a ready signal.
            if (!detached)
                failure = @"The debugger did not verifiably detach after preparing memory.";
            else {
                verified = runtimeJit.verify() != 0;
                if (!verified) failure = [NSString stringWithUTF8String:runtimeJit.startupError()] ?: @"The native JIT memory test failed.";
            }
        }
        bool ready = STS2StartupProofIsComplete(prepared, detached, verified, STS2CurrentDebugger());
        if (!ready && !failure) failure = @"JIT readiness could not be verified. The game will remain stopped.";
        dispatch_async(dispatch_get_main_queue(), ^{
            self.preparing = NO;
            if (!self.failure) {
                self.failure = failure;
                self.jitReady = ready;
            }
            [self endBackgroundTime];
            [self checkReadiness];
        });
    });
}

- (void)launchGame {
    [self.timer invalidate];
    self.timer = nil;
    self.notice.text = @"StS2 JIT\n\nStarting game...";
    BOOL launched = originalLaunch(self.service, @selector(application:didFinishLaunchingWithOptions:),
        self.application, self.launchOptions);
    if (!launched) {
        self.notice.text = @"The Godot game failed to initialize. Check game compatibility and your JIT permission.";
        return;
    }
    // iOS 27 requires a scene-bound window, while Godot 4.5.1 still creates
    // its own window in didFinishLaunching. Move *that same engine window* to
    // the scene the first-launch UIKit gate owned. Do not swap rendering views.
    UIWindow *gameWindow = [self.service valueForKey:@"window"];
    UIWindowScene *scene = self.window.windowScene;
    if (scene && gameWindow && gameWindow != self.window) {
        gameWindow.windowScene = scene;
        gameWindow.frame = scene.coordinateSpace.bounds;
        id<UIWindowSceneDelegate> sceneDelegate = scene.delegate;
        if ([sceneDelegate respondsToSelector:@selector(setWindow:)])
            [sceneDelegate setWindow:gameWindow];
    }
    if (gameWindow) [gameWindow makeKeyAndVisible];
    engineStarted = YES;
    // The initial active notification was deliberately withheld while waiting.
    ForwardLifecycle(self.service, @selector(applicationDidBecomeActive:), self.application);
    self.window.hidden = YES;
    startupGate = nil;
}

- (void)checkInstalledGame {
    self.checkingInstallation = YES;
    self.notice.text = @"Checking installed game files...";
    // Stream hashes of the installed DLLs once per process; never hash the
    // multi-gigabyte game PCK on this timer or block UIKit while checking DLLs.
    dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^{
        int status = runtimeJit.installedGameStatus();
        NSString *error = status < 0 ? [NSString stringWithUTF8String:runtimeJit.installedGameError()] : nil;
        dispatch_async(dispatch_get_main_queue(), ^{
            self.checkingInstallation = NO;
            self.installationChecked = YES;
            self.installationStatus = status;
            if (status < 0) self.failure = error ?: @"The installed game failed its integrity check.";
            [self checkReadiness];
        });
    });
}

- (void)checkReadiness {
    self.enableButton.enabled = NO;
    self.enableButton.hidden = self.jitReady;
    if (self.failure) {
        self.notice.text = [self.failure stringByAppendingString:@"\n\nThe game has not started. Restart after correcting the problem."];
        return;
    }
    if (self.preparing || self.checkingInstallation) return;
    BOOL contentReady = [self contentReady];
    STS2StartupAction action = STS2NextStartupAction(self.jitReady, contentReady,
        self.bootstrapStarted, self.justInstalled,
        self.application.applicationState == UIApplicationStateActive);
    if (action == STS2StartupAction::BeginSteamSetup || action == STS2StartupAction::StartGame) {
        if (!self.installationChecked) { [self checkInstalledGame]; return; }
        if (self.installationStatus == 1 && !contentReady) {
            self.failure = @"The installed game changed after validation. Restart the app before continuing.";
            [self checkReadiness];
            return;
        }
    }
    switch (action) {
        case STS2StartupAction::RequireRestart:
        case STS2StartupAction::AwaitSteamSetup:
            // SteamSetupGate owns progress, QR, retry and restart text. In
            // particular, publishing the marker cannot boot newly downloaded
            // assemblies in the already initialized installer process.
            return;
        case STS2StartupAction::AwaitForeground:
            self.notice.text = contentReady
                ? @"JIT memory is verified. Return to this app to start the game."
                : @"JIT memory is verified. Return to this app to sign in to Steam and install your game.";
            return;
        case STS2StartupAction::BeginSteamSetup:
            [self beginBootstrap];
            return;
        case STS2StartupAction::StartGame:
            [self launchGame];
            return;
        case STS2StartupAction::AwaitJit:
            break;
    }
    if (!self.acquisitionRequested) self.txm = STS2TXMPresence();
    STS2JitPreparation plan = STS2PlanJitPreparation(STS2HasGetTaskAllow(), self.txm,
        self.acquisitionRequested, STS2HasDebuggedFlag(), STS2CurrentDebugger());
    switch (plan) {
        case STS2JitPreparation::BlockEntitlement:
            self.notice.text = @"This installation is missing a verifiable get-task-allow entitlement. "
                @"Re-sign and install the app with that debug entitlement enabled, then reopen it. JIT setup cannot start with this signature.";
            return;
        case STS2JitPreparation::BlockUnknownHardware:
            self.notice.text = @"The required JIT method could not be determined on this device. "
                @"The app will wait rather than run an unverified memory setup. Reopen it after checking the installation.";
            return;
        case STS2JitPreparation::AwaitRequest:
            self.notice.text = self.hint ?: (contentReady
                ? @"Game content is ready. Open StikDebug below to enable JIT and start the game."
                : @"No game is installed yet. Enable JIT with StikDebug below, then approve Steam sign-in to download and prepare your owned game on this device.");
            self.enableButton.enabled = YES;
            return;
        case STS2JitPreparation::AwaitDebugger:
        case STS2JitPreparation::AwaitDetach:
            if (self.requestTime && -self.requestTime.timeIntervalSinceNow > 60) {
                self.failure = @"StikDebug did not finish JIT setup. Check its pairing file and tunnel, and confirm its request.";
                [self endBackgroundTime];
                [self checkReadiness];
                return;
            }
            self.notice.text = plan == STS2JitPreparation::AwaitDetach
                ? @"Waiting for StikDebug to detach before testing executable memory."
                : @"Waiting for the StikDebug session requested by this app. Confirm its request and keep the tunnel connected.";
            return;
        case STS2JitPreparation::PrepareWithScript:
            [self prepareJitWithScript:YES];
            return;
        case STS2JitPreparation::PrepareWithoutScript:
            // A legacy Mac launch helper may already have enabled and detached
            // JIT without opening StikDebug. This path is only for proven TXM
            // absence, and the runtime still performs its native memory proof.
            if (NSString *error = LoadRuntimeJit()) {
                self.failure = error;
                [self checkReadiness];
                return;
            }
            [self prepareJitWithScript:NO];
            return;
    }
}
@end
