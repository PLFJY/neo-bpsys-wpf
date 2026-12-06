using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace neo_bpsys_wpf.Services;

internal sealed class ReleaseAssetsManifest
{
    public int SchemaVersion { get; set; }
    public string Tag { get; set; } = string.Empty;
    public string ProductVersion { get; set; } = string.Empty;
    public string SourceCommit { get; set; } = string.Empty;
    public string BuildMeta { get; set; } = string.Empty;
    public string ModuleVersion { get; set; } = string.Empty;
    public int RuntimeAbiVersion { get; set; }
    public string SmartBpInputSha256 { get; set; } = string.Empty;
    public List<ReleaseAssetDigest> Assets { get; set; } = [];
}

internal sealed class ReleaseAssetDigest
{
    public string Name { get; set; } = string.Empty;
    public long Size { get; set; }
    public string Sha256 { get; set; } = string.Empty;
}

internal static class ReleaseAssetSignatureService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    internal static ReleaseAssetsManifest Verify(ReadOnlySpan<byte> manifestBytes, string signatureText, string expectedTag)
    {
        if (manifestBytes.IsEmpty || manifestBytes.Length > 8 * 1024 * 1024)
            throw new InvalidDataException("The signed release manifest is empty or exceeds 8 MiB.");

        VerifySignature(manifestBytes, signatureText);

        var manifest = JsonSerializer.Deserialize<ReleaseAssetsManifest>(manifestBytes, JsonOptions)
            ?? throw new InvalidDataException("The signed release manifest is empty.");
        if (manifest.SchemaVersion != 1 || !string.Equals(manifest.Tag, expectedTag, StringComparison.Ordinal)
            || !string.Equals(manifest.Tag, manifest.ProductVersion, StringComparison.Ordinal))
            throw new InvalidDataException("The signed release manifest does not match the requested release tag or product version.");
        if (string.IsNullOrWhiteSpace(manifest.Tag) || string.IsNullOrWhiteSpace(manifest.ProductVersion)
            || string.IsNullOrWhiteSpace(manifest.SourceCommit) || manifest.SourceCommit.Length != 40
            || manifest.SourceCommit.Any(character => !Uri.IsHexDigit(character))
            || !Version.TryParse(RemoveTagMetadata(manifest.ProductVersion), out _)
            || !string.Equals(manifest.BuildMeta, manifest.SourceCommit[..7], StringComparison.OrdinalIgnoreCase)
            || manifest.RuntimeAbiVersion <= 0
            || !IsSha256(manifest.SmartBpInputSha256)
            || manifest.Assets is null or { Count: 0 } or { Count: > 32 })
            throw new InvalidDataException("The signed release manifest contains invalid source or version metadata.");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in manifest.Assets)
        {
            if (asset is null || !IsSafeAssetName(asset.Name) || asset.Size <= 0 || !IsSha256(asset.Sha256) || !names.Add(asset.Name))
                throw new InvalidDataException("The signed release manifest contains an invalid or duplicate asset record.");
        }
        return manifest;
    }

    internal static void VerifySignature(ReadOnlySpan<byte> content, string signatureText)
    {
        if (content.IsEmpty || content.Length > 8 * 1024 * 1024)
            throw new InvalidDataException("The signed content is empty or exceeds 8 MiB.");

        byte[] signature;
        try { signature = Convert.FromBase64String(signatureText.Trim()); }
        catch (FormatException ex) { throw new InvalidDataException("The signed release manifest signature is not valid Base64.", ex); }

        using var verifier = ECDsa.Create();
        using var keyStream = typeof(ReleaseAssetSignatureService).Assembly.GetManifestResourceStream(
            "neo_bpsys_wpf.Services.SmartBpModule.SmartBpReleaseSigningPublicKey.pem")
            ?? throw new InvalidOperationException("The pinned release signing public key resource is missing.");
        using var keyReader = new StreamReader(keyStream);
        verifier.ImportFromPem(keyReader.ReadToEnd());
        if (!verifier.VerifyData(content, signature, HashAlgorithmName.SHA256))
            throw new InvalidDataException("The release manifest signature does not match the pinned publisher key.");
    }

    internal static ReleaseAssetDigest RequireAsset(ReleaseAssetsManifest manifest, string name) =>
        manifest.Assets.FirstOrDefault(asset => string.Equals(asset.Name, name, StringComparison.Ordinal))
        ?? throw new InvalidDataException($"The signed release manifest does not contain '{name}'.");

    internal static bool IsSafeAssetName(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value == Path.GetFileName(value)
        && value is not "." and not ".." && !value.Contains('/') && !value.Contains('\\');

    internal static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    internal static string RemoveTagMetadata(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var plus = value.IndexOf('+');
        var withoutMetadata = plus < 0 ? value : value[..plus];
        var hyphen = withoutMetadata.IndexOf('-');
        if (hyphen >= 0) withoutMetadata = withoutMetadata[..hyphen];
        return withoutMetadata.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? withoutMetadata[1..] : withoutMetadata;
    }
}
