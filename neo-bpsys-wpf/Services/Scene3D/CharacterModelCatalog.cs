using CommunityToolkit.Mvvm.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Models;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>随版本分发的官方模型清单；以立绘资源标识和阵营准确关联角色。</summary>
public sealed class CharacterModelCatalog
{
    private readonly ISharedDataService _shared;
    private readonly IReadOnlyList<CharacterEntry> _all;
    private readonly IReadOnlyDictionary<string, ModelCalibration> _calibrations;
    private readonly double _calibrationReferenceHeight;
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>读取随程序发布的角色清单。</summary>
    /// <param name="shared">当前语言的角色字典。</param>
    public CharacterModelCatalog(ISharedDataService shared)
    {
        _shared = shared;
        var document = JsonSerializer.Deserialize<CatalogDocument>(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Resources", "Scene3D", "characters_catalog.json")), JsonOptions)
            ?? throw new InvalidDataException("Empty character catalog.");
        if (document.FormatVersion != 1) throw new InvalidDataException("Unsupported character catalog.");
        if (!double.IsFinite(document.CalibrationReferenceHeight) || document.CalibrationReferenceHeight <= 0 ||
            document.Calibrations.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value == null ||
                !double.IsFinite(pair.Value.ModelScaleMultiplier) || pair.Value.ModelScaleMultiplier <= 0 ||
                !double.IsFinite(pair.Value.ModelYOffset) || !double.IsFinite(pair.Value.ModelYawOffset)))
            throw new InvalidDataException("Invalid character model calibration.");
        foreach (var entry in document.Characters)
        {
            if (string.IsNullOrWhiteSpace(entry.CharacterId) || string.IsNullOrWhiteSpace(entry.Revision) ||
                entry.Camp is not (Camp.Sur or Camp.Hun) ||
                !Uri.TryCreate(entry.ModelUrl, UriKind.Absolute, out var source) ||
                source.Scheme != "https" || source.Host != "id5.res.netease.com" ||
                !source.IsDefaultPort || source.UserInfo.Length > 0)
                throw new InvalidDataException("Invalid official character catalog entry.");
        }
        if (document.Characters.Select(e => (e.CharacterId, e.Camp)).Distinct().Count() != document.Characters.Count)
            throw new InvalidDataException("Duplicate character identity.");
        _all = document.Characters.AsReadOnly();
        _calibrations = new Dictionary<string, ModelCalibration>(document.Calibrations, StringComparer.Ordinal);
        _calibrationReferenceHeight = document.CalibrationReferenceHeight;
    }

    /// <summary>软件管理的角色模型目录，不读取旧资源包。</summary>
    public static string ModelsDir => Path.Combine(AppConstants.AppDataPath, "Scene3D", "Characters");

    /// <summary>全部受支持角色；显示名称来自当前语言的角色字典。</summary>
    public IReadOnlyList<CharacterEntry> All
    {
        get
        {
            foreach (var entry in _all)
            {
                var dictionary = entry.Camp == Camp.Sur ? _shared.SurCharaDict : _shared.HunCharaDict;
                entry.DisplayName = dictionary.Values.FirstOrDefault(c => c.ImageFileName == entry.CharacterId)?.Name
                    ?? Path.GetFileNameWithoutExtension(entry.CharacterId);
            }
            return _all;
        }
    }

    /// <summary>按稳定标识和阵营查找角色；不按本地化名称猜测。</summary>
    /// <param name="character">BP 选择的角色。</param>
    /// <returns>清单条目，或空值。</returns>
    public CharacterEntry? Find(Character? character) => character == null ? null :
        All.FirstOrDefault(e => e.CharacterId == character.ImageFileName && e.Camp == character.Camp);

    /// <summary>返回按稳定角色 ID 配置的模型修正参数。</summary>
    /// <param name="characterId">清单中的角色立绘资源 ID。</param>
    /// <returns>角色修正参数；未配置时返回默认值。</returns>
    public ModelCalibration CalibrationFor(string? characterId) => characterId != null && _calibrations.TryGetValue(characterId, out var value)
        ? value with { ModelYOffset = value.ModelYOffset * 1.7 / _calibrationReferenceHeight }
        : new ModelCalibration();

    /// <summary>角色模型的基础归一化修正。</summary>
    /// <param name="ModelScaleMultiplier">归一化后的额外比例乘数。</param>
    /// <param name="ModelYOffset">模型局部 Y 偏移，单位为当前 1.7 高度场景单位。</param>
    /// <param name="ModelYawOffset">模型局部 Y 轴旋转修正，单位为度。</param>
    public sealed record ModelCalibration(double ModelScaleMultiplier = 1, double ModelYOffset = 0, double ModelYawOffset = 0);

    /// <summary>角色资源的下载来源与本地版本身份。</summary>
    public sealed class CharacterEntry : ObservableObject
    {
        /// <summary>跨语言稳定的立绘资源文件标识。</summary>
        public string CharacterId { get; set; } = "";
        /// <summary>角色阵营，同名双阵营角色分别维护。</summary>
        public Camp Camp { get; set; }
        /// <summary>官方模型 URL，包含版本查询参数。</summary>
        public string ModelUrl { get; set; } = "";
        /// <summary>资源修订号；同 URL 内容更新时递增。</summary>
        public string Revision { get; set; } = "";
        /// <summary>当前语言的职业名称。</summary>
        [JsonIgnore] public string DisplayName
        {
            get => _displayName;
            internal set => SetProperty(ref _displayName, value);
        }
        private string _displayName = "";
        /// <summary>原始模型目录标识，供既有动画与朝向修正规则使用。</summary>
        [JsonIgnore] public string RoleDir => new Uri(ModelUrl).Segments[^2].TrimEnd('/');
        /// <summary>按角色、来源及修订号隔离的缓存键。</summary>
        [JsonIgnore] public string CacheKey => Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{Camp}\n{CharacterId}\n{ModelUrl}\n{Revision}")));
        /// <summary>完整本地资源目录；更新不会覆盖正在使用的旧版本。</summary>
        [JsonIgnore] public string DirectoryPath => Path.Combine(ModelsDir, CacheKey);
        /// <summary>模型文件路径；实际格式通过文件头识别。</summary>
        [JsonIgnore] public string ModelPath => Path.Combine(DirectoryPath, "model.gltf");
        /// <summary>是否已有完整发布且对应本修订的离线模型。</summary>
        [JsonIgnore] public bool IsDownloaded => File.Exists(Path.Combine(DirectoryPath, "complete.json")) && File.Exists(ModelPath);
    }

    private sealed class CatalogDocument
    {
        /// <summary>清单格式版本。</summary>
        public int FormatVersion { get; set; }
        /// <summary>校准来源参数使用的参考模型高度。</summary>
        public double CalibrationReferenceHeight { get; set; } = 2.5;
        /// <summary>稳定角色 ID 对应的体型修正。</summary>
        public Dictionary<string, ModelCalibration> Calibrations { get; set; } = new(StringComparer.Ordinal);
        /// <summary>角色集合。</summary>
        public List<CharacterEntry> Characters { get; set; } = [];
    }
}
