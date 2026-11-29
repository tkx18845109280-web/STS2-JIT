using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace STS2MobileIos.Steam.Downloads.Preparation;

/// <summary>
/// Publishes a completely prepared, Steam-verified game to the native startup
/// gate. The ready marker is always the final write; neither an interrupted
/// download nor an interrupted preparation can be mistaken for an installation.
/// Game/code assets are not loaded by this class.
/// </summary>
public static class GameActivation
{
    public const string ReadyFileName = "StS2.ready.json";
    public const string ReleaseInfoFileName = "release_info.json";
    private const int MaxReleaseInfoBytes = 64 * 1024;
    private const int MaxReadyBytes = 1024 * 1024;
    public sealed record Ready(ulong Manifest, long PackBytes, string AssemblySha256,
        Dictionary<string, string> ManagedSha256, string ReleaseInfoSha256, string? GameVersion);

    public static async Task<Ready> ActivateAsync(string staging, string documents, ulong manifest,
        string preparedPack, CancellationToken cancellation, Action<string, string>? adaptHarmony = null)
    {
        if (manifest == 0) throw new InvalidDataException("Steam returned an invalid game manifest.");
        documents = Path.GetFullPath(documents);
        string manifestString = manifest.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string install = Path.Combine(documents, "steam-game-installs", manifestString);
        string installedManaged = Path.Combine(install, "Managed");
        string installedRelease = Path.Combine(install, ReleaseInfoFileName);
        string targetPack = Path.Combine(documents, "StS2.pck");
        string marker = Path.Combine(documents, ReadyFileName);

        // An update/switch requires a separate transaction with rollback;
        // first-launch setup must never replace a working existing game.
        if (File.Exists(marker))
        {
            Ready existing = await ReadReadyAsync(marker, cancellation).ConfigureAwait(false)
                ?? throw new InvalidDataException("The existing game marker is incomplete, outdated or damaged.");
            if (existing.Manifest != manifest)
                throw new InvalidOperationException("A different game build is already installed. Updating is not yet supported.");
            if (!IsRegularFile(targetPack) || new FileInfo(targetPack).Length != existing.PackBytes)
                throw new InvalidDataException("The installed game pack does not match its completion marker.");
            await VerifyManagedAsync(installedManaged, existing, cancellation).ConfigureAwait(false);
            var release = await ReadReleaseInfoAsync(installedRelease, cancellation).ConfigureAwait(false);
            if (!HashEquals(release.Hash, existing.ReleaseInfoSha256) || release.Version != existing.GameVersion)
                throw new InvalidDataException("The installed release metadata does not match its completion marker.");
            return existing;
        }
        if (!File.Exists(Path.Combine(staging, "download-complete.json")))
            throw new InvalidDataException("Steam did not verify the downloaded depot.");
        var releaseInfo = await ReadReleaseInfoAsync(Path.Combine(staging, ReleaseInfoFileName),
            cancellation).ConfigureAwait(false);
        string assembly = Path.Combine(staging, "original", "sts2.dll");
        if (!IsRegularFile(assembly) || !IsRegularFile(preparedPack))
            throw new FileNotFoundException("The downloaded game is not fully prepared.");
        string expectedPrepared = Path.Combine(install, "StS2.pck");
        if (!string.Equals(Path.GetFullPath(preparedPack), Path.GetFullPath(expectedPrepared),
                StringComparison.Ordinal))
            throw new InvalidDataException("Prepared game pack was not in its manifest-specific staging folder.");
        // A prior launch may have crashed after publishing the pack but
        // before the marker. In that case the previous pack is accepted only
        // when it hashes exactly like this verified preparation. Unrelated
        // user-provided packs are never silently replaced.
        bool priorPack = File.Exists(targetPack);
        if (priorPack && !await IdenticalAsync(targetPack, preparedPack, cancellation).ConfigureAwait(false))
            throw new InvalidOperationException("Unmarked game content already exists. Back it up before installing.");

        // Build the managed directory without exposing an incomplete set to Mono.
        Directory.CreateDirectory(install);
        string managedTmp = Path.Combine(install, "Managed.preparing");
        if (Directory.Exists(managedTmp)) Directory.Delete(managedTmp, recursive: true);
        Directory.CreateDirectory(managedTmp);
        try
        {
            foreach (string directory in new[] { Path.Combine(staging, "original"), staging })
            {
                foreach (string source in ManagedFiles(directory))
                {
                    cancellation.ThrowIfCancellationRequested();
                    string file = Path.GetFileName(source);
                    if (!IsAssemblyName(file) || !IsRegularFile(source))
                        throw new InvalidDataException("The depot contains an invalid assembly name.");
                    string target = Path.Combine(managedTmp, file);
                    // The Steam layout stores a few DLLs both in its managed
                    // directory and as separately requested top-level files.
                    // They must be byte-identical; never let duplicate names
                    // silently shadow a different assembly.
                    byte[] hash = await HashFileAsync(source, cancellation).ConfigureAwait(false);
                    if (!File.Exists(target))
                        File.Copy(source, target, overwrite: false);
                    byte[] copied = await HashFileAsync(target, cancellation).ConfigureAwait(false);
                    if (!hash.AsSpan().SequenceEqual(copied))
                        throw new InvalidDataException("Two Steam game assemblies share a name but have different contents.");
                }
            }

            if (!File.Exists(Path.Combine(managedTmp, "sts2.dll")) ||
                !File.Exists(Path.Combine(managedTmp, "0Harmony.dll")))
                throw new InvalidDataException("The Steam depot is missing required game or Harmony code.");
            // This is the critical runtime-Harmony step: patch the downloaded
            // game-matched Harmony copy to use sts2_jit_patch, while retaining
            // the untouched Steam original in the depot staging folder.
            adaptHarmony?.Invoke(Path.Combine(staging, "original", "0Harmony.dll"),
                Path.Combine(managedTmp, "0Harmony.dll"));
            // Include the adapted Harmony bytes, rather than its Steam input,
            // so subsequent launches can check exactly what Mono will load.
            Dictionary<string, string> managedHashes = await HashManagedAsync(managedTmp, cancellation)
                .ConfigureAwait(false);
            string assemblyHash = Convert.ToHexStringLower(await HashFileAsync(assembly, cancellation)
                .ConfigureAwait(false));
            if (!HashEquals(managedHashes["sts2.dll"], assemblyHash))
                throw new InvalidDataException("The game assembly changed during preparation.");
            var ready = new Ready(manifest, new FileInfo(preparedPack).Length,
                assemblyHash, managedHashes, releaseInfo.Hash, releaseInfo.Version);
            if (Directory.Exists(installedManaged))
            {
                // Resume a crash between directory publication and the ready
                // marker. Only reuse the directory when every file, including
                // rewritten Harmony, is byte-for-byte identical.
                await VerifyManagedAsync(installedManaged, ready, cancellation).ConfigureAwait(false);
            }
            else Directory.Move(managedTmp, installedManaged);
            cancellation.ThrowIfCancellationRequested();

            // Keep Steam's complete original metadata beside the installed
            // Managed directory. The version is informational, not a claim
            // that an untested public Steam build is supported.
            if (File.Exists(installedRelease))
            {
                var priorRelease = await ReadReleaseInfoAsync(installedRelease, cancellation).ConfigureAwait(false);
                if (!HashEquals(priorRelease.Hash, releaseInfo.Hash))
                    throw new InvalidDataException("Uncommitted release metadata differs; manual recovery required.");
            }
            else
            {
                string releaseTmp = installedRelease + ".preparing";
                try
                {
                    await File.WriteAllBytesAsync(releaseTmp, releaseInfo.Bytes, cancellation).ConfigureAwait(false);
                    File.Move(releaseTmp, installedRelease, overwrite: false);
                }
                finally { if (File.Exists(releaseTmp)) File.Delete(releaseTmp); }
            }
            // A same-filesystem atomic rename exposes a complete PCK. If an
            // interrupted previous activation already published these exact
            // bytes, leave them in place; only now publish the ready marker.
            if (!priorPack) File.Move(preparedPack, targetPack, overwrite: false);
            string metadataTmp = marker + ".preparing";
            await File.WriteAllTextAsync(metadataTmp, JsonSerializer.Serialize(ready), cancellation).ConfigureAwait(false);
            File.Move(metadataTmp, marker, overwrite: false);
            return ready;
        }
        finally
        {
            if (Directory.Exists(managedTmp)) Directory.Delete(managedTmp, recursive: true);
        }
    }

