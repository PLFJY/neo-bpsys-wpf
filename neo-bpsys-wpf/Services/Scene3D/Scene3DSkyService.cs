using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using neo_bpsys_wpf.Core;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>
/// 3D 场景天空贴图设置服务（Singleton）。
/// 工作台设置后广播 <see cref="Changed"/>，工作台预览与输出窗口同步更新背景。
/// 设置由场景配置存储定位；原全局文件仅供版本 0 使用。
/// </summary>
public class Scene3DSkyService
{
    private readonly Scene3DSceneConfigurations _configurations;
    private readonly object _gate = new();
    private SkySettings _state;

    /// <summary>初始化服务并加载已保存的天空贴图设置。</summary>
    /// <param name="configurations">场景配置存储。</param>
    public Scene3DSkyService(Scene3DSceneConfigurations configurations)
    {
        _configurations = configurations;
        configurations.RegisterValidator("sky.json", json =>
        {
            var value = JsonSerializer.Deserialize<SkySettings>(json) ?? throw new InvalidDataException("Invalid sky configuration.");
            ValidateSettings(value);
        });
        _state = Load();
        configurations.Flushing += (_, _) => Save();
        configurations.Reloading += (_, _) => { lock (_gate) _state = Load(); Changed?.Invoke(this, EventArgs.Empty); };
    }

    /// <summary>当前天空贴图路径；为 <see langword="null"/> 表示未设置。</summary>
    public string? ImagePath
    {
        get { lock (_gate) return _state.ImagePath; }
    }

    /// <summary>独立 HDR 环境贴图的托管文件路径。</summary>
    public string? HdrPath { get { lock (_gate) return _state.HdrPath; } }
    /// <summary>环境光照是否使用 HDR 贴图。</summary>
    public bool UseHdrEnvironment { get { lock (_gate) return _state.UseHdrEnvironment; } }
    /// <summary>是否以 HDR 贴图作为可见背景。</summary>
    public bool ShowHdrBackground { get { lock (_gate) return _state.ShowHdrBackground; } }

    /// <summary>六面资源路径，顺序为 +X、-X、+Y、-Y、+Z、-Z。</summary>
    public IReadOnlyList<string?> CubeFaces { get { lock (_gate) return (string?[])_state.CubeFaces.Clone(); } }
    /// <summary>可见背景是否使用六面天空盒。</summary>
    public bool ShowCubeBackground { get { lock (_gate) return _state.ShowCubeBackground; } }
    /// <summary>环境光照是否使用六面天空盒。</summary>
    public bool UseCubeEnvironment { get { lock (_gate) return _state.UseCubeEnvironment; } }

    /// <summary>天空贴图设置变化（UI 线程）。</summary>
    public event EventHandler? Changed;

    /// <summary>设置或清除天空贴图并持久化、广播。</summary>
    /// <param name="path">图片路径；为 <see langword="null"/> 或空白时清除天空贴图。</param>
    public void SetImage(string? path) => SetImage(path, null);

    internal void SetImage(string? path, SkySettings? draft)
    {
        var normalized = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
        lock (_gate) (draft ?? _state).ImagePath = normalized;
        SaveAndNotify(draft);
    }

    /// <summary>当前背景使用等距柱状全景投影；关闭时作为普通二维图像显示。</summary>
    public bool IsPanorama { get { lock (_gate) return _state.IsPanorama; } }
    /// <summary>是否将全景图用于场景环境照明和反射。</summary>
    public bool UseEnvironment { get { lock (_gate) return _state.UseEnvironment; } }
    /// <summary>全景背景和环境旋转角度。</summary>
    public double Rotation { get { lock (_gate) return _state.Rotation; } }
    /// <summary>背景亮度倍率。</summary>
    public double BackgroundIntensity { get { lock (_gate) return _state.BackgroundIntensity; } }
    /// <summary>环境照明及反射强度倍率。</summary>
    public double EnvironmentIntensity { get { lock (_gate) return _state.EnvironmentIntensity; } }

