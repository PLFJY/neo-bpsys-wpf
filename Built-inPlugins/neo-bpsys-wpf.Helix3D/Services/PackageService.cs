using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace neo_bpsys_wpf.Helix3D.Services;

/// <summary>3D 包的本地存储、导出与可移植导入。</summary>
public sealed class PackageService
{
    private readonly AssetLibraryService _assets;
    private readonly Helix3DSettingsService _settings;
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private readonly ILogger<PackageService> _log = PluginLogger.For<PackageService>();

    private void LogInfo(string message) => _log.LogInformation("[Helix3D] {Message}", message);

    private void LogDebug(string message) => _log.LogDebug("[Helix3D] {Message}", message);

    private void LogWarning(string message, Exception? exception = null) =>
        _log.LogWarning(exception, "[Helix3D] {Message}", message);

    private void LogError(string message, Exception exception) =>
        _log.LogError(exception, "[Helix3D] {Message}", message);
    /// <summary>Raised after the active package is written, so live outputs can refresh in place.</summary>
    public event Action<Helix3DPackage>? ActiveSaved;
    /// <summary>创建服务。</summary>
    public PackageService(AssetLibraryService assets, Helix3DSettingsService settings)
    {
        _assets = assets;
        _settings = settings;
    }

    private string PackagesDir => Path.Combine(_assets.Root, "packages");
    private string PathFor(string id) => Path.Combine(PackagesDir, Helix3DUtils.SafeFileName(id) + ".bp3d.json");

    /// <summary>创建或读取内置默认3D包。它仅使用软件原有舞台作为内置场景。</summary>
    public async Task<Helix3DPackage> GetOrCreateDefaultAsync(CancellationToken ct = default)
    {
        await _ioGate.WaitAsync(ct);
        try { return await GetOrCreateDefaultCoreAsync(ct); }
        finally { _ioGate.Release(); }
    }

