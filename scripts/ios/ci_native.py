#!/usr/bin/env python3
"""Check the native iOS 26 bridge and inspect the actual unsigned Steam shell.

The objects stage catches native compilation failures before the full build.
The app stage inspects the framework linked by build-shell; it never links a
second Mono runtime or fabricates a replacement app/IPA.
"""

import argparse
import hashlib
import json
import platform
import plistlib
import re
import subprocess
import urllib.request
import zipfile

import jit
from scan_unsigned_ipa import inspect_app

ROOT = jit.ROOT
OUTPUT = jit.CACHE / "native-ios26"
MINIMUM_IOS = "26.0"
REQUIRED_EXPORTS = (
    "godotsharp_game_main_init", "sts2_bootstrap_start", "sts2_jit_patch", "sts2_jit_log",
    "sts2_jit_prepare_arena", "sts2_jit_arena_ready", "sts2_jit_verify_startup",
    "sts2_jit_last_error", "sts2_jit_startup_error", "sts2_jit_writable",
    "sts2_jit_alloc", "sts2_jit_alloc_at", "sts2_jit_free", "sts2_jit_flush",
    "sts2_jit_managed_range", "sts2_jit_protect",
    "sts2_installed_game_status", "sts2_installed_game_error",
)


def run(*arguments, capture=False):
    print("+ " + " ".join(map(str, arguments)), flush=True)
    return subprocess.run(list(map(str, arguments)), cwd=ROOT, check=True,
                          text=True, stdout=subprocess.PIPE if capture else None).stdout


def ensure_headers():
    archive = jit.CACHE / "downloads" / f"microsoft.netcore.app.runtime.mono.ios-arm64.{jit.VERSION}.nupkg"
    archive.parent.mkdir(parents=True, exist_ok=True)
    if not archive.exists():
        urllib.request.urlretrieve(
            "https://api.nuget.org/v3-flatcontainer/"
            f"microsoft.netcore.app.runtime.mono.ios-arm64/{jit.VERSION}/{archive.name}", archive)
    if hashlib.sha256(archive.read_bytes()).hexdigest() != jit.PACK_SHA256:
        raise SystemExit("Pinned Mono runtime package checksum mismatch")
    with zipfile.ZipFile(archive) as source:
        source.extractall(jit.CACHE / "jit-runtime-pack")
    includes = jit.PACK / "native/include/mono-2.0"
    if not (includes / "mono/jit/jit.h").is_file():
        raise SystemExit("Pinned Mono runtime headers are missing")
    return includes


def object_checks():
    tests = [ROOT / "tests/native" / name for name in (
        "MonoJitArenaTests.cpp", "jit_gate_policy.cpp", "jit_detach_wait.cpp", "install_manifest_values.cpp")]
    if not all(source.is_file() for source in tests):
        raise SystemExit("Native allocator, startup-policy and install-manifest tests must be present")
    sdk = run("xcrun", "--sdk", "iphoneos", "--show-sdk-path", capture=True).strip()
    flags = ["xcrun", "--sdk", "iphoneos", "clang++", "-arch", "arm64", "-isysroot", sdk,
             "-miphoneos-version-min=" + MINIMUM_IOS, "-std=c++17", "-fobjc-arc", "-fblocks", "-O2",
             "-Wall", "-Wextra", "-Werror=return-type", "-I" + str(ROOT), "-I" + str(ensure_headers())]
    # Match prepare_xcode.py's real combined translation unit, including the
    # Steam setup category and scene bridge. This catches integration errors
    # that syntax-checking JitGate.mm alone would miss.
    host = OUTPUT / "native-host.mm"
    host.write_text("".join(f'#include "{name}"\n' for name in (
        "ios/Sts2Native.mm", "ios/jit/JitGate.mm", "ios/jit/SteamSetupGate.mm", "ios/jit/SceneLifecycle.mm")))
    run(*flags, "-c", host, "-o", OUTPUT / "native-host.o")
    for name in ("RuntimeHost", "MonoJitMemory"):
        run(*flags, "-c", ROOT / f"ios/jit/{name}.mm", "-o", OUTPUT / f"{name}.o")
    for source in tests:
        executable = OUTPUT / (source.stem + "-host-test")
        run("xcrun", "--sdk", "macosx", "clang++", "-std=c++17", "-O2", "-pthread",
            "-I" + str(ROOT / "ios/jit"), source, "-o", executable)
        run(executable)
    print("Compiled real iOS bridge objects and ran portable allocator, policy and manifest tests.")


