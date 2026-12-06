using System.IO;
using System.IO.Compression;
using System.Text.Json;
using neo_bpsys_wpf.Core;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>
/// 3D 功能开关与独立模型安装包管理。模型安装到本机组件目录，不随主程序发布。
/// </summary>
public sealed class Scene3DModelPackageService
{
    public const string PackageFormat = "neo-bpsys-wpf.scene3d-models";
    public const int PackageFormatVersion = 1;
    public const string PackageManifestName = "scene3d-package.json";

    private const string DefaultSceneRelativePath = "Resources/Scene/cjnew/scene.wpfmesh";
    private const string CharacterManifestRelativePath = "Resources/Models/manifest.json";
    private const long MaxPackageUncompressedBytes = 8L * 1024 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private static string SettingsPath { get; } =
        Path.Combine(AppConstants.AppDataPath, "Scene3D", "feature.json");

    public static string InstallRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        AppConstants.AppName,
        "Components",
        "Scene3DModels");

    public static string SceneRoot => Path.Combine(InstallRoot, "Resources", "Scene");
    public static string CharacterModelsRoot => Path.Combine(InstallRoot, "Resources", "Models");
    public static string DefaultScenePath => Path.Combine(InstallRoot, DefaultSceneRelativePath.Replace('/', Path.DirectorySeparatorChar));
    public static string CharacterManifestPath => Path.Combine(InstallRoot, CharacterManifestRelativePath.Replace('/', Path.DirectorySeparatorChar));

    public bool IsEnabled { get; private set; }
    public bool IsInstalled => File.Exists(DefaultScenePath) && File.Exists(CharacterManifestPath);
    public bool IsReady => IsEnabled && IsInstalled;
    public string? InstalledPackageVersion { get; private set; }

    public Scene3DModelPackageService()
    {
        LoadSettings();
        InstalledPackageVersion = ReadInstalledManifest()?.PackageVersion;
    }

    public void SetEnabled(bool enabled)
    {
        if (IsEnabled == enabled) return;
        IsEnabled = enabled;
        SaveSettings();
    }

    /// <summary>校验并安装 .pvg3d/.zip 模型包，成功前不会替换现有可用安装。</summary>
    public async Task ImportAsync(string packagePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath))
            throw new FileNotFoundException("模型安装包不存在。", packagePath);

        await Task.Run(() => ImportCore(packagePath, cancellationToken), cancellationToken);
        InstalledPackageVersion = ReadInstalledManifest()?.PackageVersion;
    }

    private static void ImportCore(string packagePath, CancellationToken cancellationToken)
    {
        string staging = InstallRoot + ".installing-" + Guid.NewGuid().ToString("N");
        string? backup = null;
        try
        {
            using (var archive = ZipFile.OpenRead(packagePath))
            {
                var entries = archive.Entries
                    .Where(entry => !string.IsNullOrEmpty(entry.Name))
                    .Select(entry => new PackageEntry(entry, NormalizeEntryName(entry.FullName)))
                    .ToList();

                var manifestEntry = entries.FirstOrDefault(entry => entry.NormalizedName == PackageManifestName)
                    ?? throw new InvalidDataException("安装包缺少 scene3d-package.json 清单。");
                if (manifestEntry.Entry.Length > 64 * 1024)
                    throw new InvalidDataException("模型安装包清单过大。");

                PackageManifest manifest;
                using (var stream = manifestEntry.Entry.Open())
                    manifest = JsonSerializer.Deserialize<PackageManifest>(stream, JsonOptions)
                        ?? throw new InvalidDataException("模型安装包清单为空。");

                if (!string.Equals(manifest.Format, PackageFormat, StringComparison.Ordinal))
                    throw new InvalidDataException("这不是有效的 3D 模型安装包。");
                if (manifest.FormatVersion != PackageFormatVersion)
                    throw new InvalidDataException($"不支持的模型包版本：{manifest.FormatVersion}。");

                var requiredPaths = new[] { DefaultSceneRelativePath, CharacterManifestRelativePath };
                foreach (var required in requiredPaths)
                    if (entries.All(entry => !string.Equals(entry.NormalizedName, required, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException($"模型安装包缺少必需文件：{required}");

                long totalBytes = 0;
                foreach (var item in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ValidateEntryPath(item.NormalizedName);
                    totalBytes = checked(totalBytes + item.Entry.Length);
                    if (totalBytes > MaxPackageUncompressedBytes)
                        throw new InvalidDataException("模型安装包解压后的体积超过限制。");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(InstallRoot)!);
                Directory.CreateDirectory(staging);
                foreach (var item in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var destination = Path.GetFullPath(Path.Combine(
                        staging,
                        item.NormalizedName.Replace('/', Path.DirectorySeparatorChar)));
                    if (!destination.StartsWith(staging + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("模型安装包包含无效路径。");
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    item.Entry.ExtractToFile(destination, overwrite: false);
                }
            }

            if (Directory.Exists(InstallRoot))
            {
                backup = InstallRoot + ".backup-" + Guid.NewGuid().ToString("N");
                Directory.Move(InstallRoot, backup);
            }

            Directory.Move(staging, InstallRoot);
            if (backup != null && Directory.Exists(backup))
                Directory.Delete(backup, recursive: true);
        }
        catch
        {
            if (!Directory.Exists(InstallRoot) && backup != null && Directory.Exists(backup))
                Directory.Move(backup, InstallRoot);
            throw;
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static string NormalizeEntryName(string name) => name.Replace('\\', '/').TrimStart('/');

    private static void ValidateEntryPath(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains(':') ||
            name.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(segment => segment == ".."))
            throw new InvalidDataException("模型安装包包含不安全的路径。");

        if (name == PackageManifestName) return;
        if (!name.StartsWith("Resources/Scene/", StringComparison.OrdinalIgnoreCase) &&
            !name.StartsWith("Resources/Models/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"模型安装包包含不允许的内容：{name}");
    }

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            var state = JsonSerializer.Deserialize<FeatureState>(File.ReadAllText(SettingsPath), JsonOptions);
            IsEnabled = state?.Enabled ?? false;
        }
        catch
        {
            IsEnabled = false;
        }
    }

    private void SaveSettings()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new FeatureState { Enabled = IsEnabled }, JsonOptions));
    }

    private static PackageManifest? ReadInstalledManifest()
    {
        try
        {
            var path = Path.Combine(InstallRoot, PackageManifestName);
            return File.Exists(path)
                ? JsonSerializer.Deserialize<PackageManifest>(File.ReadAllText(path), JsonOptions)
                : null;
        }
        catch
        {
            return null;
        }
    }

    private sealed record PackageEntry(ZipArchiveEntry Entry, string NormalizedName);

    private sealed class FeatureState
    {
        public bool Enabled { get; set; }
    }

    private sealed class PackageManifest
    {
        public string Format { get; set; } = "";
        public int FormatVersion { get; set; }
        public string PackageVersion { get; set; } = "";
    }
}