    private static async Task<byte[]> HashFileAsync(string path, CancellationToken cancellation)
    {
        await using var stream = File.OpenRead(path);
        return await SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(false);
    }

    private static bool HashEquals(string? left, string? right) =>
        IsSha256(left) && IsSha256(right) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool IsSha256(string? value) => value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    private static bool IsAssemblyName(string name) => name.Length is > 4 and <= 180 &&
        Encoding.UTF8.GetByteCount(name) <= 180 && !name.StartsWith('.') &&
        name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && name == name.Trim() &&
        !name.Contains('/') && !name.Contains('\\') && !name.Contains(':') && !name.Any(char.IsControl);

    private static bool IsRegularFile(string path) => File.Exists(path) &&
        (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;

    private static IEnumerable<string> ManagedFiles(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
            .Where(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));

    private static async Task<Dictionary<string, string>> HashManagedAsync(string directory,
        CancellationToken cancellation)
    {
        if (!Directory.Exists(directory) ||
            (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The installed managed directory is missing or invalid.");
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.TopDirectoryOnly)
                     .Where(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            string name = Path.GetFileName(path);
            if (!IsAssemblyName(name) || !IsRegularFile(path) || new FileInfo(path).Length == 0 ||
                !names.Add(name) || hashes.Count >= 4096)
                throw new InvalidDataException("The managed directory contains invalid or ambiguous assembly files.");
            hashes.Add(name, Convert.ToHexStringLower(await HashFileAsync(path, cancellation).ConfigureAwait(false)));
        }
        return hashes;
    }

    private static async Task VerifyManagedAsync(string directory, Ready ready, CancellationToken cancellation)
    {
        Dictionary<string, string> actual = await HashManagedAsync(directory, cancellation).ConfigureAwait(false);
        if (actual.Count != ready.ManagedSha256.Count ||
            actual.Any(file => !ready.ManagedSha256.TryGetValue(file.Key, out string? expected) ||
                !HashEquals(file.Value, expected)) ||
            !actual.TryGetValue("sts2.dll", out string? gameHash) || !HashEquals(gameHash, ready.AssemblySha256))
            throw new InvalidDataException("The installed managed assemblies do not match their completion marker.");
    }

    private static bool IsVersion(string? version) => version is { Length: > 0 and <= 128 } &&
        version == version.Trim() && !version.Any(char.IsControl);

    private static async Task<(byte[] Bytes, string Hash, string? Version)> ReadReleaseInfoAsync(
        string path, CancellationToken cancellation)
    {
        if (!IsRegularFile(path) || new FileInfo(path).Length is < 1 or > MaxReleaseInfoBytes)
            throw new InvalidDataException("Game release metadata is missing or too large.");
        byte[] bytes = await File.ReadAllBytesAsync(path, cancellation).ConfigureAwait(false);
        if (bytes.Length is < 1 or > MaxReleaseInfoBytes)
            throw new InvalidDataException("Game release metadata changed while being read.");
        try
        {
            int offset = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
            using var json = JsonDocument.Parse(bytes.AsMemory(offset), new JsonDocumentOptions { MaxDepth = 16 });
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.EnumerateObject().Any())
                throw new InvalidDataException("Game release metadata is not a nonempty JSON object.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in json.RootElement.EnumerateObject())
                if (!names.Add(property.Name))
                    throw new InvalidDataException("Game release metadata contains duplicate fields.");
            string? version = null;
            // The current game's complete release schema has not been
            // independently verified here. Recognize a safe string version
            // for diagnostics, but retain other valid schemas without
            // guessing a version or introducing a compatibility whitelist.
            if (json.RootElement.TryGetProperty("version", out var value) &&
                value.ValueKind == JsonValueKind.String && IsVersion(value.GetString()))
                version = value.GetString();
            return (bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)), version);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Game release metadata is malformed JSON.", error);
        }
    }