    /// <summary>更新背景投影与环境参数并持久化。</summary>
    /// <param name="panorama">是否使用全景投影。</param>
    /// <param name="environment">是否将全景贴图作为环境光照来源。</param>
    /// <param name="rotation">旋转角度（度）。</param>
    /// <param name="backgroundIntensity">背景亮度倍率。</param>
    /// <param name="environmentIntensity">环境强度倍率。</param>
    /// <param name="hdrEnvironment">环境照明是否使用 HDR。</param>
    /// <param name="hdrBackground">是否以 HDR 作为背景。</param>
    /// <param name="cubeEnvironment">环境照明是否使用六面天空盒。</param>
    /// <param name="cubeBackground">可见背景是否使用六面天空盒。</param>
    public void SetOptions(bool panorama, bool environment, double rotation, double backgroundIntensity, double environmentIntensity, bool hdrEnvironment, bool hdrBackground, bool cubeEnvironment, bool cubeBackground) => SetOptions(panorama, environment, rotation, backgroundIntensity, environmentIntensity, hdrEnvironment, hdrBackground, cubeEnvironment, cubeBackground, null);

    internal void SetOptions(bool panorama, bool environment, double rotation, double backgroundIntensity, double environmentIntensity, bool hdrEnvironment, bool hdrBackground, bool cubeEnvironment, bool cubeBackground, SkySettings? draft)
    {
        if (!double.IsFinite(rotation) || !double.IsFinite(backgroundIntensity) || !double.IsFinite(environmentIntensity) ||
            rotation is < -180 or > 180 || backgroundIntensity is < 0 or > 5 || environmentIntensity is < 0 or > 5 ||
            (hdrEnvironment && cubeEnvironment) || (hdrBackground && cubeBackground && (draft ?? CaptureSettings()).BackgroundKind == null)) return;
        lock (_gate)
        {
            var target = draft ?? _state;
            target.IsPanorama = panorama; target.UseEnvironment = environment; target.Rotation = rotation;
            target.BackgroundIntensity = backgroundIntensity; target.EnvironmentIntensity = environmentIntensity;
            target.UseHdrEnvironment = hdrEnvironment; target.ShowHdrBackground = hdrBackground;
            target.UseCubeEnvironment = cubeEnvironment; target.ShowCubeBackground = cubeBackground;
        }
        SaveAndNotify(draft);
    }

    /// <summary>校验并导入图片至应用管理目录，再设置为当前背景。</summary>
    /// <param name="path">用户选择的图片文件。</param>
    public void ImportImage(string path) => ImportImage(path, null);

    internal void ImportImage(string path, SkySettings? draft)
    {
        var full = Path.GetFullPath(path);
        ValidateImage(full);
        var extension = Path.GetExtension(full).ToLowerInvariant();
        var directory = Path.Combine(AppConstants.AppDataPath, "Scene3D", "SkyAssets");
        Directory.CreateDirectory(directory);
        var managed = Path.Combine(directory, Guid.NewGuid().ToString("N") + extension);
        File.Copy(full, managed);
        SetImage(managed, draft);
    }

    internal static void ValidateImage(string path)
    {
        var full = Path.GetFullPath(path);
        var extension = Path.GetExtension(full).ToLowerInvariant();
        if (extension is not (".png" or ".jpg" or ".jpeg" or ".bmp")) throw new InvalidDataException("Unsupported image format.");
        GltfResourceManifest.ValidateLocalFile(full);
        using var stream = File.OpenRead(full);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        if (frame.PixelWidth <= 0 || frame.PixelHeight <= 0 || frame.PixelWidth > 16384 || frame.PixelHeight > 8192 ||
            (long)frame.PixelWidth * frame.PixelHeight > 67108864) throw new InvalidDataException("Image dimensions exceed the supported limit.");
    }

