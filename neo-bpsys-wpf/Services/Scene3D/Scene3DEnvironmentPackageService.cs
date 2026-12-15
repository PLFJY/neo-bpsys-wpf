using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Models.Scene3D;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>导入、导出可移植 Scene3D 环境 JSON 及其天空资源。</summary>
public static class Scene3DEnvironmentPackageService
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    /// <summary>读取并验证版本 1 环境包；资源引用必须是包目录内的相对路径。</summary>
    /// <param name="path">环境 JSON 文件路径。</param>
    /// <returns>已验证的环境设置及解析后的受限资源路径。</returns>
    public static ImportedEnvironment Read(string path)
    {
        var file = new FileInfo(Path.GetFullPath(path));
        if (!file.Exists || file.Length is <= 0 or > 2_000_000) throw new InvalidDataException("Environment package is missing or too large.");
        var package = JsonSerializer.Deserialize<EnvironmentPackage>(File.ReadAllText(file.FullName), Options)
            ?? throw new InvalidDataException("Invalid environment package.");
        if (package.Version != 1) throw new InvalidDataException("Unsupported environment package version.");
        if (package.Sky?.Cube is not { Length: 6 }) throw new InvalidDataException("Cube resource list must contain six entries.");
        Scene3DRenderSettingsService.ValidateDraft(package.Rendering);
        Scene3DLightingService.ValidateSettings(package.Lighting);
        Scene3DSkyService.ValidateSettings(package.Sky.ToSettings());
        var root = file.DirectoryName!;
        var countedResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalResourceBytes = 0;
        string? Resolve(string? reference)
        {
            if (reference == null) return null;
            if (string.IsNullOrWhiteSpace(reference) || Path.IsPathRooted(reference) || reference.Contains(':') || reference.Contains('\\'))
                throw new InvalidDataException("Environment resources must use forward-slash relative paths.");
            var full = Path.GetFullPath(Path.Combine(root, reference.Replace('/', Path.DirectorySeparatorChar)));
            var prefix = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Environment resource path escapes its package directory.");
            var asset = new FileInfo(full);
            if (!asset.Exists) return null;
            if (asset.Length is <= 0 or > 268_435_456 || (asset.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Environment resource is missing or exceeds the supported size.");
            if (countedResources.Add(asset.FullName))
            {
                totalResourceBytes = checked(totalResourceBytes + asset.Length);
                if (totalResourceBytes > 536_870_912) throw new InvalidDataException("Environment resources exceed the combined size limit.");
            }
            for (FileSystemInfo? entry = asset.Directory; entry != null; entry = entry is DirectoryInfo dir ? dir.Parent : null)
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Environment resource path contains a reparse point.");
            return full;
        }
        var sky = package.Sky.ToSettings();
        sky.ImagePath = Resolve(package.Sky.Image);
        sky.HdrPath = Resolve(package.Sky.Hdr);
        sky.CubeFaces = package.Sky.Cube.Select(Resolve).ToArray();
        var imageSelected = sky.BackgroundKind is "Image" or "Panorama" || sky.BackgroundKind == null && sky.UseEnvironment && !sky.UseHdrEnvironment && !sky.UseCubeEnvironment;
        if (imageSelected && sky.ImagePath == null)
        {
            sky.BackgroundKind = "Solid";
            sky.UseEnvironment = false;
        }
        else if (imageSelected && sky.ImagePath is { } image) Scene3DSkyService.ValidateImage(image);
        if ((sky.UseHdrEnvironment || sky.ShowHdrBackground || sky.BackgroundKind == "Hdr") && sky.HdrPath is { } hdr) Scene3DSkyService.ValidateHdr(hdr);
        if ((sky.UseHdrEnvironment || sky.ShowHdrBackground || sky.BackgroundKind == "Hdr") && sky.HdrPath == null)
        {
            sky.UseHdrEnvironment = false;
            sky.ShowHdrBackground = false;
            if (sky.BackgroundKind == "Hdr") sky.BackgroundKind = "Solid";
        }
        if ((sky.UseCubeEnvironment || sky.ShowCubeBackground || sky.BackgroundKind == "Cube") && sky.CubeFaces.All(face => face != null))
        {
            var cubeSizes = sky.CubeFaces.Select(face => Scene3DSkyService.ValidateCubeFace(face!)).ToArray();
            if (cubeSizes.Any(size => size != cubeSizes[0])) throw new InvalidDataException("Cube faces must have identical dimensions.");
        }
        if ((sky.UseCubeEnvironment || sky.ShowCubeBackground || sky.BackgroundKind == "Cube") && sky.CubeFaces.Any(face => face == null))
        {
            sky.UseCubeEnvironment = false;
            sky.ShowCubeBackground = false;
            if (sky.BackgroundKind == "Cube") sky.BackgroundKind = "Solid";
            sky.CubeFaces = new string?[6];
        }
        return new(package.Rendering, package.Lighting, sky);
    }

    /// <summary>写出可移植环境 JSON，并将天空图片复制到同级资源目录。</summary>
    /// <param name="path">目标 JSON 文件路径。</param>
    /// <param name="rendering">场景渲染设置。</param>
    /// <param name="lighting">兼容灯光倍率设置。</param>
    /// <param name="sky">场景天空设置。</param>
    public static void Write(string path, Scene3DRenderSettings rendering, Scene3DLightingSettings lighting, Scene3DSkyService.SkySettings sky)
    {
        Scene3DRenderSettingsService.ValidateDraft(rendering);
        Scene3DLightingService.ValidateSettings(lighting);
        Scene3DSkyService.ValidateSettings(sky);
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);
        var assetDirectoryName = Path.GetFileNameWithoutExtension(fullPath) + ".assets-" + Guid.NewGuid().ToString("N");
        var assetDirectory = Path.Combine(directory, assetDirectoryName);
        Directory.CreateDirectory(assetDirectory);
        var package = new EnvironmentPackage { Rendering = rendering, Lighting = lighting, Sky = PortableSky.From(sky) };
        var assetIndex = 0;
        long totalResourceBytes = 0;
        string? Copy(string? source, bool hdr = false, bool cubeFace = false)
        {
            if (source == null) return null;
            var file = new FileInfo(Path.GetFullPath(source));
            if (!file.Exists || file.Length is <= 0 or > 268_435_456 || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Sky resource is missing or exceeds the supported size.");
            totalResourceBytes = checked(totalResourceBytes + file.Length);
            if (totalResourceBytes > 536_870_912) throw new InvalidDataException("Environment resources exceed the combined size limit.");
            var managedRoot = Path.GetFullPath(Path.Combine(AppConstants.AppDataPath, "Scene3D", "SkyAssets")) + Path.DirectorySeparatorChar;
            if (!file.FullName.StartsWith(managedRoot, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Sky resources must be managed by Scene3D.");
            for (FileSystemInfo? entry = file.Directory; entry != null; entry = entry is DirectoryInfo dir ? dir.Parent : null)
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Sky resource path contains a reparse point.");
            if (hdr) Scene3DSkyService.ValidateHdr(file.FullName);
            else if (cubeFace) Scene3DSkyService.ValidateCubeFace(file.FullName);
            else Scene3DSkyService.ValidateImage(file.FullName);
            var name = $"asset-{++assetIndex:D2}{file.Extension.ToLowerInvariant()}";
            File.Copy(file.FullName, Path.Combine(assetDirectory, name));
            return $"{assetDirectoryName}/{name}";
        }
        package.Sky.Image = Copy(sky.ImagePath);
        package.Sky.Hdr = Copy(sky.HdrPath, hdr: true);
        package.Sky.Cube = sky.CubeFaces.Select(face => Copy(face, cubeFace: true)).ToArray();
        File.WriteAllText(fullPath, JsonSerializer.Serialize(package, Options));
    }

    /// <summary>经验证的环境包数据。</summary>
    /// <param name="Rendering">渲染设置。</param>
    /// <param name="Lighting">兼容灯光倍率。</param>
    /// <param name="Sky">天空设置和已解析资源路径。</param>
    public sealed record ImportedEnvironment(Scene3DRenderSettings Rendering, Scene3DLightingSettings Lighting, Scene3DSkyService.SkySettings Sky);

    private sealed class EnvironmentPackage
    {
        public int Version { get; set; } = 1;
        public Scene3DRenderSettings Rendering { get; set; } = new();
        public Scene3DLightingSettings Lighting { get; set; } = new();
        public PortableSky Sky { get; set; } = new();
    }

    private sealed class PortableSky
    {
        public string? BackgroundKind { get; set; }
        public string Color { get; set; } = "#171b23";
        public string? Image { get; set; }
        public bool IsPanorama { get; set; } = true;
        public bool UseEnvironment { get; set; }
        public double Rotation { get; set; }
        public double BackgroundIntensity { get; set; } = 1;
        public double EnvironmentIntensity { get; set; } = 1;
        public string? Hdr { get; set; }
        public bool UseHdrEnvironment { get; set; }
        public bool ShowHdrBackground { get; set; }
        public string?[] Cube { get; set; } = new string?[6];
        public bool ShowCubeBackground { get; set; }
        public bool UseCubeEnvironment { get; set; }

        public Scene3DSkyService.SkySettings ToSettings() => new()
        {
            BackgroundKind = BackgroundKind, Color = Color, IsPanorama = IsPanorama, UseEnvironment = UseEnvironment,
            Rotation = Rotation, BackgroundIntensity = BackgroundIntensity, EnvironmentIntensity = EnvironmentIntensity,
            UseHdrEnvironment = UseHdrEnvironment, ShowHdrBackground = ShowHdrBackground,
            CubeFaces = Cube is { Length: 6 } ? new string?[6] : throw new InvalidDataException("Cube resource list must contain six entries."),
            ShowCubeBackground = ShowCubeBackground, UseCubeEnvironment = UseCubeEnvironment
        };

        public static PortableSky From(Scene3DSkyService.SkySettings value) => new()
        {
            BackgroundKind = value.BackgroundKind, Color = value.Color, IsPanorama = value.IsPanorama, UseEnvironment = value.UseEnvironment,
            Rotation = value.Rotation, BackgroundIntensity = value.BackgroundIntensity, EnvironmentIntensity = value.EnvironmentIntensity,
            UseHdrEnvironment = value.UseHdrEnvironment, ShowHdrBackground = value.ShowHdrBackground,
            Cube = new string?[6], ShowCubeBackground = value.ShowCubeBackground, UseCubeEnvironment = value.UseCubeEnvironment
        };
    }
}
