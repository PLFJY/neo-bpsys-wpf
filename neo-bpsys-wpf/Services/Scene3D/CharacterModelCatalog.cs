using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>
/// 角色模型目录服务。
/// 扫描 manifest.json + 模型文件夹，提供按职业名查找 GLTF 路径的能力。
/// </summary>
public class CharacterModelCatalog
{
    public record CharacterEntry(
        string CnName,      // 中文名: "里奥·贝克"
        string Zhy,         // 职业名: "厂长" (BP 用的值)
        string RoleDir,     // 目录名: "changzhang"
        string GltfFile)    // GLTF 文件名: "changzhang.gltf"
    {
        /// <summary>3D 场景角色选择菜单中的显示名称。</summary>
        public string DisplayName => string.IsNullOrWhiteSpace(CnName) ? Zhy : $"{Zhy}（{CnName}）";
    }

    private static CharacterModelCatalog? _instance;
    public static CharacterModelCatalog Instance => _instance ??= new CharacterModelCatalog();

    private readonly Dictionary<string, CharacterEntry> _byZhy = new();
    private readonly List<CharacterEntry> _all = new();
    private string _modelsDir = "";
    private bool _loaded;

    /// <summary>所有角色 (按目录名字母排序)；首次读取时加载清单。</summary>
    public IReadOnlyList<CharacterEntry> All
    {
        get
        {
            EnsureLoaded();
            return _all;
        }
    }

    /// <summary>模型根目录 (运行时解析)。</summary>
    public string ModelsDir => _modelsDir;

    /// <summary>按职业名 (厂长/医生/佣兵...) 查找 GLTF 完整路径。</summary>
    public string? TryGetGltfPathByZhy(string zhy)
    {
        EnsureLoaded();
        if (_byZhy.TryGetValue(zhy, out var entry))
            return Path.Combine(_modelsDir, entry.RoleDir, entry.GltfFile);
        return null;
    }

    /// <summary>按角色中文名查找。</summary>
    public string? TryGetGltfPathByName(string cnName)
    {
        EnsureLoaded();
        var entry = _all.FirstOrDefault(e => e.CnName.Contains(cnName) || cnName.Contains(e.CnName));
        if (entry == null) return null;
        return Path.Combine(_modelsDir, entry.RoleDir, entry.GltfFile);
    }

    /// <summary>
    /// 按 BP 角色名（职业名，如“先知”）或中文名查找角色条目。
    /// </summary>
    /// <param name="name">BP 返回的角色名。</param>
    /// <returns>匹配到的角色条目；名称为空或无法匹配时返回 <see langword="null"/>。</returns>
    public CharacterEntry? TryGetEntry(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        EnsureLoaded();

        var trimmed = name.Trim();
        var exact = _all.FirstOrDefault(e =>
            string.Equals(e.Zhy, trimmed, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(e.CnName, trimmed, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;

        return _all.FirstOrDefault(e =>
            e.Zhy.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains(e.Zhy, StringComparison.OrdinalIgnoreCase) ||
            e.CnName.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains(e.CnName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>模型安装或更新后清空缓存，下次访问重新扫描。</summary>
    public void Reload()
    {
        _byZhy.Clear();
        _all.Clear();
        _modelsDir = "";
        _loaded = false;
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;

        var candidates = new[]
        {
            Scene3DModelPackageService.CharacterManifestPath,
            Path.Combine(AppContext.BaseDirectory, "Resources", "Models", "manifest.json")
        };

        string? manifestPath = null;
        foreach (var c in candidates)
        {
            if (File.Exists(c)) { manifestPath = Path.GetFullPath(c); break; }
        }

        if (manifestPath == null) { _loaded = true; return; }

        _modelsDir = Path.GetDirectoryName(manifestPath)!;

        try
        {
            var json = File.ReadAllText(manifestPath);
            using var doc = JsonDocument.Parse(json);
            var arr = doc.RootElement;
            if (arr.ValueKind != JsonValueKind.Array) { _loaded = true; return; }

            foreach (var el in arr.EnumerateArray())
            {
                var cnName = el.GetProperty("cn_name").GetString() ?? "";
                var zhy = el.GetProperty("zy").GetString() ?? "";
                var roleDir = el.GetProperty("role_dir").GetString() ?? "";
                var gltfFile = el.GetProperty("gltf_file").GetString() ?? "";

                if (string.IsNullOrEmpty(zhy) || string.IsNullOrEmpty(roleDir)) continue;

                var entry = new CharacterEntry(cnName, zhy, roleDir, gltfFile);
                _all.Add(entry);
                _byZhy.TryAdd(zhy, entry);

                // 有些角色 zhy 重复 (比如同一个角色有监管者和求生者版本)
                // 后面的不覆盖前面的 — 因为 BP 消息里的 Camp 会区分
            }

            // 按 roleDir 排序
            _all.Sort((a, b) => string.Compare(a.RoleDir, b.RoleDir, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception)
        {
            // 解析失败就空目录
        }

        _loaded = true;
    }
}