def check_build_target(info):
    if info.get("MinimumOSVersion") != MINIMUM_IOS or info.get("UIDeviceFamily") != [1]:
        raise ValueError("Expected MinimumOSVersion 26.0 and iPhone-only UIDeviceFamily [1]")
    if info.get("CFBundleSupportedPlatforms") != ["iPhoneOS"]:
        raise ValueError("Expected a physical iPhoneOS app")


def inspect_binary(binary, label):
    architecture = run("xcrun", "lipo", "-archs", binary, capture=True).strip()
    if architecture != "arm64":
        raise SystemExit(f"Expected ARM64 {label}, got {architecture}")
    details = run("xcrun", "vtool", "-show-build", binary, capture=True)
    minimum = re.search(r"^\s*minos\s+(\S+)", details, re.MULTILINE)
    if (not re.search(r"^\s*platform\s+IOS\s*$", details, re.MULTILINE) or
            not minimum or minimum.group(1) not in ("26.0", "26.0.0")):
        raise SystemExit(f"Expected physical iOS 26.0 load commands in {label}")
    (OUTPUT / f"{label}-build-commands.txt").write_text(details)


def app_checks():
    app = jit.APP
    inspect_app(app)  # Keep the candidate's no-game scanner authoritative.
    info = plistlib.loads((app / "Info.plist").read_bytes())
    check_build_target(info)
    if (app / "embedded.mobileprovision").exists() or (app / "_CodeSignature/CodeResources").exists():
        raise SystemExit("The public shell must have no development provisioning profile or app signature")
    missing = [name for name in jit.STEAM_RUNTIME_ASSEMBLIES if not (app / "Managed" / name).is_file()]
    if missing:
        raise SystemExit("Steam runtime dependency closure is incomplete: " + ", ".join(missing))
    steamkit_adapter = jit.check_steamkit_adapter(app / "Managed")
    binary = app / "Frameworks/sts2.framework/sts2"
    inspect_binary(app / info["CFBundleExecutable"], "host")
    inspect_binary(binary, "runtime")
    symbols = run("xcrun", "nm", "-gU", binary, capture=True)
    exported = {line.split()[-1] for line in symbols.splitlines() if line.split()}
    missing = [name for name in REQUIRED_EXPORTS if "_" + name not in exported]
    if missing:
        raise SystemExit("Missing native JIT/bootstrap exports: " + ", ".join(missing))
    (OUTPUT / "exported-symbols.txt").write_text(symbols)
    (OUTPUT / "linked-libraries.txt").write_text(run("xcrun", "otool", "-L", binary, capture=True))
    metadata = {
        "kind": "unsigned-steamkit2-jit-shell", "target_device": "iPhone 17 Pro Max",
        "minimum_ios": MINIMUM_IOS, "architecture": "arm64", "device_family": [1],
        "bundle_id": info["CFBundleIdentifier"],
        "source_commit": run("git", "rev-parse", "HEAD", capture=True).strip(),
        "mono_commit": jit.COMMIT, "mono_version": jit.VERSION,
        "runtime_package_sha256": jit.PACK_SHA256,
        "xcode": run("xcodebuild", "-version", capture=True).strip(),
        "framework_sha256": hashlib.sha256(binary.read_bytes()).hexdigest(),
        "steamkit_ios": steamkit_adapter,
        "signing": "unsigned-requires-sideload-signing",
        "game_inputs_included": False, "device_jit_verified": False, "baselib_on_target_verified": False,
    }
    (OUTPUT / "build-target.json").write_text(json.dumps(metadata, indent=2) + "\n")
    print("Verified the actual unsigned iOS 26 ARM64 shell and linked Mono JIT exports; device validation remains pending.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("stage", choices=("objects", "app"))
    args = parser.parse_args()
    if platform.system() != "Darwin" or platform.machine() != "arm64":
        raise SystemExit("Native iOS checks require an Apple Silicon Mac with full Xcode")
    OUTPUT.mkdir(parents=True, exist_ok=True)
    if args.stage == "objects":
        object_checks()
    else:
        app_checks()


if __name__ == "__main__":
    main()