    private async Task<Helix3DPackage> GetOrCreateDefaultCoreAsync(CancellationToken ct)
    {
        await _assets.InitializeAsync(ct);
        var path = PathFor("default");
        if (File.Exists(path))
        {
            try
            {
                var loaded = await Helix3DUtils.ReadJsonAsync<Helix3DPackage>(path, ct);
                var migrated = false;
                var front = loaded.Scene?.CameraShots.FirstOrDefault(c => c.Name == "正面");
                if (front is { Mode: CameraMotionMode.Static, Fov: 40 } &&
                    (Math.Abs(front.Position.X - 1.3f) < 0.001 || Math.Abs(front.Position.X + 1.7f) < 0.001 || Math.Abs(front.Position.X - 2.1f) < 0.001 || Math.Abs(front.Position.X - 1.9f) < 0.001) &&
                    Math.Abs(front.Position.Z + 11.2f) < 0.001)
                {
                    front.Position = new(1.9f, 1.9f, -11.2f);
                    front.Target = new(1.9f, 1.25f, 0);
                    migrated = true;
                }
                var orbit = loaded.Scene?.CameraShots.FirstOrDefault(c => c.Name == "环形巡游");
                if (orbit is { Mode: CameraMotionMode.Orbit } &&
                    (Math.Abs(orbit.Position.X - 1.3f) < 0.001 || Math.Abs(orbit.Target.X - 1.3f) < 0.001
                     || Math.Abs(orbit.Position.X + 1.7f) < 0.001 || Math.Abs(orbit.Target.X + 1.7f) < 0.001
                     || Math.Abs(orbit.Position.X - 2.1f) < 0.001 || Math.Abs(orbit.Target.X - 2.1f) < 0.001
                     || orbit.Trigger == "SelectionStart"))
                {
                    orbit.Position = new(1.9f, 2.05f, -10.2f);
                    orbit.Target = new(1.9f, 1.25f, 0);
                    orbit.Trigger = "";
                    migrated = true;
                }
                var push = loaded.Scene?.CameraShots.FirstOrDefault(c => c.Name == "出场推进");
                if (push is { Mode: CameraMotionMode.EventPush } &&
                    (Math.Abs(push.Position.X - 1.3f) < 0.001 || Math.Abs(push.Position.X + 1.7f) < 0.001 || Math.Abs(push.Position.X - 2.1f) < 0.001))
                {
                    push.Position = new(1.9f, 1.8f, -11.8f);
                    push.Target = new(1.9f, 1.25f, 0);
                    migrated = true;
                }
                if (loaded.Scene is not null)
                {
                    if (!loaded.Scene.CameraShots.Any(c => c.Name == "求生者特写"))
                    {
                        loaded.Scene.CameraShots.Add(new CameraShotConfig { Name = "求生者特写", Mode = CameraMotionMode.Static, Position = new(2.575f, 1.45f, -6.2f), Target = new(2.575f, 1.15f, 0), Fov = 36, Trigger = "SelectionStart" });
                        loaded.Scene.CameraShots.Add(new CameraShotConfig { Name = "监管者特写", Mode = CameraMotionMode.Static, Position = new(-0.1f, 1.5f, -5.2f), Target = new(-0.1f, 1.2f, 0), Fov = 32, Trigger = "SelectionLock" });
                        migrated = true;
                    }
                    var survivorClose = loaded.Scene.CameraShots.FirstOrDefault(c => c.Name == "求生者特写");
                    if (survivorClose is not null && (Math.Abs(survivorClose.Target.X + 0.5f) < 0.001f || Math.Abs(survivorClose.Target.X + 2.575f) < 0.001f))
                    {
                        survivorClose.Position = new(2.575f, 1.45f, -6.2f);
                        survivorClose.Target = new(2.575f, 1.15f, 0);
                        survivorClose.Fov = 36;
                        migrated = true;
                    }
                    var hunterClose = loaded.Scene.CameraShots.FirstOrDefault(c => c.Name == "监管者特写");
                    if (hunterClose is not null && (Math.Abs(hunterClose.Target.X - 2.4f) < 0.001f || Math.Abs(hunterClose.Target.X + 0.7f) < 0.001f || Math.Abs(hunterClose.Target.X - 0.7f) < 0.001f))
                    {
                        hunterClose.Position = new(-0.1f, 1.5f, -5.2f);
                        hunterClose.Target = new(-0.1f, 1.2f, 0);
                        migrated = true;
                    }
                    if (!loaded.Scene.CameraShots.Any(c => string.Equals(c.Trigger, nameof(AnimationTrigger.BpEnd), StringComparison.OrdinalIgnoreCase)))
                    {
                        loaded.Scene.CameraShots.Add(new CameraShotConfig { Name = "BP 全景", Mode = CameraMotionMode.Static, Position = new(1.9f, 1.9f, -11.2f), Target = new(1.9f, 1.25f, 0), Fov = 40, Trigger = nameof(AnimationTrigger.BpEnd) });
                        migrated = true;
                    }
                    var shaderCount = loaded.Scene.Shaders.Count;
                    SceneConfig.EnsureBuiltInShaders(loaded.Scene);
                    if (loaded.Scene.Shaders.Count != shaderCount) migrated = true;
                    // 亮度语义按数据版本在内存中转换，读操作不回写磁盘；
                    // 下一次保存会以新的 BaseBrightnessVersion 写入。
                    MigrateBaseBrightness(loaded.Scene);
                }
                if (migrated) await Helix3DUtils.WriteJsonAsync(path, loaded, ct);
                return loaded;
            }
            catch (JsonException ex)
            {
                LogWarning($"默认 3D 包读取失败，已重建：{path}", ex);
            }
        }
        var package = new Helix3DPackage { Id = "default", Name = "默认3D包", Description = "使用软件内置场景。" };
        package.Scene = SceneConfig.CreateDefault(BuiltinAssets.DefaultStageId);
        package.Scene.Id = "default-scene";
        package.Scene.Models.Add(new ModelInstance
        {
            Id = "builtin-stage", Name = "内置场景", AssetId = BuiltinAssets.DefaultStageId,
            Transform = new TransformValue { Position = new(0, 0, 0), Rotation = new(0, 0, 0), Scale = new(1, 1, 1) }
        });
        package.AssetIds.Add(BuiltinAssets.DefaultStageId);
        await Helix3DUtils.WriteJsonAsync(path, package, ct);
        return package;
    }

