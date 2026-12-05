using System;
using System.Collections.Generic;
using neo_bpsys_wpf.Helpers;

namespace neo_bpsys_wpf.Services;

internal sealed record AppUpdateAssetSource(string Label, string InstallerUrl, string Sha256Url, string Identity);

/// <summary>为应用更新构造同一 Release tag 下的 GitCode、GitHub 与镜像附件线路。</summary>
internal static class AppUpdateAssetSourceRouter
{
    private const string InstallerFileName = "neo-bpsys-wpf_Installer.exe";
    private const string InstallerSha256FileName = InstallerFileName + ".sha256";

    internal static IReadOnlyList<AppUpdateAssetSource> BuildCandidates(
        string tag,
        string? preferredMirror,
        string cultureName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);

        var githubInstaller = ReleaseAssetUrlBuilder.GitHub(tag, InstallerFileName);
        var githubSha256 = ReleaseAssetUrlBuilder.GitHub(tag, InstallerSha256FileName);
        var gitCodeInstaller = ReleaseAssetUrlBuilder.GitCode(tag, InstallerFileName);
        var gitCodeSha256 = ReleaseAssetUrlBuilder.GitCode(tag, InstallerSha256FileName);
        var sources = new List<AppUpdateAssetSource>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var simplifiedChinese = IsSimplifiedChinese(cultureName);

        void Add(string label, string installerUrl, string sha256Url)
        {
            var identity = installerUrl + "\n" + sha256Url;
            if (seen.Add(identity))
                sources.Add(new AppUpdateAssetSource(label, installerUrl, sha256Url, identity));
        }

        void AddPreferredMirror()
        {
            if (!TryBuildProxyUrl(preferredMirror, githubInstaller, githubSha256, out var installerUrl, out var sha256Url))
                return;
            Add("user GitHub proxy", installerUrl, sha256Url);
        }

        if (simplifiedChinese)
        {
            Add("GitCode", gitCodeInstaller, gitCodeSha256);
            AddPreferredMirror();
            Add("GitHub", githubInstaller, githubSha256);
        }
        else
        {
            // Preserve the existing app updater's selected-mirror preference where it is enabled.
            AddPreferredMirror();
            Add("GitHub", githubInstaller, githubSha256);
            Add("GitCode", gitCodeInstaller, gitCodeSha256);
        }

        return sources;
    }

    private static bool TryBuildProxyUrl(
        string? mirror,
        string githubInstaller,
        string githubSha256,
        out string installerUrl,
        out string sha256Url)
    {
        installerUrl = string.Empty;
        sha256Url = string.Empty;
        if (string.IsNullOrWhiteSpace(mirror) || !Uri.TryCreate(mirror, UriKind.Absolute, out var mirrorUri) ||
            mirrorUri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(mirrorUri.UserInfo) ||
            !string.IsNullOrEmpty(mirrorUri.Query) || !string.IsNullOrEmpty(mirrorUri.Fragment))
            return false;

        var prefix = mirror.TrimEnd('/') + "/";
        installerUrl = prefix + githubInstaller;
        sha256Url = prefix + githubSha256;
        return true;
    }

    private static bool IsSimplifiedChinese(string cultureName) =>
        cultureName.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) ||
        cultureName.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase) ||
        cultureName.StartsWith("zh-Hans-", StringComparison.OrdinalIgnoreCase) ||
        cultureName.Equals("zh-CHS", StringComparison.OrdinalIgnoreCase) ||
        cultureName.Equals("zh-SG", StringComparison.OrdinalIgnoreCase) ||
        cultureName.Equals("zh-MY", StringComparison.OrdinalIgnoreCase);
}
