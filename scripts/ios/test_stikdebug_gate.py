"""Exercise exported game-free host metadata and native gate dependencies."""

from pathlib import Path
import plistlib
import tempfile
import unittest

import prepare_xcode


class StikDebugSteamGateExportTests(unittest.TestCase):
    def test_game_free_export_preserves_steam_scene_and_stikdebug_paths(self):
        with tempfile.TemporaryDirectory() as temporary:
            host = Path(temporary)
            project = host / "StS2.xcodeproj/project.pbxproj"
            project.parent.mkdir()
            project.write_text('''/* End PBXFileReference section */
/* End PBXBuildFile section */
/* Begin PBXCopyFilesBuildPhase section */
files = ();
lastKnownFileType = sourcecode.cpp.cpp; path = dummy.cpp;
OTHER_LDFLAGS = "-lz";
IPHONEOS_DEPLOYMENT_TARGET = 16.0;
TARGETED_DEVICE_FAMILY = "1,2";
''')
            framework = host / "StS2/dylibs/sts2.framework"
            framework.mkdir(parents=True)
            (framework / "sts2").write_bytes(b"fixture")
            info_path = host / "StS2/StS2-Info.plist"
            callback = [{"CFBundleURLSchemes": ["existing-callback"]}]
            info_path.write_bytes(plistlib.dumps({
                "CFBundleIdentifier": "dev.example.sts2",
                "LSApplicationQueriesSchemes": ["existing-app", "stikdebug"],
                "CFBundleURLTypes": callback,
            }))
            dummy = host / "StS2/dummy.cpp"
            dummy.touch()
            cfg = {"bundle_id": "dev.example.sts2", "min_ios_version": "26.0", "device_family": [1]}
            # No game PCK, references or install marker exist in this fixture.
            prepare_xcode.prepare(host, cfg, 0)
            prepare_xcode.prepare(host, cfg, 0)
            info = plistlib.loads(info_path.read_bytes())
            framework_info = plistlib.loads((framework / "Info.plist").read_bytes())
            self.assertEqual(info["LSApplicationQueriesSchemes"], ["existing-app", "stikdebug"])
            self.assertEqual(info["CFBundleURLTypes"], callback)
            self.assertEqual(info["NSBonjourServices"], ["_sts2lan._udp"])
            self.assertEqual(info["STS2ContentSize"], 0)
            self.assertEqual(info["MinimumOSVersion"], "26.0")
            self.assertEqual(framework_info["MinimumOSVersion"], "26.0")
            self.assertEqual(info["UIDeviceFamily"], [1])
            self.assertIn("IPHONEOS_DEPLOYMENT_TARGET = 26.0;", project.read_text())
            self.assertIn('TARGETED_DEVICE_FAMILY = "1";', project.read_text())
            scene = info["UIApplicationSceneManifest"]
            self.assertFalse(scene["UIApplicationSupportsMultipleScenes"])
            self.assertEqual(scene["UISceneConfigurations"]["UIWindowSceneSessionRoleApplication"][0]
                             ["UISceneDelegateClassName"], "STS2SceneDelegate")
            for name in ("JitGate.mm", "JitGatePolicy.h", "JitDetachWait.h", "JitStartupChecks.h", "MonoJitMemory.h",
                         "SteamSetupGate.mm", "SceneLifecycle.mm"):
                self.assertEqual((host / "StS2" / name).read_bytes(),
                                 (prepare_xcode.ROOT / "ios/jit" / name).read_bytes())
            includes = ['#include "JitGate.mm"', '#include "SteamSetupGate.mm"', '#include "SceneLifecycle.mm"']
            for line in includes:
                self.assertEqual(dummy.read_text().count(line), 1)
            self.assertLess(dummy.read_text().index(includes[0]), dummy.read_text().index(includes[1]))
            self.assertLess(dummy.read_text().index(includes[1]), dummy.read_text().index(includes[2]))
            self.assertIn("-framework Security", project.read_text())


if __name__ == "__main__":
    unittest.main()
