# JIT activation and runtime

Mono JIT is the launcher's managed runtime. It runs the original game assembly
and managed mods on iOS ARM64, with Harmony applying mobile hooks at startup.
JIT activation is required whenever the app process restarts. Complete the
[build and install guide](building.md) first; see [mods](mods.md) for installation
and tested compatibility.

## Enable JIT

For the experimental iOS 26 target, configure StikDebug pairing and enable
LocalDevVPN, then use **Open StikDebug to enable JIT** on the setup screen.
The app selects the fixed `universal.js` protocol when TXM is detected, prepares
the executable arena, waits for debugger detachment and proves execution through
its RX/RW mappings. The [target guide](iphone17promax-ios26.md) states the native
build and device-validation limits.

The game-free build acquires JIT **before** checking whether it should start the
Steam downloader or the installed game. A missing game is expected on first
launch; it must not prevent the managed Steam bootstrap from starting. After a
successful download, fully close and reopen the app and enable JIT again. The
restart separates the bootstrap runtime from the game runtime. The game starts
only after the installed-content checks and the native JIT proof succeed.

With `min_ios_version` set to 26.0 or later, `build.py launch` opens this setup UI
without starting suspended or attaching LLDB. It does not enable JIT itself.
The older Mac launch helper starts suspended and attaches/detaches LLDB; that
legacy acquisition path is accepted only when the gate positively establishes
TXM is absent. It cannot replace the universal preparation protocol on TXM devices.

The separate Mac-prepared build still accepts its matching prepared
`Documents/StS2.pck`. Its older size check is not a cryptographic integrity check.
Installing or signing an app through a sideloading tool alone does not grant
JIT permission. The host must have a debug-eligible signature.

JIT must be enabled again after a force quit, crash, OS termination or device
restart. The runtime additionally executes a small native-code probe before
initialization to verify that executable memory actually works.

## Runtime design and limits

`ios/jit/RuntimeHost.mm` exposes Godot's existing managed entry ABI and initializes
Mono using the iOS BCL. `STS2Jit` applies the mobile hook manifest through
Harmony and redirects the stock mod scan to Documents. Godot singleton access
waits until the engine has initialized its managed/native bridge.

`MonoJitMemory.mm` creates separate executable (RX) and writable (RW) mappings of
the same backing pages. The Mono patch redirects ARM64 instruction emission,
literal data, jump tables and code updates to the writable alias while keeping
executable addresses for branches. A single mapping is never simultaneously
writable and executable. A fixed 256 MiB arena is prepared before debugger
detachment. Code deallocation recycles pages inside that arena without unmapping
or discarding their prepared backing. Exhaustion fails instead of introducing
new unprepared RX mappings. Page-state lookups for code writes are atomic;
allocation and free bookkeeping use Mono critical-section wrappers.
Native memory mapping, preparation timing and large mod workloads still need
device validation.

The patch also honors `IgnoresAccessChecksTo` for generated Harmony accessors and
defers `beforefieldinit` type initialization until static field access. The stock
game relies on that timing when registering models. These runtime semantics need
broader regression testing; they are not an upstream-supported iOS Mono JIT mode.

`STS2JitPrepare` adapts copies of two pinned shared dependencies: CoreLib's dynamic
code capability report and Harmony's platform selection, patch writes and return
signature modifiers (including init-only setters). Input checksums reject
untested versions. Original game and mod assemblies stay unchanged.

Native executable detours are deliberately unsupported: the patch backend only
writes registered Mono JIT regions. EventPipe and the managed debugger agent are
disabled. During development, some failure paths involving generic exception
stack formatting triggered a Mono native assertion; resolving the triggering
startup errors avoided it, but the underlying diagnostic-path issue remains.

## Troubleshooting

Startup, runtime errors and mod-loading messages are in `Documents/jit-game.log`,
available through Files. The log is replaced on each game startup. Include the
relevant error and your game/mod versions when reporting a problem, after removing
personal paths or identifiers. Device logs, saves and screenshots stay out of Git.