    /// <summary>校验并导入 Radiance HDR 环境贴图。</summary>
    /// <param name="path">用户选择的 HDR 文件。</param>
    public void ImportHdr(string path) => ImportHdr(path, null);

    internal void ImportHdr(string path, SkySettings? draft)
    {
        var full = Path.GetFullPath(path);
        ValidateHdr(full);
        var directory = Path.Combine(AppConstants.AppDataPath, "Scene3D", "SkyAssets");
        Directory.CreateDirectory(directory);
        var managed = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".hdr");
        File.Copy(full, managed);
        lock (_gate) (draft ?? _state).HdrPath = managed;
        SaveAndNotify(draft);
    }

    /// <summary>清除 HDR 环境资源；其他天空设置保持不变。</summary>
    public void ClearHdr() => ClearHdr(null);

    internal void ClearHdr(SkySettings? draft)
    {
        lock (_gate) (draft ?? _state).HdrPath = null;
        SaveAndNotify(draft);
    }

    internal static void ValidateHdr(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || !string.Equals(file.Extension, ".hdr", StringComparison.OrdinalIgnoreCase) || file.Length is <= 0 or > 268435456)
            throw new InvalidDataException("Invalid HDR file or file size.");
        for (FileSystemInfo? entry = file; entry != null; entry = entry is FileInfo f ? f.Directory : ((DirectoryInfo)entry).Parent)
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("HDR resources cannot use reparse points.");
        using var reader = new StreamReader(file.OpenRead(), System.Text.Encoding.ASCII, false, 1024);
        static string ReadHeaderLine(StreamReader input)
        {
            var text = new System.Text.StringBuilder();
            while (text.Length <= 1024)
            {
                var next = input.Read();
                if (next < 0) throw new InvalidDataException("Truncated HDR header.");
                if (next == '\n') return text.ToString().TrimEnd('\r');
                text.Append((char)next);
            }
            throw new InvalidDataException("HDR header line exceeds limit.");
        }
        var magic = ReadHeaderLine(reader);
        if (magic is not ("#?RADIANCE" or "#?RGBE")) throw new InvalidDataException("Invalid Radiance HDR header.");
        var format = false;
        string? line = null;
        for (var i = 0; i < 128; i++)
        {
            line = ReadHeaderLine(reader);
            if (line == "FORMAT=32-bit_rle_rgbe") format = true;
            if (line.Length == 0) break;
        }
        if (!format || line != "") throw new InvalidDataException("Unsupported HDR format.");
        var dimensions = ReadHeaderLine(reader).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (dimensions.Length != 4 || dimensions[0] != "-Y" || dimensions[2] != "+X" ||
            !int.TryParse(dimensions[1], out var height) || !int.TryParse(dimensions[3], out var width) ||
            width is <= 0 or > 16384 || height is <= 0 or > 8192 || (long)width * height > 67108864)
            throw new InvalidDataException("Invalid HDR dimensions.");
    }

    /// <summary>导入或替换一个天空盒面，其他已设置的面保持不变。</summary>
    /// <param name="index">方向索引，顺序为 +X、-X、+Y、-Y、+Z、-Z。</param>
    /// <param name="path">图片文件。</param>
    public void ImportCubeFace(int index, string path) => ImportCubeFace(index, path, null);

    internal void ImportCubeFace(int index, string path, SkySettings? draft)
    {
        if (index is < 0 or > 5) throw new ArgumentOutOfRangeException(nameof(index));
        var size = ValidateCubeFace(path);
        var current = (draft ?? CaptureSettings()).CubeFaces.ToArray();
        if (current.Length != 6) throw new InvalidDataException("Invalid cube face configuration.");
        for (var i = 0; i < current.Length; i++)
            if (i != index && current[i] is { } other && ValidateCubeFace(other) != size)
                throw new InvalidDataException("Cube faces must have identical dimensions.");
        current[index] = CopyCubeFace(path);
        lock (_gate) (draft ?? _state).CubeFaces = current;
        SaveAndNotify(draft);
    }

    /// <summary>一次导入完整六面天空盒，顺序为 +X、-X、+Y、-Y、+Z、-Z。</summary>
    /// <param name="paths">六个图片文件。</param>
    public void ImportCubeFaces(IReadOnlyList<string> paths) => ImportCubeFaces(paths, null);

    internal void ImportCubeFaces(IReadOnlyList<string> paths, SkySettings? draft)
    {
        if (paths.Count != 6) throw new ArgumentException("Six cube faces are required.", nameof(paths));
        var sizes = paths.Select(ValidateCubeFace).ToArray();
        if (sizes.Any(size => size != sizes[0])) throw new InvalidDataException("Cube faces must have identical dimensions.");
        var copies = new List<string>();
        try { foreach (var path in paths) copies.Add(CopyCubeFace(path)); }
        catch { foreach (var copy in copies) File.Delete(copy); throw; }
        lock (_gate) (draft ?? _state).CubeFaces = copies.ToArray();
        SaveAndNotify(draft);
    }

    /// <summary>清除六面天空盒的选择。</summary>
    public void ClearCubeFaces() => ClearCubeFaces(null);

    internal void ClearCubeFaces(SkySettings? draft)
    {
        lock (_gate) (draft ?? _state).CubeFaces = new string?[6];
        SaveAndNotify(draft);
    }

    internal static int ValidateCubeFace(string path)
    {
        var full = Path.GetFullPath(path);
        if (Path.GetExtension(full).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".bmp"))
            throw new InvalidDataException("Unsupported cube image format.");
        GltfResourceManifest.ValidateLocalFile(full);
        using var stream = File.OpenRead(full);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        if (frame.PixelWidth <= 0 || frame.PixelWidth != frame.PixelHeight || frame.PixelWidth > 8192)
            throw new InvalidDataException("Cube faces must be square and at most 8192 pixels wide.");
        return frame.PixelWidth;
    }
    private static string CopyCubeFace(string path)
    {
        var directory = Path.Combine(AppConstants.AppDataPath, "Scene3D", "SkyAssets");
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, Guid.NewGuid().ToString("N") + Path.GetExtension(path).ToLowerInvariant());
        File.Copy(path, target);
        return target;
    }

    /// <summary>清除背景图片引用，保留其他天空选项。</summary>
    public void Clear() => SetImage(null);
    internal void Clear(SkySettings? draft) => SetImage(null, draft);

    internal static void ValidateSettings(SkySettings value)
    {
        ValidateBackground(value);
        if (!double.IsFinite(value.Rotation) || !double.IsFinite(value.BackgroundIntensity) || value.BackgroundIntensity < 0 ||
            !double.IsFinite(value.EnvironmentIntensity) || value.EnvironmentIntensity < 0 || value.CubeFaces is not { Length: 6 })
            throw new InvalidDataException("Invalid sky values.");
    }
    internal static void ValidateBackground(SkySettings sky)
    {
        if (sky.BackgroundKind != null && sky.BackgroundKind is not ("Solid" or "Transparent" or "Image" or "Panorama" or "Cube" or "Hdr"))
            throw new InvalidDataException("Invalid background type.");
        if (sky.Color == null || sky.Color.Length != 7 || sky.Color[0] != '#' || !sky.Color.AsSpan(1).ToString().All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid background color.");
    }
    internal void SetBackground(string? kind, string color, SkySettings? draft)
    {
        var proposed = (draft ?? CaptureSettings()).Copy(); proposed.BackgroundKind = kind; proposed.Color = color;
        ValidateBackground(proposed);
        lock (_gate) { var target = draft ?? _state; target.BackgroundKind = kind; target.Color = color; }
        SaveAndNotify(draft);
    }
    internal void ApplySettings(SkySettings settings)
    {
        ValidateSettings(settings); ApplyDraftMemory(settings); Save();
    }
    internal void ApplyWeatherBinding(SkySettings? binding)
    {
        if (binding == null) return;
        ApplySettings(binding);
    }

    internal SkySettings CaptureSettings() { lock (_gate) return _state.Copy(); }
    internal void ApplyDraftMemory(SkySettings settings)
    {
        lock (_gate) _state = settings.Copy();
        RunOnUi(() => Changed?.Invoke(this, EventArgs.Empty));
    }
    private void SaveAndNotify(SkySettings? draft)
    {
        if (draft != null) return;
        Save(); RunOnUi(() => Changed?.Invoke(this, EventArgs.Empty));
    }

    private string FilePath => _configurations.PathFor("sky.json");

    private SkySettings Load()
    {
        try
        {
            var path = FilePath;
            if (!File.Exists(path)) return new SkySettings();
            var stored = JsonSerializer.Deserialize<SkySettings>(File.ReadAllText(path));
            return stored ?? new SkySettings();
        }
        catch (Exception ex)
        {
            _configurations.ReadFailed("sky.json", ex);
            return new SkySettings();
        }
    }

    private void Save()
    {
        try
        {
            SkySettings snapshot;
            lock (_gate) snapshot = new SkySettings { BackgroundKind = _state.BackgroundKind, Color = _state.Color, ImagePath = _state.ImagePath, IsPanorama = _state.IsPanorama, UseEnvironment = _state.UseEnvironment, Rotation = _state.Rotation, BackgroundIntensity = _state.BackgroundIntensity, EnvironmentIntensity = _state.EnvironmentIntensity, HdrPath = _state.HdrPath, UseHdrEnvironment = _state.UseHdrEnvironment, ShowHdrBackground = _state.ShowHdrBackground, CubeFaces = (string?[])_state.CubeFaces.Clone(), ShowCubeBackground = _state.ShowCubeBackground, UseCubeEnvironment = _state.UseCubeEnvironment };
            _configurations.Write("sky.json", JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 持久化失败不影响运行期显示。
        }
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess()) dispatcher.InvokeAsync(action);
        else action();
    }

    /// <summary>天空贴图持久化数据结构。</summary>
    public sealed class SkySettings
    {
        /// <summary>复制独立草稿，包括六面资源列表。</summary>
        /// <returns>独立副本。</returns>
        public SkySettings Copy()
        {
            var copy = (SkySettings)MemberwiseClone(); copy.CubeFaces = (string?[])CubeFaces.Clone(); return copy;
        }
        /// <summary>显式背景类型；为空时保持旧版投影及输出透明设置的语义。</summary>
        public string? BackgroundKind { get; set; }
        /// <summary>纯色背景的 RGB 十六进制颜色。</summary>
        public string Color { get; set; } = "#171b23";
        /// <summary>天空贴图路径。</summary>
        public string? ImagePath { get; set; }
        /// <summary>是否使用全景投影；旧版路径按全景显示。</summary>
        public bool IsPanorama { get; set; } = true;
        /// <summary>是否使用全景环境照明。</summary>
        public bool UseEnvironment { get; set; }
        /// <summary>全景旋转角度。</summary>
        public double Rotation { get; set; }
        /// <summary>背景亮度。</summary>
        public double BackgroundIntensity { get; set; } = 1;
        /// <summary>环境照明强度。</summary>
        public double EnvironmentIntensity { get; set; } = 1;
        /// <summary>托管 HDR 路径。</summary>
        public string? HdrPath { get; set; }
        /// <summary>环境照明是否选择 HDR。</summary>
        public bool UseHdrEnvironment { get; set; }
        /// <summary>可见背景是否选择 HDR。</summary>
        public bool ShowHdrBackground { get; set; }
        /// <summary>六面图片资源。</summary>
        public string?[] CubeFaces { get; set; } = new string?[6];
        /// <summary>是否使用六面天空盒作为背景。</summary>
        public bool ShowCubeBackground { get; set; }
        /// <summary>是否使用六面天空盒作为环境照明。</summary>
        public bool UseCubeEnvironment { get; set; }
    }
}
