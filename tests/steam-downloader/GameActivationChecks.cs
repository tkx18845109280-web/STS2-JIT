using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using STS2MobileIos.Steam.Downloads.Preparation;

internal static class GameActivationChecks
{
    private static void Assert(bool condition, string text)
    {
        if (!condition) throw new Exception(text);
    }

    private static async Task RejectAsync(Func<Task> action, string message)
    {
        try { await action(); }
        catch (InvalidDataException) { return; }
        throw new Exception(message);
    }

    public static async Task RunAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "sts2-activation-" + Guid.NewGuid().ToString("N"));
        string docs = Path.Combine(root, "Documents");
        string staged = Path.Combine(root, "steam");
        ulong manifest = 12345678;
        string installed = Path.Combine(docs, "steam-game-installs", manifest.ToString());
        string prepared = Path.Combine(installed, "StS2.pck");
        Directory.CreateDirectory(Path.Combine(staged, "original"));
        Directory.CreateDirectory(installed);
        try
        {
            File.WriteAllText(Path.Combine(staged, "download-complete.json"), "{}");
            const string releaseJson = "{\"version\":\"fixture-version\",\"commit\":\"synthetic-only\"}";
            File.WriteAllText(Path.Combine(staged, GameActivation.ReleaseInfoFileName), releaseJson);
            File.WriteAllBytes(Path.Combine(staged, "original", "sts2.dll"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(staged, "original", "0Harmony.dll"), [4, 5, 6]);
            File.WriteAllBytes(Path.Combine(staged, "original", "SmartFormat.dll"), [7, 8, 9]);
            File.WriteAllBytes(Path.Combine(staged, "SmartFormat.dll"), [7, 8, 9]);
            File.WriteAllBytes(prepared, [10, 11, 12, 13]);
            void Adapt(string original, string destination)
            {
                Assert(Path.GetFileName(original) == "0Harmony.dll", "Wrong Harmony assembly adapted");
                File.WriteAllBytes(destination, [42, 43]);
            }

            var ready = await GameActivation.ActivateAsync(staged, docs, manifest,
                prepared, CancellationToken.None, Adapt);
            Assert(File.Exists(Path.Combine(docs, "StS2.pck")), "Prepared pack not published");
            Assert(File.Exists(Path.Combine(docs, GameActivation.ReadyFileName)), "Ready marker not published");
            Assert(ready.Manifest == manifest && ready.PackBytes == 4, "Ready marker doesn't identify game");
            Assert(ready.GameVersion == "fixture-version" &&
                File.ReadAllText(Path.Combine(installed, GameActivation.ReleaseInfoFileName)) == releaseJson,
                "Original Steam release metadata was not retained with the install");
            Assert(ready.ReleaseInfoSha256 == Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(releaseJson))) &&
                ready.ManagedSha256.Count == 3 && ready.ManagedSha256["0Harmony.dll"] ==
                Convert.ToHexStringLower(SHA256.HashData(new byte[] { 42, 43 })),
                "Completion marker does not identify release metadata and post-adaptation Harmony bytes");
            Assert(File.ReadAllBytes(Path.Combine(installed, "Managed", "0Harmony.dll"))
                .SequenceEqual(new byte[] { 42, 43 }), "Harmony detour adapter not used");
            Assert(File.ReadAllBytes(Path.Combine(staged, "original", "0Harmony.dll"))
                .SequenceEqual(new byte[] { 4, 5, 6 }), "Steam original Harmony modified");
            Assert(File.Exists(Path.Combine(installed, "Managed", "SmartFormat.dll")),
                "Overlapping Steam assemblies could not be activated");

            // Reusing a completed install must verify actual bytes, even when
            // a corrupted DLL has exactly the same length as the original.
            await GameActivation.ActivateAsync(staged, docs, manifest,
                prepared, CancellationToken.None, (_, _) => throw new Exception("Completed install was adapted again"));
            foreach (var (name, original) in new[]
            {
                ("sts2.dll", new byte[] { 1, 2, 3 }),
                ("0Harmony.dll", new byte[] { 42, 43 }),
                ("SmartFormat.dll", new byte[] { 7, 8, 9 })
            })
            {
                string installedFile = Path.Combine(installed, "Managed", name);
                byte[] corrupted = (byte[])original.Clone();
                corrupted[0] ^= 1;
                File.WriteAllBytes(installedFile, corrupted);
                await RejectAsync(() => GameActivation.ActivateAsync(staged, docs, manifest,
                    prepared, CancellationToken.None, Adapt), "Same-size managed corruption was accepted");
                File.WriteAllBytes(installedFile, original);
            }
            string unexpected = Path.Combine(installed, "Managed", "Unexpected.dll");
            File.WriteAllBytes(unexpected, [99]);
            await RejectAsync(() => GameActivation.ActivateAsync(staged, docs, manifest,
                prepared, CancellationToken.None, Adapt), "An extra unrecorded assembly was accepted");
            File.Delete(unexpected);
            string emptyAssembly = Path.Combine(installed, "Managed", "SmartFormat.dll");
            File.WriteAllBytes(emptyAssembly, []);
            await RejectAsync(() => GameActivation.ActivateAsync(staged, docs, manifest,
                prepared, CancellationToken.None, Adapt), "An empty assembly was accepted");
            File.WriteAllBytes(emptyAssembly, [7, 8, 9]);
            string installedRelease = Path.Combine(installed, GameActivation.ReleaseInfoFileName);
            File.WriteAllText(installedRelease, releaseJson.Replace("fixture-version", "changed-version"));
            await RejectAsync(() => GameActivation.ActivateAsync(staged, docs, manifest,
                prepared, CancellationToken.None, Adapt), "Changed release metadata was accepted");
            File.WriteAllText(installedRelease, releaseJson);

            string marker = Path.Combine(docs, GameActivation.ReadyFileName);
            string validMarker = File.ReadAllText(marker);
            foreach (string invalidMarker in new[]
            {
                "{}", "null", "{\"Manifest\":12345678,\"PackBytes\":4,\"AssemblySha256\":null}",
                JsonSerializer.Serialize(new { ready.Manifest, ready.PackBytes, ready.AssemblySha256 }),
                validMarker.Replace(ready.AssemblySha256, new string('z', 64))
            })
            {
                File.WriteAllText(marker, invalidMarker);
                Assert(await GameActivation.ReadReadyAsync(marker) == null,
                    "Malformed or obsolete completion metadata was accepted");
            }
            File.WriteAllText(marker, validMarker);

            foreach (string invalidName in new[] { ".hidden.dll", new string('a', 177) + ".dll" })
            {
                var invalidNames = new Dictionary<string, string>(ready.ManagedSha256)
                {
                    [invalidName] = ready.AssemblySha256
                };
                File.WriteAllText(marker, JsonSerializer.Serialize(ready with { ManagedSha256 = invalidNames }));
                Assert(await GameActivation.ReadReadyAsync(marker) == null,
                    "A native-incompatible assembly filename was accepted");
            }
            File.WriteAllText(marker, validMarker);

            // A crash after moving the managed directory and pack but before
            // writing the ready marker must resume only when the old bytes match.
            File.Delete(Path.Combine(docs, GameActivation.ReadyFileName));
            File.WriteAllBytes(prepared, [10, 11, 12, 13]);
            await GameActivation.ActivateAsync(staged, docs, manifest,
                prepared, CancellationToken.None, Adapt);
            Assert(File.Exists(Path.Combine(docs, GameActivation.ReadyFileName)),
                "Interrupted activation could not resume");

            File.Delete(Path.Combine(docs, GameActivation.ReadyFileName));
            File.WriteAllBytes(prepared, [55, 56, 57, 58]);
            try
            {
                await GameActivation.ActivateAsync(staged, docs, manifest,
                    prepared, CancellationToken.None, Adapt);
                throw new Exception("Mismatched existing game pack was accepted");
            }
            catch (InvalidOperationException) { }
            Assert(File.ReadAllBytes(Path.Combine(docs, "StS2.pck"))
                .SequenceEqual(new byte[] { 10, 11, 12, 13 }), "Untrusted pack replaced existing game");
            await ReleaseMetadataChecksAsync(root);
            Console.WriteLine("Game activation checks passed: all managed hashes, original release metadata, malformed markers, Harmony adaptation and crash recovery.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task ReleaseMetadataChecksAsync(string root)
    {
        int index = 0;
        foreach (string release in new[] { "[]", "null", "{}", "{",
                     "{\"version\":\"a\",\"version\":\"b\"}", new string('x', 65 * 1024),
                     "{\"build_id\":123}" })
        {
            string folder = Path.Combine(root, "release-case-" + index++);
            string staged = Path.Combine(folder, "steam");
            string docs = Path.Combine(folder, "Documents");
            string prepared = Path.Combine(docs, "steam-game-installs", "17", "StS2.pck");
            Directory.CreateDirectory(Path.Combine(staged, "original"));
            Directory.CreateDirectory(Path.GetDirectoryName(prepared)!);
            File.WriteAllText(Path.Combine(staged, "download-complete.json"), "{}");
            File.WriteAllText(Path.Combine(staged, GameActivation.ReleaseInfoFileName), release);
            File.WriteAllBytes(Path.Combine(staged, "original", "sts2.dll"), [1]);
            File.WriteAllBytes(Path.Combine(staged, "original", "0Harmony.dll"), [2]);
            File.WriteAllBytes(prepared, [3]);
            if (release.Contains("build_id"))
            {
                var result = await GameActivation.ActivateAsync(staged, docs, 17,
                    prepared, CancellationToken.None, (_, destination) => File.WriteAllBytes(destination, [4]));
                Assert(result.GameVersion is null, "An unknown release schema invented a supported game version");
            }
            else
            {
                await RejectAsync(() => GameActivation.ActivateAsync(staged, docs, 17,
                    prepared, CancellationToken.None), "Malformed release metadata was accepted");
                Assert(!File.Exists(Path.Combine(docs, GameActivation.ReadyFileName)) &&
                    !File.Exists(Path.Combine(docs, "StS2.pck")),
                    "Failed metadata validation exposed an active installation");
            }
        }
        // Other release schemas must remain usable metadata, without claiming
        // that their version is known or that the game ABI is supported.
        string source = Path.Combine(root, "alternate-release", "steam");
        Directory.CreateDirectory(Path.Combine(source, "original"));
        File.WriteAllText(Path.Combine(source, "download-complete.json"), "{}");
        File.WriteAllText(Path.Combine(source, GameActivation.ReleaseInfoFileName), "{\"version\":42}");
        File.WriteAllBytes(Path.Combine(source, "original", "sts2.dll"), [1]);
        File.WriteAllBytes(Path.Combine(source, "original", "0Harmony.dll"), [2]);
        string alternateDocs = Path.Combine(root, "alternate-release", "Documents");
        string alternatePack = Path.Combine(alternateDocs, "steam-game-installs", "19", "StS2.pck");
        Directory.CreateDirectory(Path.GetDirectoryName(alternatePack)!);
        File.WriteAllBytes(alternatePack, [3]);
        var alternate = await GameActivation.ActivateAsync(source, alternateDocs, 19,
            alternatePack, CancellationToken.None, (_, destination) => File.WriteAllBytes(destination, [4]));
        Assert(alternate.GameVersion is null, "An unrecognized version field was interpreted as a supported version");
    }
}
