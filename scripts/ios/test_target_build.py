"""Guard the unsigned iPhone target and actual managed runtime staging."""

import json
import hashlib
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import build
import ci_native
import jit


class IPhoneTargetTests(unittest.TestCase):
    def test_unsigned_shell_requires_no_apple_team_but_signed_build_does(self):
        with tempfile.TemporaryDirectory() as temporary:
            ios = Path(temporary)
            config = {"bundle_id": "dev.example.sts2", "unsigned": True,
                      "min_ios_version": "26.0", "device_family": [1]}
            (ios / "config.local.json").write_text(json.dumps(config))
            with patch.object(build, "IOS", ios):
                self.assertEqual(build.config(require_signing=False), config)
                with self.assertRaisesRegex(SystemExit, "team_id"):
                    build.config()

    def test_malformed_target_settings_are_rejected(self):
        with tempfile.TemporaryDirectory() as temporary:
            ios = Path(temporary)
            config = {"bundle_id": "dev.example.sts2", "min_ios_version": "26.0", "device_family": [1]}
            for changes in ({"min_ios_version": "26.0;echo"}, {"min_ios_version": 26},
                            {"device_family": [True]}, {"device_family": [1, 3]},
                            {"bundle_id": "undotted"}, {"unsigned": "true"}):
                with self.subTest(changes=changes), patch.object(build, "IOS", ios):
                    (ios / "config.local.json").write_text(json.dumps(dict(config, **changes)))
                    with self.assertRaises(SystemExit):
                        build.config(require_signing=False)

    def test_unsigned_godot_export_has_ios26_without_an_apple_identity(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            ios = root / "ios"
            ios.mkdir()
            for name in ("project.godot", "bootstrap.tscn", "icon.svg"):
                (ios / name).write_text("public fixture")
            (ios / "addons").mkdir()
            # Exercise the real preset to catch an unapplied placeholder.
            (ios / "export_presets.template.cfg").write_bytes(
                (build.IOS / "export_presets.template.cfg").read_bytes())
            with patch.object(build, "ROOT", root), patch.object(build, "IOS", ios), \
                    patch.object(build, "CACHE", root / ".cache"), \
                    patch.object(build, "HOST", root / ".cache/jit-host"), patch.object(build, "run"):
                build.export_host({"bundle_id": "dev.example.sts2", "min_ios_version": "26.0"}, unsigned=True)
            exported = (root / ".cache/ios-host/export_presets.cfg").read_text()
            self.assertIn('application/min_ios_version="26.0"', exported)
            self.assertIn('application/code_sign_identity_release="-"', exported)
            self.assertIn('application/app_store_team_id="0000000000"', exported)
            self.assertNotIn("@MIN_IOS_VERSION@", exported)
            self.assertNotIn("@BUNDLE_ID@", exported)

    def test_artifact_target_rejects_old_os_ipad_and_simulator(self):
        info = {"MinimumOSVersion": "26.0", "UIDeviceFamily": [1],
                "CFBundleSupportedPlatforms": ["iPhoneOS"]}
        ci_native.check_build_target(info)
        for changes in ({"MinimumOSVersion": "16.0"}, {"UIDeviceFamily": [1, 2]},
                        {"CFBundleSupportedPlatforms": ["iPhoneSimulator"]}):
            with self.subTest(changes=changes), self.assertRaises(ValueError):
                ci_native.check_build_target(dict(info, **changes))


class RuntimeStagingTests(unittest.TestCase):
    def test_app_check_detects_an_overwritten_steamkit_adaptation(self):
        with tempfile.TemporaryDirectory() as temporary:
            managed = Path(temporary)
            adapted = b"adapted SteamKit runtime fixture"
            assembly = managed / "SteamKit2.dll"
            assembly.write_bytes(adapted)
            receipt = {"adapter": jit.STEAMKIT_IOS_ADAPTER,
                       "original_sha256": jit.STEAMKIT_ORIGINAL_SHA256,
                       "adapted_sha256": hashlib.sha256(adapted).hexdigest()}
            (managed / "steamkit-ios.json").write_text(json.dumps(receipt))
            self.assertEqual(jit.check_steamkit_adapter(managed), receipt)
            # A subsequent project staging step must not silently replace it.
            assembly.write_bytes(b"unadapted or unrelated CopyLocal DLL")
            with self.assertRaisesRegex(ValueError, "overwritten"):
                jit.check_steamkit_adapter(managed)
            assembly.write_bytes(adapted)
            receipt["adapter"] = "old-adapter"
            (managed / "steamkit-ios.json").write_text(json.dumps(receipt))
            with self.assertRaisesRegex(ValueError, "stale"):
                jit.check_steamkit_adapter(managed)

    def test_runtime_closure_retains_ios_bcl_and_adapted_harmony(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            output, managed = root / "output", root / "Managed"
            output.mkdir()
            managed.mkdir()
            for name in jit.STEAM_RUNTIME_ASSEMBLIES:
                (output / name).write_bytes(b"resolved net9 runtime asset")
            (output / "System.Runtime.dll").write_bytes(b"desktop framework")
            (managed / "System.Runtime.dll").write_bytes(b"pinned iOS framework")
            (output / "System.Private.CoreLib.dll").write_bytes(b"desktop corelib")
            (managed / "System.Private.CoreLib.dll").write_bytes(b"adapted iOS corelib")
            (output / "0Harmony.dll").write_bytes(b"public build dependency")
            (managed / "0Harmony.dll").write_bytes(b"adapted Harmony")
            (output / "sts2.dll").write_bytes(b"nonshipping API stub")
            (output / "ref").mkdir()
            (output / "ref/ReferenceOnly.dll").write_bytes(b"reference assembly")
            jit.stage_managed_output(output, managed, {"System.Runtime.dll", "System.Private.CoreLib.dll"})
            for name in jit.STEAM_RUNTIME_ASSEMBLIES:
                self.assertEqual((managed / name).read_bytes(), b"resolved net9 runtime asset")
            self.assertEqual((managed / "System.Runtime.dll").read_bytes(), b"pinned iOS framework")
            self.assertEqual((managed / "System.Private.CoreLib.dll").read_bytes(), b"adapted iOS corelib")
            self.assertEqual((managed / "0Harmony.dll").read_bytes(), b"adapted Harmony")
            self.assertFalse((managed / "sts2.dll").exists())
            self.assertFalse((managed / "ReferenceOnly.dll").exists())

    def test_managed_build_clears_stale_output_and_requests_runtime_assets(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            managed = root / "Managed"
            managed.mkdir()
            output = root / "managed-build/STS2Jit"
            output.mkdir(parents=True)
            (output / "OldUnrelated.dll").write_bytes(b"stale")

            def emulate_msbuild(*arguments):
                self.assertFalse(output.exists())
                self.assertIn("-p:CopyLocalLockFileAssemblies=true", arguments)
                self.assertIn("-p:UseGameStub=true", arguments)
                output.mkdir(parents=True)
                (output / "STS2Jit.dll").write_bytes(b"current runtime output")

            with patch.object(jit, "CACHE", root), patch.object(jit, "run", side_effect=emulate_msbuild):
                jit.build_managed_project("STS2Jit", managed, set(), use_game_stub=True)
            self.assertEqual((managed / "STS2Jit.dll").read_bytes(), b"current runtime output")
            self.assertFalse((managed / "OldUnrelated.dll").exists())

    def test_invalid_mono_job_limit_fails_before_download_or_checkout(self):
        for invalid in ("0", "-1", "three", "1.5", ""):
            with self.subTest(invalid=invalid), patch.dict(os.environ, STS2_BUILD_JOBS=invalid), \
                    patch.object(jit, "run") as run, patch.object(jit.subprocess, "check_output") as check:
                with self.assertRaisesRegex(SystemExit, "positive integer"):
                    jit.runtime()
                run.assert_not_called()
                check.assert_not_called()


if __name__ == "__main__":
    unittest.main()
