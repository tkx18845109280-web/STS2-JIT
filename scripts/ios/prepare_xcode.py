#!/usr/bin/env python3
"""Attach the Mono JIT framework and startup gate to Godot's Xcode host."""

from pathlib import Path
import plistlib
import re
import shutil

ROOT = Path(__file__).resolve().parents[2]


def prepare(build, config, content_size):
    minimum_ios = config.get("min_ios_version", "16.0")
    device_family = config.get("device_family", [1, 2])
    framework = build / "StS2/dylibs/sts2.framework"
    if not (framework / "sts2").is_file():
        raise SystemExit("Build the Mono JIT framework first")
    (framework / "Info.plist").write_bytes(plistlib.dumps({
        "CFBundleExecutable": "sts2",
        "CFBundleIdentifier": config["bundle_id"] + ".runtime",
        "CFBundleName": "sts2",
        "CFBundlePackageType": "FMWK",
        "CFBundleShortVersionString": "1.0",
        "CFBundleVersion": "1",
        "MinimumOSVersion": minimum_ios,
    }))

    project = build / "StS2.xcodeproj/project.pbxproj"
    text = project.read_text()
    file_id, copy_id = "535453320000000000000001", "535453320000000000000002"
    if file_id not in text:
        text = text.replace("/* End PBXFileReference section */", f'''
        {file_id} = {{isa = PBXFileReference; lastKnownFileType = wrapper.framework;
            path = "StS2/dylibs/sts2.framework"; sourceTree = "<group>"; }};
/* End PBXFileReference section */''')
        text = text.replace("/* End PBXBuildFile section */", f'''
        {copy_id} = {{isa = PBXBuildFile; fileRef = {file_id};
            settings = {{ATTRIBUTES = (CodeSignOnCopy, ); }}; }};
/* End PBXBuildFile section */''')
        start = text.index("/* Begin PBXCopyFilesBuildPhase section */")
        position = text.index("files = (", start) + len("files = (")
        text = text[:position] + f"\n{copy_id}," + text[position:]
    # The native bridge supplies the playback audio session and device-only Keychain storage.
    text = text.replace('lastKnownFileType = sourcecode.cpp.cpp; path = dummy.cpp;',
                        'lastKnownFileType = sourcecode.cpp.objcpp; path = dummy.cpp;')
    if "-Wl,-export_dynamic" not in text:
        text = re.sub(r'(OTHER_LDFLAGS = ")([^"]*)(";)',
                      lambda match: match[1] + match[2] + ' -framework AVFoundation -framework Security -Wl,-export_dynamic' + match[3], text)
    if "-framework CoreImage" not in text:
        text = text.replace("-Wl,-export_dynamic", "-Wl,-export_dynamic -framework CoreImage")
    text = re.sub(r'IPHONEOS_DEPLOYMENT_TARGET\s*=\s*[^;]+;',
                  f'IPHONEOS_DEPLOYMENT_TARGET = {minimum_ios};', text)
    families = ",".join(str(value) for value in device_family)
    text = re.sub(r'TARGETED_DEVICE_FAMILY\s*=\s*[^;]+;',
                  f'TARGETED_DEVICE_FAMILY = "{families}";', text)
    project.write_text(text)
    shutil.copy2(ROOT / "ios/Sts2Native.mm", build / "StS2/Sts2Native.mm")

    info_path = build / "StS2/StS2-Info.plist"
    info = plistlib.loads(info_path.read_bytes())
    info["godot_cmdline"] = ["--main-pack", "user://StS2.pck"]
    if config.get("profile", False):
        info["godot_cmdline"] += ["--", "--sts2-profile"]
    info["CFBundleDisplayName"] = "StS2 JIT"
    info["MinimumOSVersion"] = minimum_ios
    info["UIDeviceFamily"] = device_family
    info["STS2ContentSize"] = content_size
    info["UIFileSharingEnabled"] = True
    info["LSSupportsOpeningDocumentsInPlace"] = True
    info["NSLocalNetworkUsageDescription"] = "Find and join Slay the Spire 2 games on your Wi-Fi network."
    info["NSBonjourServices"] = ["_sts2lan._udp"]
    # StikDebug owns pairing and tunnel setup; this host only queries/opens its
    # documented enable-jit URL. Preserve unrelated schemes from the exporter.
    info["LSApplicationQueriesSchemes"] = list(dict.fromkeys(
        [*info.get("LSApplicationQueriesSchemes", []), "stikdebug"]))
    # Godot 4.5.1 predates iOS 27's mandatory UIScene lifecycle. Attach
    # first-launch UIKit and the later Godot rendering window to one scene.
    info["UIApplicationSceneManifest"] = {
        "UIApplicationSupportsMultipleScenes": False,
        "UISceneConfigurations": {
            "UIWindowSceneSessionRoleApplication": [{
                "UISceneConfigurationName": "Default Configuration",
                "UISceneDelegateClassName": "STS2SceneDelegate",
            }],
        },
    }
    orientations = ["UIInterfaceOrientationLandscapeLeft", "UIInterfaceOrientationLandscapeRight"]
    info["UISupportedInterfaceOrientations"] = orientations
    info["UISupportedInterfaceOrientations~ipad"] = orientations
    info_path.write_bytes(plistlib.dumps(info))

    for name in ("JitGate.mm", "JitGatePolicy.h", "JitDetachWait.h", "JitStartupChecks.h", "MonoJitMemory.h"):
        shutil.copy2(ROOT / "ios/jit" / name, build / "StS2" / name)
    shutil.copy2(ROOT / "ios/jit/SteamSetupGate.mm", build / "StS2/SteamSetupGate.mm")
    shutil.copy2(ROOT / "ios/jit/SceneLifecycle.mm", build / "StS2/SceneLifecycle.mm")
    dummy = build / "StS2/dummy.cpp"
    content = dummy.read_text()
    if "load_all_fmod_plugins" not in content:
        content += '''
// The game has no custom FMOD DSP plugins to register.
extern "C" __attribute__((visibility("default"))) __attribute__((used))
unsigned int *load_all_fmod_plugins(void *, unsigned int *count) {
    if (count) *count = 0;
    return nullptr;
}
'''
    if '#include "Sts2Native.mm"' not in content:
        content += '\n#include "Sts2Native.mm"\n'
    if '#include "JitGate.mm"' not in content:
        content += '\n#include "JitGate.mm"\n'
    if '#include "SteamSetupGate.mm"' not in content:
        content += '\n#include "SteamSetupGate.mm"\n'
    if '#include "SceneLifecycle.mm"' not in content:
        content += '\n#include "SceneLifecycle.mm"\n'
    dummy.write_text(content)
    print("Prepared Mono JIT framework, startup gate and native extensions")