    /// <summary>列出所有本地3D包；默认包始终存在。</summary>
    public async Task<IReadOnlyList<Helix3DPackage>> ListAsync(CancellationToken ct = default)
    {
        await GetOrCreateDefaultAsync(ct);
        var result = new List<Helix3DPackage>();
        foreach (var file in Directory.EnumerateFiles(PackagesDir, "*.bp3d.json"))
        {
            try
            {
                var package = await Helix3DUtils.ReadJsonAsync<Helix3DPackage>(file, ct);
                if (package.FormatVersion == "v0" && package.Scene is not null)
                {
                    MigrateBaseBrightness(package.Scene);
                    result.Add(package);
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                LogWarning($"3D 包文件读取失败，已跳过：{file}", ex);
            }
        }
        return result.OrderByDescending(p => p.Id == "default").ThenBy(p => p.Name, StringComparer.CurrentCulture).ToArray();
    }

    /// <summary>读取当前活动包；找不到时回退到默认包。</summary>
    public async Task<Helix3DPackage> GetActiveAsync(CancellationToken ct = default)
    {
        var id = _settings.Settings.ActivePackageId;
        if (!string.IsNullOrWhiteSpace(id) && File.Exists(PathFor(id)))
        {
            try
            {
                var p = await Helix3DUtils.ReadJsonAsync<Helix3DPackage>(PathFor(id), ct);
                if (p.FormatVersion == "v0")
                {
                    if (p.Scene is not null) MigrateBaseBrightness(p.Scene);
                    LogInfo($"package active id={p.Id} name={p.Name} models={p.Scene?.Models.Count ?? 0}");
                    return p;
                }
            }
            catch (JsonException ex)
            {
                LogWarning($"活动 3D 包读取失败，回退默认包：{id}", ex);
            }
        }
        return await GetOrCreateDefaultAsync(ct);
    }

    /// <summary>设置当前活动包。</summary>
    public async Task SetActiveAsync(string id, CancellationToken ct = default)
    {
        _settings.Settings.ActivePackageId = id;
        await _settings.SaveAsync(ct);
    }

    /// <summary>规范化包资产引用并保存到本地包目录。</summary>
    public async Task SaveAsync(Helix3DPackage package, CancellationToken ct = default)
    {
        await _ioGate.WaitAsync(ct);
        try { await SaveCoreAsync(package, ct); }
        finally { _ioGate.Release(); }
    }

    private async Task SaveCoreAsync(Helix3DPackage package, CancellationToken ct)
    {
        await _assets.InitializeAsync(ct);
        package.FormatVersion = "v0";
        package.UpdatedUtc = DateTime.UtcNow;
        MigrateBaseBrightness(package.Scene);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in package.Scene.Models)
            if (!string.IsNullOrWhiteSpace(model.AssetId) && model.AssetId != BuiltinAssets.DefaultStageId) ids.Add(model.AssetId);
        if (!string.IsNullOrWhiteSpace(package.Scene.Shader.AssetId)) ids.Add(package.Scene.Shader.AssetId);
        if (!string.IsNullOrWhiteSpace(package.Scene.Shader.TextureAssetId)) ids.Add(package.Scene.Shader.TextureAssetId);
        package.AssetIds = ids.ToList();
        if (package.Scene.ActiveCameraShotId is not { Length: > 0 } || package.Scene.CameraShots.All(c => c.Id != package.Scene.ActiveCameraShotId))
            package.Scene.ActiveCameraShotId = package.Scene.CameraShots.FirstOrDefault()?.Id ?? "";
        if (package.Scene.Lights.Count == 0) package.Scene.Lights.Add(new LightConfig { Name = "补光", Kind = LightKind.Point, Intensity = 2f, Range = 8f });
        if (package.Scene.CameraShots.Count == 0) package.Scene.CameraShots.Add(new CameraShotConfig());
        await Helix3DUtils.WriteJsonAsync(PathFor(package.Id), package, ct);
        LogDebug($"package saved id={package.Id} models={package.Scene.Models.Count} lights={package.Scene.Lights.Count}");
        if (string.Equals(_settings.Settings.ActivePackageId, package.Id, StringComparison.Ordinal))
            ActiveSaved?.Invoke(package);
    }

    // 旧版基础亮度是 [0,3] 的倍率、默认 1；新版是 [-1,1] 的偏移、默认 0。
    // 旧值 1 映射到 0、0 映射到 -1、2 映射到 1，与现有渲染公式逐点等价。
    private static bool MigrateBaseBrightness(SceneConfig? scene)
    {
        if (scene is null || scene.BaseBrightnessVersion >= 1) return false;
        foreach (var model in scene.Models)
            model.BaseBrightness = FromLegacyBrightness(model.BaseBrightness);
        foreach (var key in scene.CharacterBaseBrightness.Keys.ToList())
            scene.CharacterBaseBrightness[key] = FromLegacyBrightness(scene.CharacterBaseBrightness[key]);
        scene.BaseBrightnessVersion = 1;
        return true;
    }

