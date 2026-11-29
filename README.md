# StS2 JIT — iOS 26 / iPhone target

This working tree integrates the game-free SteamKit2 launcher with an
experimental iOS 26 JIT allocator and an iPhone deployment profile. The intended
device is iPhone 17 Pro Max. **The unsigned Xcode build and artifact checks have
passed; device JIT, Steam installation and BaseLib gameplay remain unverified.**
The [successful iOS 26 build](https://github.com/tkx18845109280-web/STS2-JIT/actions/runs/46245126694)
was produced from commit `765c884aeb49fa18e9d0eefa859608a204c23e78`. Read the
[iOS 26 target guide (中文)](docs/iphone17promax-ios26.md) for the exact build,
JIT activation, BaseLib scope and verification status. This build includes
bounded debugger-detach verification and early startup diagnostics.

The IPA build needs public source and tools only. After sideloading, the setup
screen acquires JIT, lets the player authorize Steam, and downloads the owned
macOS ARM64 game depot on the device. A complete process restart separates
installation from game loading. Mono JIT, Reflection.Emit and the original
managed-mod loader remain enabled. BaseLib is not bundled.

The game-free path uses a reduced mobile-hook assembly. The older iPad gameplay,
Cloud, LAN and mod results below describe the original full mobile build;
they do not establish compatibility of this iOS 26 / SteamKit2 integration.

## Upstream project and prior validation

Run your own Steam copy of **Slay the Spire 2** on an iPad using **Mono JIT**,
Godot's iOS host, and mobile touch/layout adaptations. JIT is required for every
launch: enable it again whenever the app process restarts. The app is named
**StS2 JIT** and loads managed DLL mods through the game's loader and Harmony.

**Upstream community prototype.** The original full mobile build was tested on
an M4 iPad Pro with iPadOS 18.1 and game v0.111.0. This is an unofficial project,
not affiliated with or endorsed by Mega Crit. You must have Steam permission to
download the game; this repository contains porting code and tools, not game
files. The game-free path downloads content after installation.

## Original full-build status

| Capability | iOS status |
| --- | --- |
| Startup and single-player gameplay | Exercised on a physical iPad using Mono 9.0.20 |
| Managed and resource mods | BaseLib, QuickRestart, Watcher and LieRenTVmod smoke-tested; [versions and limits](docs/mods.md#device-results) |
| Touch input and mobile layouts | Implemented; more screen sizes need testing |
| Upgraded card previews | Hold a card in a card list for half a second |
| Audio and background/resume | Playback session and pause/resume hooks implemented |
| Live FPS display | Toggle under the in-game **iOS** menu |
| Local saves and app upgrades | Preserved when upgrading the same bundle ID |
| Steam Cloud | QR login, downloads and vanilla import exercised on iPad; modded import has source tests, device validation pending; [guide](docs/steam-cloud.md) |
| LAN multiplayer | Host/join, resume and Bonjour implemented; offline checks only; [guide](docs/multiplayer.md) |
| On-device game-file download | **Experimental** SteamKit2 first-launch login, checked depot download, PCK preparation and JIT handoff implemented in source; complete real-device boot unverified; [guide](docs/steam-game-downloads.md) |
| iPhone | Unsigned iOS 26 ARM64 build passed; device validation pending |
| Simulator and App Store distribution | Not provided |

## Original Mac-prepared build and play

For the game-free iOS 26 build, use the [target guide](docs/iphone17promax-ios26.md)
and `build-shell`. The commands in this section describe the separate original
Mac-prepared full mobile build.

You need an **Apple Silicon Mac**, full Xcode, Apple development signing, Python
3.11+, Git, CMake, Ninja, a paired iPad with Developer Mode enabled, and the
supported macOS ARM64 Steam installation. The deployment target is iOS 16.0;
the tested OS is iPadOS 18.1. See the [build guide](docs/building.md) for setup.

From the repository root:

```sh
python3 scripts/ios/bootstrap.py
cp ios/config.example.json ios/config.local.json
```

Fill in your Apple team ID, bundle ID and device identifier. The configured
bundle ID is used exactly by build, installation, launch, backup and profiling.
Keep it stable to preserve the app's data. Then:

```sh
python3 scripts/ios/build.py prepare
python3 scripts/ios/build.py content
python3 scripts/ios/build.py runtime
python3 scripts/ios/build.py build
python3 scripts/ios/build.py install --content
python3 scripts/ios/build.py launch
```

The first installation transfers roughly 2 GB of prepared content. Opening
**StS2 JIT** shows setup instructions until content is present and JIT is enabled.
The Mac launch command enables JIT by attaching and detaching LLDB. A compatible
external JIT tool can also activate the running app; see [JIT activation](docs/jit.md).
A complete bootstrap on another clean Mac still needs independent validation.

This branch includes an **experimental
game-free unsigned build** that starts its SteamKit2 login and downloader from
the native iOS setup screen, before Godot is launched. It downloads your owned
macOS ARM64 depot, prepares an iOS game PCK, and on the following launch tries
to boot the game under the existing Mono JIT/Harmony mod runtime. This
implementation has passed source tests but **has not yet been proven on a
physical iPhone/iPad**. It still requires a compatible JIT tool/debugger at
every app startup. Read [on-device Steam game setup](docs/steam-game-downloads.md)
before trying it.

## Unsigned iOS 26 IPA workflow

The [Build unsigned SteamKit2 JIT IPA](.github/workflows/build-ipa.yml)
workflow is configured to compile the game-free iOS 26 launcher on a
GitHub-hosted Apple Silicon runner, without Steam game files, signing
certificates, an Apple team ID, or other secrets. If successful, it publishes
the unsigned IPA and its SHA-256 checksum as build artifacts. Use a
sideloading tool (e.g. Sideloadly, AltStore or SideStore) to sign it with your
own Apple ID before installing. The workflow is **not** a successful IPA
release until it has completed and an artifact exists; gameplay must then be
verified on real hardware.

For a game-free unsigned build on your own Apple Silicon Mac, follow the
[unsigned build steps](docs/steam-game-downloads.md#unsigned-github-actions-ipa).
The older `prepare`, `content`, and `build` commands above remain the
Mac-prepared signed game build path.

## Saves and mods

Install mod folders through **Files > StS2 JIT > mods** while the app is closed.
Keep their manifests, DLLs, PCKs and dependencies together. The game's loader
handles consent, dependency checks and modded save isolation. See [mod support](docs/mods.md).

Steam Cloud downloads are separate archives. Explicit import can create a
compatible vanilla or modded profile in an unused slot after a backup. Automatic
synchronization and uploads are not implemented.

**Uninstalling the app removes local saves and game content.** Upgrade with the
same bundle ID and back up from the main menu:

```sh
python3 scripts/ios/backup.py
```

See [save management](docs/saves.md) for backup coverage and compatibility limits.

## Documentation

- [Build and install](docs/building.md)
- [JIT activation and runtime limits](docs/jit.md)
- [Managed and resource mods](docs/mods.md)
- [Troubleshooting](docs/troubleshooting.md)
- [Save management](docs/saves.md)
- [Architecture and dependency versions](docs/architecture.md)
- [Performance measurement](docs/performance.md)
- [Steam Cloud](docs/steam-cloud.md)
- [On-device Steam game-file download (in development)](docs/steam-game-downloads.md)
- [LAN multiplayer](docs/multiplayer.md)
- [Contributing](CONTRIBUTING.md)

## Credits and licensing

This fork builds on [Ekyso/StS2-Launcher](https://github.com/Ekyso/StS2-Launcher)
and the MIT-licensed mobile patches and content tools from
[jhaizhou-ops/sts2-ios](https://github.com/jhaizhou-ops/sts2-ios). Godot and .NET
provide the engine and runtime; FMOD and Spine provide audio and animation.

The porting code is covered by the [MIT license](LICENSE), with upstream notices
preserved. The game and assets remain Mega Crit's property. FMOD and Spine have
separate license and distribution terms. See [third-party notices](THIRD_PARTY_LICENSES.md).
