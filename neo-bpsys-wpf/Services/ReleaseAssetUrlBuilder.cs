using System;
using System.Collections.Generic;
using neo_bpsys_wpf.Helpers;

namespace neo_bpsys_wpf.Services;

/// <summary>集中构造当前仓库 GitHub 与 GitCode Release 附件 URL。</summary>
internal static class ReleaseAssetUrlBuilder
{
    internal const string GitCodeSource = "gitcode";
    internal const string GitHubSource = "github";
    internal const string MirrorSource = "mirror";

    internal sealed record AppUpdateAssetSource(string Label, string InstallerUrl, string Sha256Url, string Identity);
    internal sealed record ReleaseAssetCandidate(string Label, string Url, string SourceIdentity);

    internal static IReadOnlyList<AppUpdateAssetSource> BuildAppUpdateCandidates(
        string tag,
        string? preferredMirror,
        string cultureName,
        string? preferredSource = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        const string installer = "neo-bpsys-wpf_Installer.exe";
        var sources = new List<AppUpdateAssetSource>();
        var installerSources = BuildReleaseAssetCandidates(tag, installer, preferredMirror, cultureName, preferredSource);
        var hashSources = BuildReleaseAssetCandidates(tag, installer + ".sha256", preferredMirror, cultureName, preferredSource)
            .ToDictionary(source => source.SourceIdentity, StringComparer.OrdinalIgnoreCase);
        foreach (var source in installerSources)
        {
            if (!hashSources.TryGetValue(source.SourceIdentity, out var hashSource))
                continue;
            var identity = source.Url + "\n" + hashSource.Url;
            if (!sources.Any(existing => string.Equals(existing.Identity, identity, StringComparison.OrdinalIgnoreCase)))
                sources.Add(new AppUpdateAssetSource(source.Label, source.Url, hashSource.Url, identity));
        }
        return sources;
    }

    internal static IReadOnlyList<ReleaseAssetCandidate> BuildReleaseAssetCandidates(
        string tag,
        string fileName,
        string? preferredMirror,
        string cultureName,
        string? preferredSource = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        var sources = new List<ReleaseAssetCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string label, string sourceIdentity, string url)
        {
            if (seen.Add(url)) sources.Add(new ReleaseAssetCandidate(label, url, sourceIdentity));
        }

        var github = GitHub(tag, fileName);
        var gitCode = GitCode(tag, fileName);
        var mirror = TryBuildMirror(preferredMirror, github);
        var simplified = IsSimplifiedChinese(cultureName);
        var selectedSource = preferredSource?.Trim().ToLowerInvariant();
        switch (selectedSource)
        {
            case GitCodeSource:
                Add("GitCode", GitCodeSource, gitCode);
                AddUserMirror();
                Add("GitHub", GitHubSource, github);
                break;
            case GitHubSource:
                Add("GitHub", GitHubSource, github);
                AddUserMirror();
                Add("GitCode", GitCodeSource, gitCode);
                break;
            case MirrorSource when mirror is not null:
                Add("user GitHub proxy", "user:" + preferredMirror, mirror);
                AddLocalizedDirectSources();
                break;
            default:
                AddDefaultSources();
                break;
        }

        void AddUserMirror()
        {
            if (mirror is not null) Add("user GitHub proxy", "user:" + preferredMirror, mirror);
        }

        void AddDefaultSources()
        {
            if (simplified)
            {
                Add("GitCode", GitCodeSource, gitCode);
                AddUserMirror();
                Add("GitHub", GitHubSource, github);
            }
            else
            {
                Add("GitHub", GitHubSource, github);
                AddUserMirror();
                Add("GitCode", GitCodeSource, gitCode);
            }
        }

        void AddLocalizedDirectSources()
        {
            if (simplified)
            {
                Add("GitCode", GitCodeSource, gitCode);
                Add("GitHub", GitHubSource, github);
            }
            else
            {
                Add("GitHub", GitHubSource, github);
                Add("GitCode", GitCodeSource, gitCode);
            }
        }
        foreach (var preset in DownloadMirrorPresets.GhProxyMirrorList)
            if (TryBuildMirror(preset, github) is { } presetUrl)
                Add("preset GitHub proxy", "preset:" + preset, presetUrl);
        return sources;
    }

    internal static bool IsSimplifiedChinese(string cultureName) =>
        cultureName.Equals("zh-CN", StringComparison.OrdinalIgnoreCase)
        || cultureName.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase)
        || cultureName.StartsWith("zh-Hans-", StringComparison.OrdinalIgnoreCase)
        || cultureName.Equals("zh-CHS", StringComparison.OrdinalIgnoreCase)
        || cultureName.Equals("zh-SG", StringComparison.OrdinalIgnoreCase)
        || cultureName.Equals("zh-MY", StringComparison.OrdinalIgnoreCase);

    private static string? TryBuildMirror(string? mirror, string github)
    {
        if (string.IsNullOrWhiteSpace(mirror) || !Uri.TryCreate(mirror, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return null;
        return mirror.TrimEnd('/') + "/" + github;
    }

    private const string GitHubBase = "https://github.com/PLFJY/neo-bpsys-wpf";
    private const string GitCodeBase = "https://gitcode.com/PLFJY/neo-bpsys-wpf";

    internal static string GitHub(string tag, string fileName) =>
        $"{GitHubBase}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(fileName)}";

    internal static string GitCode(string tag, string fileName) =>
        $"{GitCodeBase}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(fileName)}";

    internal static bool IsSameReleaseAsset(string supplied, string expected)
    {
        if (!Uri.TryCreate(supplied, UriKind.Absolute, out var suppliedUri)
            || !Uri.TryCreate(expected, UriKind.Absolute, out var expectedUri)
            || !string.Equals(suppliedUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(suppliedUri.Scheme, expectedUri.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(suppliedUri.Host, expectedUri.Host, StringComparison.OrdinalIgnoreCase)
            || suppliedUri.Port != expectedUri.Port
            || !string.IsNullOrEmpty(suppliedUri.Query)
            || !string.IsNullOrEmpty(suppliedUri.Fragment)
            || !string.IsNullOrEmpty(suppliedUri.UserInfo))
            return false;

        return TryGetNormalizedReleasePath(suppliedUri, out var suppliedSegments)
            && TryGetNormalizedReleasePath(expectedUri, out var expectedSegments)
            && suppliedSegments.SequenceEqual(expectedSegments, StringComparer.Ordinal);
    }

    private static bool TryGetNormalizedReleasePath(Uri uri, out string[] segments)
    {
        segments = [];
        try
        {
            var rawSegments = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped)
                .Split('/', StringSplitOptions.RemoveEmptyEntries);
            var decoded = new string[rawSegments.Length];
            for (var index = 0; index < rawSegments.Length; index++)
            {
                var value = Uri.UnescapeDataString(rawSegments[index]);
                if (value is "." or ".." || value.Contains('/') || value.Contains('\\') || value.Contains('\0'))
                    return false;
                decoded[index] = value;
            }

            if (decoded.Length != 6
                || !string.Equals(decoded[0], "PLFJY", StringComparison.Ordinal)
                || !string.Equals(decoded[1], "neo-bpsys-wpf", StringComparison.Ordinal)
                || !string.Equals(decoded[2], "releases", StringComparison.Ordinal)
                || !string.Equals(decoded[3], "download", StringComparison.Ordinal))
                return false;
            segments = decoded;
            return true;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }
}