    private static float FromLegacyBrightness(float value)
    {
        var legacy = float.IsFinite(value) ? value : 1f;
        return Math.Clamp(legacy - 1f, -1f, 1f);
    }

    /// <summary>删除本地包；默认包不可删除。</summary>
    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        if (id == "default") throw new InvalidOperationException("默认3D包不能删除。");
        var file = PathFor(id);
        if (File.Exists(file)) File.Delete(file);
        if (_settings.Settings.ActivePackageId == id)
        {
            _settings.Settings.ActivePackageId = "default";
            await _settings.SaveAsync(ct);
        }
    }

    /// <summary>创建新3D包并写入包目录。</summary>
    public async Task<Helix3DPackage> CreateAsync(string name, CancellationToken ct = default)
    {
        var package = new Helix3DPackage { Name = string.IsNullOrWhiteSpace(name) ? "新3D包" : name.Trim() };
        package.Scene = SceneConfig.CreateDefault(BuiltinAssets.DefaultStageId);
        package.Scene.Name = package.Name;
        package.Scene.Models.Add(new ModelInstance { Name = "内置场景", AssetId = BuiltinAssets.DefaultStageId, Transform = new TransformValue { Scale = new(1, 1, 1) } });
        await SaveAsync(package, ct);
        return package;
    }

    /// <summary>复制一个包，资产继续共享只读库文件。</summary>
    public async Task<Helix3DPackage> DuplicateAsync(Helix3DPackage source, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(source, Helix3DUtils.JsonOptions);
        var copy = JsonSerializer.Deserialize<Helix3DPackage>(json, Helix3DUtils.JsonOptions)!;
        copy.Id = Guid.NewGuid().ToString("N");
        copy.Name = source.Name + " 副本";
        copy.CreatedUtc = copy.UpdatedUtc = DateTime.UtcNow;
        await SaveAsync(copy, ct);
        return copy;
    }

    /// <summary>导出 .bp3d（ZIP），包含包配置、全部非内置资产的目录树和入口索引。</summary>
    public async Task ExportAsync(Helix3DPackage package, string destinationPath, CancellationToken ct = default)
    {
        await SaveAsync(package, ct);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath))!);
        var temp = destinationPath + ".tmp-" + Guid.NewGuid().ToString("N");
        var used = new List<AssetEntry>();
        var snapshot = JsonSerializer.Deserialize<Helix3DPackage>(JsonSerializer.Serialize(package, Helix3DUtils.JsonOptions), Helix3DUtils.JsonOptions)!;
        snapshot.FormatVersion = "v0";
        snapshot.UpdatedUtc = DateTime.UtcNow;
        snapshot.AssetFiles.Clear();
        LogInfo($"package export start id={package.Id} assets={package.AssetIds.Count}");
        try
        {
            await using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, true))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, false))
            {
                foreach (var id in package.AssetIds.Distinct(StringComparer.Ordinal))
                {
                    if (id == BuiltinAssets.DefaultStageId) continue;
                    var entry = _assets.Find(id);
                    if (entry is null || entry.IsBuiltin) continue;
                    var dir = _assets.ResolveDirectory(entry);
                    if (!Directory.Exists(dir)) throw new FileNotFoundException($"资产 {entry.Name} 的文件缺失。");
                    foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        ct.ThrowIfCancellationRequested();
                        var rel = Helix3DUtils.ToRelative(dir, file);
                        var zipPath = $"assets/{id}/{rel}";
                        await AddFileAsync(zip, file, zipPath, ct);
                        if (file == _assets.ResolvePath(entry)) snapshot.AssetFiles[id] = rel;
                    }
                    used.Add(entry);
                }
                await AddTextAsync(zip, "package.json", JsonSerializer.Serialize(snapshot, Helix3DUtils.JsonOptions), ct);
                await AddTextAsync(zip, "assets.json", JsonSerializer.Serialize(used, Helix3DUtils.JsonOptions), ct);
                await AddTextAsync(zip, "README.txt", "Helix3D .bp3d v0\r\npackage.json 保存场景、灯光、着色、动画、相机与设置；assets.json 与 assets/ 保存全部外部资产。\r\n", ct);
            }
            File.Move(temp, destinationPath, true);
            LogInfo($"package export completed id={package.Id} usedAssets={used.Count}");
        }
        catch (Exception ex)
        {
            LogError($"package export failed id={package.Id}", ex);
            throw;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static async Task AddFileAsync(ZipArchive zip, string file, string entryName, CancellationToken ct)
    {
        var entry = zip.CreateEntry(entryName.Replace('\\', '/'), CompressionLevel.Optimal);
        await using var output = entry.Open();
        await using var input = File.OpenRead(file);
        await input.CopyToAsync(output, ct);
    }
    private static async Task AddTextAsync(ZipArchive zip, string name, string text, CancellationToken ct)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        await using var output = entry.Open();
        await using var writer = new StreamWriter(output, new System.Text.UTF8Encoding(false));
        await writer.WriteAsync(text.AsMemory(), ct);
    }

    /// <summary>解析并导入 .bp3d。仅接受格式版本 v0，重新映射资产 ID 并把资产按类别复制进资产库。</summary>
    public async Task<Helix3DPackage> ImportAsync(string sourcePath, CancellationToken ct = default)
    {
        await _assets.InitializeAsync(ct);
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("找不到3D包。", sourcePath);
        var temp = Path.Combine(PackagesDir, ".import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        var importedDirs = new List<string>();
        var registeredIds = new List<string>();
        LogInfo($"package import start source={sourcePath}");
        try
        {
            long total = 0;
            const long limit = 4L * 1024 * 1024 * 1024;
            const int maxEntries = 100_000;
            using (var zip = ZipFile.OpenRead(sourcePath))
            {
                if (zip.Entries.Count > maxEntries) throw new InvalidDataException("3D包文件数超过限制。");
                foreach (var e in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var name = e.FullName.Replace('\\', '/');
                    if (name.EndsWith('/')) continue;
                    var dest = Helix3DUtils.EnsureUnder(temp, Path.Combine(temp, name.Replace('/', Path.DirectorySeparatorChar)));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    total += await ExtractEntryAsync(e, dest, limit - total, ct);
                }
            }
            var pkgFile = Path.Combine(temp, "package.json");
            if (!File.Exists(pkgFile)) throw new InvalidDataException("3D包缺少 package.json。");
            Helix3DPackage package;
            try { package = await Helix3DUtils.ReadJsonAsync<Helix3DPackage>(pkgFile, ct); }
            catch (JsonException ex) { throw new InvalidDataException("3D包清单不是有效 JSON。", ex); }
            if (package.FormatVersion != "v0") throw new NotSupportedException($"不支持的3D包版本：{package.FormatVersion}");
            if (package.Scene is null) throw new InvalidDataException("3D包缺少场景。");
            var scene = package.Scene;
            if (scene.Models is null || scene.Lights is null || scene.CameraShots is null || scene.Shader is null || package.AssetFiles is null)
                throw new InvalidDataException("3D包清单缺少必要的场景配置。");
            if (scene.Models.Any(m => m is null) || scene.CameraShots.Any(c => c is null) || scene.Lights.Any(l => l is null))
                throw new InvalidDataException("3D包场景配置包含无效条目。");
            var entries = new List<AssetEntry>();
            var assetsFile = Path.Combine(temp, "assets.json");
            if (File.Exists(assetsFile))
            {
                try { entries = await Helix3DUtils.ReadJsonAsync<List<AssetEntry>>(assetsFile, ct) ?? []; }
                catch (JsonException ex) { throw new InvalidDataException("assets.json 损坏。", ex); }
                entries = entries.Where(entry => entry is not null).ToList();
            }
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            var newEntries = new List<(AssetEntry Entry, string FinalDir)>();
            foreach (var old in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (old.IsBuiltin || string.IsNullOrWhiteSpace(old.Id)) continue;
                // AssetEntry.Id 来自不可信清单，只允许单层目录名，且解析后必须位于解压目录内。
                if (old.Id is "." or ".." ||
                    old.Id.IndexOfAny(['/', '\\', ':', '\0']) >= 0 ||
                    old.Id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
                var assetsRoot = Path.Combine(temp, "assets");
                string sourceDir;
                try { sourceDir = Helix3DUtils.EnsureUnder(assetsRoot, Path.Combine(assetsRoot, old.Id)); }
                catch (InvalidDataException) { continue; }
                if (!Directory.Exists(sourceDir)) continue;
                var newId = Guid.NewGuid().ToString("N");
                var kind = Enum.IsDefined(old.Kind) ? old.Kind : AssetKind.Model;
                var finalDir = Helix3DUtils.EnsureUnder(_assets.Root, Path.Combine(_assets.Root, kind.ToString().ToLowerInvariant() + "s", newId));
                Directory.CreateDirectory(finalDir);
                importedDirs.Add(finalDir);
                foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
                {
                    var rel = Helix3DUtils.ToRelative(sourceDir, file);
                    var dest = Helix3DUtils.EnsureUnder(finalDir, Path.Combine(finalDir, rel));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(file, dest, true);
                }
                var mainRel = package.AssetFiles.TryGetValue(old.Id, out var m) && !string.IsNullOrWhiteSpace(m)
                    ? m
                    : string.IsNullOrWhiteSpace(old.RelativePath)
                        ? ""
                        : old.RelativePath.Replace('\\', '/')[(old.RelativePath.Replace('\\', '/').LastIndexOf('/') + 1)..];
                var mainPath = string.IsNullOrWhiteSpace(mainRel)
                    ? null
                    : Helix3DUtils.EnsureUnder(finalDir, Path.Combine(finalDir, mainRel.Replace('/', Path.DirectorySeparatorChar)));
                if (!File.Exists(mainPath))
                {
                    var first = Directory.EnumerateFiles(finalDir, "*", SearchOption.AllDirectories).FirstOrDefault();
                    if (first is null)
                    {
                        importedDirs.Remove(finalDir);
                        try { Directory.Delete(finalDir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                        continue;
                    }
                    mainPath = first;
                }
                map[old.Id] = newId;
                newEntries.Add((new AssetEntry
                {
                    Id = newId, Name = old.Name, Kind = kind, RelativePath = Helix3DUtils.ToRelative(_assets.Root, mainPath),
                    Source = "bp3d:" + package.Name, UpdatedUtc = DateTime.UtcNow
                }, finalDir));
            }
            foreach (var model in package.Scene.Models)
                if (map.TryGetValue(model.AssetId, out var mapped)) model.AssetId = mapped;
            if (map.TryGetValue(package.Scene.Shader.AssetId, out var shaderId)) package.Scene.Shader.AssetId = shaderId;
            if (map.TryGetValue(package.Scene.Shader.TextureAssetId, out var texId)) package.Scene.Shader.TextureAssetId = texId;
            package.AssetIds = package.Scene.Models.Select(m => m.AssetId)
                .Append(package.Scene.Shader.AssetId).Append(package.Scene.Shader.TextureAssetId)
                .Where(id => !string.IsNullOrWhiteSpace(id) && id != BuiltinAssets.DefaultStageId).Distinct().ToList();
            package.Id = Guid.NewGuid().ToString("N");
            package.Name = string.IsNullOrWhiteSpace(package.Name) ? "导入的3D包" : package.Name;
            package.CreatedUtc = package.UpdatedUtc = DateTime.UtcNow;
            package.AssetFiles.Clear();
            await _assets.AddImportedEntriesAsync(newEntries.Select(item => item.Entry).ToList(), ct);
            registeredIds = newEntries.Select(item => item.Entry.Id).ToList();
            await SaveAsync(package, ct);
            LogInfo($"package import completed id={package.Id} name={package.Name} assets={newEntries.Count}");
            return package;
        }
        catch (Exception ex)
        {
            LogError($"package import failed source={sourcePath}", ex);
            if (registeredIds.Count > 0)
            {
                try { await _assets.RemoveImportedEntriesAsync(registeredIds, CancellationToken.None); }
                catch (Exception cleanup) { LogError("package import failed to roll back asset index", cleanup); }
            }
            foreach (var dir in importedDirs)
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
                catch (Exception cleanup) { LogWarning($"package import failed to remove copied asset directory={dir}", cleanup); }
            }
            throw;
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (IOException) { }
        }
    }

    private static async Task<long> ExtractEntryAsync(ZipArchiveEntry entry, string destination, long remainingBytes, CancellationToken ct)
    {
        long written = 0;
        try
        {
            await using var input = entry.Open();
            await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            var buffer = new byte[81920];
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(), ct)) > 0)
            {
                written += read;
                if (written > remainingBytes) throw new InvalidDataException("3D包解压后超过 4 GB 限制。");
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            return written;
        }
        catch
        {
            try { if (File.Exists(destination)) File.Delete(destination); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
