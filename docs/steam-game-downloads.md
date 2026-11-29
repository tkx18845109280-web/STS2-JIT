# SteamKit2 first-launch installation and Mono JIT game boot (experimental)

This is an experimental integration based on `feature/steamkit2-integration`,
commit `8123c7f860f7c49c908f03974b66af1e459dcc5a`. The upstream base has a
[successful unsigned IPA build](https://github.com/kollier-p/StS2-Launcher-iOS/actions/runs/45306786193).
The integrated iOS 26 allocator, startup, SteamKit iOS initialization, connection retries,
content-server HTTPS/global discovery, transport diagnostics and integrity changes have now passed the
[full unsigned Xcode build and artifact checks](https://github.com/tkx18845109280-web/STS2-JIT/actions/runs/46278980054)
at commit `22cb3f177a272826732257210af89b3faa003fd7`. The matching
[source checks](https://github.com/tkx18845109280-web/STS2-JIT/actions/runs/46278980083)
also passed. Physical-device Steam
sign-in/download/game boot remains unverified. See the [target guide](iphone17promax-ios26.md).

## Architecture

The unsigned IPA contains the Godot host, patched Mono 9 JIT, managed
SteamKit2 login/downloader, Godot PCK preparer, live Harmony mod hooks, FMOD/
Spine iOS extensions, and public .NET libraries. **It does not contain
Slay the Spire 2 game files**. The `STS2GameStub` project's fake `sts2.dll`
exists only at compile time, and is removed from the packaged app.

First launch is deliberately handled by UIKit **before** Godot's game PCK is
loaded, because the original `JitGate` cannot initialize the game engine with
a missing PCK. The user must enable JIT for the app using a compatible debugger
or JIT tool. The iOS 26 gate prepares its arena, waits for debugger detachment
and verifies native execution before calling `sts2_bootstrap_start`, which
initializes the same patched Mono runtime that the game uses. Game content is
not a prerequisite for this bootstrap; otherwise the first download could
never start.

The managed bootstrap:

1. Shows a SteamKit2 QR code for approval with the Steam app on another device
   (or reuses the existing Keychain refresh token)
2. Obtains an ownership ticket for Steam app `2868840` and retrieves the
   current stable macOS ARM64 depot `2868842`
3. Downloads the original PCK and **all** managed DLLs, with checksum verification
   and resumable partial chunks under `Documents/steam-game-downloads/<manifest>`
4. Copies the original PCK, removes its desktop Sentry extension and autoload,
   and adds C# script placeholders at the exact `res://` resource paths
5. Copies the original managed assemblies to the manifest-specific install
   directory, and adapts the tested Harmony 2.4.2 DLL to call the patched
   Mono JIT executable-memory alias and native method-detour backend
6. Records the exact installed managed file hashes after adaptation, preserves
   release metadata, and atomically publishes `Documents/StS2.pck` and, **last**,
   a `Documents/StS2.ready.json` installation marker

The app then asks to be **fully closed and reopened**. JIT must be enabled
again. A marker appearing while bootstrap is running cannot bypass this restart.
The gate validates the ready marker, installed managed files and prepared PCK before asking
Godot to load `user://StS2.pck`. `RuntimeHost` adds the installed original
`sts2.dll` and adapted `0Harmony.dll` to the managed runtime assembly
search path and runs the usual `STS2Jit.Entry.Start` Harmony patches.

These steps are wired in source but **have not yet demonstrated a complete
real-device game boot**.

## Dynamic mods are required

This target deliberately keeps the original **JIT-enabled** Mono runtime.
Harmony must be able to patch managed game methods while it is running.
Unlike the reference's no-JIT executable, code mods are **not** limited to
patches woven in ahead of time. The original game's mod manager and
`Documents/mods` scan redirection stay in `STS2Jit/Entry.cs`.

The unsigned game-free build currently includes a **minimal** set of mobile
Harmony platform/audio hooks to avoid compiling the full UI against a private
game binary. The older local Mac build still has the complete mobile/cloud/LAN
UI. Expanded hook compatibility will require device validation.

Mod code is trusted code with app privileges. Only install mods from
developers you trust. The current first-launch pipeline checks the tested
Harmony DLL's SHA-256 and refuses unknown variants rather than applying
potentially dangerous JIT detour patches.

## Unsigned GitHub Actions IPA

The [Build unsigned SteamKit2 JIT IPA](../.github/workflows/build-ipa.yml)
workflow uses a GitHub-hosted Apple Silicon macOS/Xcode runner. It needs **no
Apple developer team ID, no signing certificate, and no Steam game installation
or account credentials**. It builds from public source and pinned public
build tools:

```sh
python3 scripts/ios/bootstrap.py
python3 scripts/ios/build.py runtime
python3 scripts/ios/build.py build-shell
python3 scripts/ios/scan_unsigned_ipa.py --app .cache/xcode-jit/Build/Products/Release-iphoneos/StS2.app
python3 scripts/ios/package_ipa.py --app .cache/xcode-jit/Build/Products/Release-iphoneos/StS2.app --output dist/StS2-JIT-unsigned.ipa --unsigned
python3 scripts/ios/scan_unsigned_ipa.py --ipa dist/StS2-JIT-unsigned.ipa
```

The workflow then checks the SHA-256 checksum and uploads the
`StS2-JIT-unsigned.ipa` and its `.sha256` file as a run artifact **if
all steps succeed**. The artifact is unsigned; iOS will not run it until the
player signs it with their own Apple ID via a sideloading tool.

For a local iOS 26 unsigned build, copy `ios/config.iphone17promax.example.json`
to `ios/config.local.json` and set a stable `bundle_id`. The Godot export's
temporary team placeholder is handled internally; no personal team or signing
identity is needed. Full Xcode is still required. Keep the same bundle ID
when updating to preserve installed game, saves and Keychain data.

## Safety and testing

- Content-server discovery reads the original Steam response so both explicitly advertised
  optional and mandatory HTTPS nodes remain usable. It checks `EResult`, validates the actual
  VHost as well as Host, and preserves proxy, region and app restrictions before selecting
  distinct HTTPS/443 endpoints. A failed or ineligible regional session directory can fall
  back once to Steam's public global HTTPS directory, with a separate 15-second deadline
  per request. Cancellation stops discovery. Typed failures retain both attempts and safe
  result/count metadata; no signed URL or account token is included in diagnostics.
- Steam game bytes and credentials are never checked into this source tree
  or included in the unsigned IPA.
- The launcher checks Steam ownership before requesting depot content.
- The downloader verifies Steam chunks and completed files. Interrupted
  transfers are resumable from checked chunks.
- The preparer works from a source copy, uses bounded index parsing, and
  publishes a complete PCK atomically.
- Activation verifies any leftover unmarked game content byte-for-byte before
  resuming, and refuses mismatched or unrelated installed files.
- The native runtime verifies executable-memory/JIT permission before running
  Mono, and the game-specific Harmony adapter only modifies known matching DLLs.
- CI tests cover Steam depot integrity/recovery, synthetic pack preparation,
  game activation, JIT source contracts, and unsigned IPA packaging.

```sh
dotnet build src/STS2SteamBootstrap/STS2SteamBootstrap.csproj -c Release
dotnet build src/STS2Jit/STS2Jit.csproj -c Release -p:UseGameStub=true
dotnet run --project tests/steam-downloader/SteamDownloaderTests.csproj -c Release
python3 -m unittest discover -s scripts/ios -p 'test_unsigned_artifact.py'
```

### Still not validated

A source compile is **not** evidence that the native unsigned IPA boots on
the device. The macOS hosted build and unsigned artifact checks have passed.
Pending for this integrated target: actual Steam
authentication and depot transfer, compatibility against Steam's current
stable game build, native Godot/FM0D/Spine startup, and a live Harmony detour
from a managed mod on physical iPhone/iPad hardware. iOS restricts JIT; an
external JIT-enabling tool/debugger is still required at each launch.
Device storage usage and network backgrounding also need stress testing.
The downloader follows the current public depot; the previous game's 0.111.0
BaseLib smoke test is not a compatibility result for a newer downloaded build.

This implementation adapts the MIT-licensed SteamKit2 depot/network layer
from the [reference project](https://github.com/kollier-p/sts2-ios-launcher-public/tree/feature/steam-workshop-browser)
without importing its no-runtime-JIT limitation or modifying that repository.
