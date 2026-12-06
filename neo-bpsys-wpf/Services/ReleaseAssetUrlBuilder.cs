using System;

namespace neo_bpsys_wpf.Services;

/// <summary>集中构造当前仓库 GitHub 与 GitCode Release 附件 URL。</summary>
internal static class ReleaseAssetUrlBuilder
{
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