    private static async Task<bool> IdenticalAsync(string left, string right, CancellationToken cancellation)
    {
        if (new FileInfo(left).Length != new FileInfo(right).Length) return false;
        byte[] a = await HashFileAsync(left, cancellation).ConfigureAwait(false);
        byte[] b = await HashFileAsync(right, cancellation).ConfigureAwait(false);
        return a.AsSpan().SequenceEqual(b);
    }

    public static async Task<Ready?> ReadReadyAsync(string path, CancellationToken cancellation = default)
    {
        if (!IsRegularFile(path) || new FileInfo(path).Length is < 1 or > MaxReadyBytes) return null;
        try
        {
            await using var input = File.OpenRead(path);
            var receipt = await JsonSerializer.DeserializeAsync<Ready>(input, cancellationToken: cancellation)
                .ConfigureAwait(false);
            return receipt is { Manifest: > 0, PackBytes: > 0, ManagedSha256.Count: > 0 and <= 4096 } &&
                IsSha256(receipt.AssemblySha256) && IsSha256(receipt.ReleaseInfoSha256) &&
                (receipt.GameVersion is null || IsVersion(receipt.GameVersion)) &&
                receipt.ManagedSha256.All(pair => IsAssemblyName(pair.Key) && IsSha256(pair.Value)) &&
                receipt.ManagedSha256.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() == receipt.ManagedSha256.Count &&
                receipt.ManagedSha256.TryGetValue("sts2.dll", out string? hash) && HashEquals(hash, receipt.AssemblySha256) &&
                receipt.ManagedSha256.ContainsKey("0Harmony.dll") ? receipt : null;
        }
        catch (Exception error) when (error is JsonException or IOException or NotSupportedException)
        {
            return null;
        }
    }
}
