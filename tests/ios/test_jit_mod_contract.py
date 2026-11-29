#!/usr/bin/env python3
"""Fail CI if the launcher migration removes the JIT mod-patching contract.

These checks intentionally cover the native executable-memory backend, the
managed Harmony interception path, and the user-controlled mod directory.
They are source-contract checks, not a substitute for a real iOS JIT test.
"""
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parents[2]


def read(path: str) -> str:
    return (ROOT / path).read_text()


class JitModContract(unittest.TestCase):
    def test_native_patch_entrypoint_and_writable_alias(self):
        source = read("ios/jit/RuntimeHost.mm")
        self.assertIn('sts2_jit_patch(', source)
        self.assertIn('sts2_jit_writable(target, size)', source)
        self.assertIn('sts2_jit_flush(target, size)', source)
        self.assertIn('memcpy(alias, source, size)', source)
        self.assertIn('sts2_jit_verify_startup()', source)
        self.assertIn('startupVerified.load(std::memory_order_acquire)', source)
        self.assertIn('sts2_jit_alloc(size)', source)
        self.assertNotIn('mmap(', source)
        self.assertNotIn('mprotect(', source)
        self.assertIn('coreclr_create_delegate(', source)
        self.assertIn('"STS2Jit", "STS2Jit.Entry", "Start"', source)

    def test_runtime_keeps_modification_capable_jit(self):
        source = read("scripts/ios/jit.py")
        self.assertIn('MonoJitMemory', source)
        self.assertIn('RuntimeHost.mm', source)
        self.assertIn('DISABLE_JIT=OFF', source)
        self.assertIn('DISABLE_REFLECTION_EMIT=OFF', source)
        self.assertIn('prepare_adapters(managed)', source)

    def test_harmony_is_not_removed_from_game_boot(self):
        source = read("src/STS2Jit/Entry.cs")
        self.assertIn('new Harmony(', source)
        self.assertIn('harmony.Patch(', source)
        self.assertIn('nameof(ModManager.Initialize)', source)
        self.assertIn('"ReadModsInDirRecursive"', source)
        self.assertIn('InitializeMods', source)
        self.assertIn('ScanMods', source)
        self.assertIn('Path.Combine(OS.GetUserDataDir(), "mods")', source)

    def test_mods_remain_user_controlled_and_boot_checks_jit(self):
        gate = read("ios/jit/JitGate.mm")
        self.assertIn('@"mods"', gate)
        self.assertIn('STS2StartupProofIsComplete(', gate)
        checks = read("ios/jit/JitStartupChecks.h")
        self.assertIn('csops(getpid()', checks)
        self.assertIn('0x10000000', checks)
        self.assertIn('P_TRACED', checks)
        self.assertIn('get-task-allow', checks)
        self.assertIn('originalLaunch(', gate)

    def test_game_assembly_does_not_get_published_before_jit_hooks(self):
        host = read("ios/jit/RuntimeHost.mm")
        initialize = host.index('"GodotPlugins.Game.Main", "InitializeFromGameProject"')
        hooks = host.index('"STS2Jit", "STS2Jit.Entry", "Start"')
        self.assertLess(initialize, hooks)
        self.assertRegex(host, re.compile(r'return result == 0 && start && start\(\) == 0;'))

    def test_installed_assembly_manifest_is_checked_before_mono_uses_it(self):
        host = read("ios/jit/RuntimeHost.mm")
        self.assertIn('std::call_once(installationCheck', host)
        self.assertIn('@"ManagedSha256"', host)
        self.assertIn('@"AssemblySha256"', host)
        self.assertIn('@"ReleaseInfoSha256"', host)
        self.assertIn('HashInstalledFile([managed stringByAppendingPathComponent:name])', host)
        initialize = host.split('static bool InitializeRuntime() {', 1)[1]
        self.assertLess(initialize.index('sts2_installed_game_status()'), initialize.index('coreclr_initialize('))
        self.assertIn('verifiedManagedDirectory', initialize)

    def test_steam_bootstrap_cannot_reuse_its_runtime_to_start_new_game(self):
        host = read("ios/jit/RuntimeHost.mm")
        bootstrap = host.split('int sts2_bootstrap_start()', 1)[1]
        self.assertLess(bootstrap.index('InitializeRuntime()'), bootstrap.index('coreclr_create_delegate('))
        game = host.split('bool godotsharp_game_main_init(', 1)[1]
        self.assertLess(game.index('if (installerRuntime)'), game.index('InitializeRuntime()'))
        gate = read("ios/jit/JitGate.mm")
        self.assertIn('STS2NextStartupAction(', gate)
        self.assertIn('self.bootstrapStarted, self.justInstalled', gate)
        self.assertIn('[self checkInstalledGame]', gate)


if __name__ == "__main__":
    unittest.main()
