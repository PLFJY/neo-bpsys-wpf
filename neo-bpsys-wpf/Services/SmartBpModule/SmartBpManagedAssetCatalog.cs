using System.IO;
using System.Reflection;
using System.Text.Json;

namespace neo_bpsys_wpf.Services.SmartBpModule;

/// <summary>SmartBP 模块可变持久化目录的唯一运行时分类来源。</summary>
public static class SmartBpManagedAssetCatalog
{
    private const string ResourceName = "neo_bpsys_wpf.SmartBpManagedAssets.json";
    private static readonly IReadOnlyList<string> Paths = LoadPaths();

    /// <summary>获取由模块运行时、用户模型、缓存或诊断日志管理的相对目录。</summary>
    public static IReadOnlyList<string> RootPaths => Paths;

    /// <summary>判断相对文件路径是否位于已登记的可变资产目录中。</summary>
    /// <param name="relativePath">相对于模块根目录的文件路径。</param>
    /// <returns>路径属于已登记可变目录时返回 <see langword="true"/>。</returns>
    public static bool IsManagedAssetPath(string relativePath) => Paths.Any(root =>
        relativePath.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        relativePath.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<string> LoadPaths()
    {
        using var stream = typeof(SmartBpManagedAssetCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Missing embedded SmartBP asset catalog resource: {ResourceName}");
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 1)
            throw new InvalidDataException("Unsupported SmartBP managed asset catalog version.");

        var paths = root.GetProperty("managedAssetRoots").EnumerateArray()
            .Select(item => item.GetProperty("path").GetString())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
            .ToArray();
        if (paths.Length == 0 || paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length ||
            paths.Any(path => path.Contains('\\') || path.Contains(':') || path.StartsWith('/') ||
                              path.Split('/').Any(segment => segment is "" or "." or "..")))
            throw new InvalidDataException("SmartBP managed asset catalog contains invalid or duplicate paths.");
        return Array.AsReadOnly(paths);
    }
}
