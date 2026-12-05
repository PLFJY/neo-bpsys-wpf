using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models;
using neo_bpsys_wpf.Core.Models.Archives;
using neo_bpsys_wpf.Core.Models.SmartBpModule;
using neo_bpsys_wpf.Core.Services.Archives;
using neo_bpsys_wpf.Core.Services;
using neo_bpsys_wpf.Services.SmartBpModule;
using neo_bpsys_wpf.Tests.Infrastructure;
using Xunit;

namespace neo_bpsys_wpf.Tests.Services;

public sealed class SmartBpModuleArchiveImportTest : IDisposable
{
    private readonly string _root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        $"neo-bpsys-wpf-tests-{Guid.NewGuid():N}");
    private readonly string? _stateBackup;
    private readonly string? _movePendingBackup;
    private readonly bool _hadState;
    private readonly bool _hadMovePending;
    private readonly string? _transactionBackup;
    private readonly bool _hadTransaction;
    private readonly List<string> _pendingTestRoots = [];

    public SmartBpModuleArchiveImportTest()
    {
        Directory.CreateDirectory(_root);
        _hadState = File.Exists(SmartBpModuleManager.StateFilePath);
        if (_hadState)
        {
            _stateBackup = File.ReadAllText(SmartBpModuleManager.StateFilePath);
        }

        _hadMovePending = File.Exists(SmartBpModuleManager.MovePendingFilePath);
        if (_hadMovePending)
        {
            _movePendingBackup = File.ReadAllText(SmartBpModuleManager.MovePendingFilePath);
        }

        _hadTransaction = File.Exists(SmartBpModuleManager.TransactionFilePath);
        if (_hadTransaction)
            _transactionBackup = File.ReadAllText(SmartBpModuleManager.TransactionFilePath);

        Directory.CreateDirectory(AppConstants.AppDataPath);
        foreach (var statePath in new[]
        {
            SmartBpModuleManager.StateFilePath,
            SmartBpModuleManager.MovePendingFilePath,
            SmartBpModuleManager.TransactionFilePath
        })
        {
            if (File.Exists(statePath))
                File.Delete(statePath);
        }
    }

    [Fact]
    public async Task ImportArchiveAsync_AcceptsZipModuleArchive()
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var archivePath = Path.Combine(_root, "SmartBpModule.zip");
            CreateModuleArchive(archivePath, ArchiveFormat.Zip);
            var targetRoot = Path.Combine(_root, "installed-zip");

            var imported = await CreateManager().ImportArchiveAsync(archivePath, targetRoot);

            Assert.True(imported);
            Assert.True(File.Exists(Path.Combine(targetRoot, "component.json")));
        }, TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task ImportArchiveAsync_AcceptsSevenZipModuleArchive()
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var archivePath = Path.Combine(_root, "SmartBpModule.7z");
            CreateModuleArchive(archivePath, ArchiveFormat.SevenZip);
            var targetRoot = Path.Combine(_root, "installed-7z");

            var imported = await CreateManager().ImportArchiveAsync(archivePath, targetRoot);

            Assert.True(imported);
            Assert.True(File.Exists(Path.Combine(targetRoot, "component.json")));
        }, TimeSpan.FromSeconds(30));
    }

    /// <summary>从唯一一层压缩包包装目录中确定性识别模块根。</summary>
    [Fact]
    public async Task ImportArchiveAsync_AcceptsSingleWrapperDirectory()
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var wrapperRoot = Path.Combine(_root, "single-wrapper");
            var moduleRoot = CreateTestModuleDirectory("1.0.0", false, Path.Combine(wrapperRoot, "SmartBpModule"));
            var archivePath = Path.Combine(_root, "wrapped.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(wrapperRoot, archivePath);
            var targetRoot = Path.Combine(_root, "wrapped-install");

            Assert.True(await CreateManager().ImportArchiveAsync(archivePath, targetRoot));
            Assert.True(File.Exists(Path.Combine(targetRoot, "component.json")));
            Assert.True(Directory.Exists(moduleRoot));
        }, TimeSpan.FromSeconds(30));
    }

    /// <summary>模块包包含多个 component.json 时拒绝猜选根目录。</summary>
    [Fact]
    public async Task ImportArchiveAsync_RejectsAmbiguousModuleRoots()
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var wrapperRoot = Path.Combine(_root, "ambiguous-wrapper");
            CreateTestModuleDirectory("1.0.0", false, Path.Combine(wrapperRoot, "one"));
            CreateTestModuleDirectory("2.0.0", false, Path.Combine(wrapperRoot, "two"));
            var archivePath = Path.Combine(_root, "ambiguous.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(wrapperRoot, archivePath);
            var targetRoot = Path.Combine(_root, "ambiguous-install");
            using var manager = CreateManager();

            Assert.False(await manager.ImportArchiveAsync(archivePath, targetRoot));
            Assert.False(Directory.Exists(targetRoot));
            Assert.Contains("multiple component manifests", manager.LastFailureMessage, StringComparison.OrdinalIgnoreCase);
        }, TimeSpan.FromSeconds(30));
    }

    /// <summary>同一模块根的并发加载请求共享一份正在执行的加载任务。</summary>
    [Fact]
    public async Task LoadModuleFromDirectoryAsync_ReusesConcurrentSameTargetRequest()
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var moduleRoot = CreateTestModuleDirectory("1.0.0", false);
            using var manager = CreateManager();
            var first = manager.LoadModuleFromDirectoryAsync(moduleRoot);
            var duplicate = manager.LoadModuleFromDirectoryAsync(moduleRoot);

            Assert.Same(first, duplicate);
            Assert.True(await first);
            Assert.Equal(SmartBpModuleOperationStatus.Ready, manager.LastOperationStatus);
        }, TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task ImportArchiveAsync_WhenCurrentTargetIsLoaded_StagesImportForRestart()
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var targetRoot = Path.Combine(_root, "loaded-target");
            var initialArchivePath = Path.Combine(_root, "SmartBpModule-initial.zip");
            var updateArchivePath = Path.Combine(_root, "SmartBpModule-update.7z");
            CreateModuleArchive(initialArchivePath, ArchiveFormat.Zip);
            CreateModuleArchive(updateArchivePath, ArchiveFormat.SevenZip);
            var manager = CreateManager();
            Assert.True(await manager.ImportArchiveAsync(initialArchivePath, targetRoot));

            var imported = await manager.ImportArchiveAsync(updateArchivePath, targetRoot, "SettingsArchiveImport");

            Assert.True(imported);
            Assert.True(manager.IsRestartRequiredForPendingModuleImport);
            var pending = JsonSerializer.Deserialize<SmartBpModuleMovePendingState>(
                File.ReadAllText(SmartBpModuleManager.MovePendingFilePath));
            Assert.NotNull(pending);
            Assert.Equal(Path.GetFullPath(targetRoot), Path.GetFullPath(pending!.TargetRoot));
            Assert.True(Directory.Exists(pending.PreparedRoot));
            Assert.True(File.Exists(Path.Combine(targetRoot, "component.json")));
        }, TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task ImportArchiveAsync_WhenLoadedModuleMovesToDownloadTarget_StagesRestartAndTracksOldRoot()
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var sourceRoot = Path.Combine(_root, "loaded-source");
            var targetRoot = Path.Combine(_root, "new-download-target");
            var initialArchivePath = Path.Combine(_root, "SmartBpModule-initial-move.zip");
            var updateArchivePath = Path.Combine(_root, "SmartBpModule-update-move.7z");
            CreateModuleArchive(initialArchivePath, ArchiveFormat.Zip, "1.0.0");
            CreateModuleArchive(updateArchivePath, ArchiveFormat.SevenZip, "2.0.0");
            var manager = CreateManager();
            Assert.True(await manager.ImportArchiveAsync(initialArchivePath, sourceRoot));
            Assert.True(await manager.ImportArchiveAsync(updateArchivePath, targetRoot, "LiteDownload"));

            Assert.True(manager.IsRestartRequiredForPendingModuleImport);
            var pending = JsonSerializer.Deserialize<SmartBpModuleMovePendingState>(
                File.ReadAllText(SmartBpModuleManager.MovePendingFilePath));
            Assert.Equal(Path.GetFullPath(sourceRoot), Path.GetFullPath(pending!.SourceRoot));
            Assert.Equal(Path.GetFullPath(targetRoot), Path.GetFullPath(pending.TargetRoot));
            Assert.True(Directory.Exists(pending.PreparedRoot));
            Assert.False(Directory.Exists(targetRoot));
            Assert.Equal(Path.GetFullPath(sourceRoot), Path.GetFullPath(manager.ModuleRoot));
        }, TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task ImportArchiveAsync_PreservesDownloadedModelDirectories_WhenReplacingExistingTarget()
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var updateArchivePath = Path.Combine(_root, "SmartBpModule-update.7z");
            var targetRoot = Path.Combine(_root, "installed-with-models");
            CreateModuleArchive(updateArchivePath, ArchiveFormat.SevenZip, "2.0.0", includePackagedAssetDirectories: true);
            CopyTestDirectory(CreateTestModuleDirectory("1.0.0", includePackagedAssetDirectories: false), targetRoot);
            var paddleModel = Path.Combine(targetRoot, "OCRModels", "zh-cn-v5-mobile", "det", "inference.pdiparams");
            Directory.CreateDirectory(Path.GetDirectoryName(paddleModel)!);
            await File.WriteAllTextAsync(paddleModel, "downloaded-paddle");
            var cudaDll = Path.Combine(targetRoot, "Runtime", "Paddle", "cuda", "1.0", "package", "native", "dependency.dll");
            var cudaCache = Path.Combine(targetRoot, "Runtime", "Paddle", "Downloads", "NVIDIA", "installer.exe");
            var cudaDependency = Path.Combine(targetRoot, "Runtime", "Paddle", "Dependencies", "cuda11.8-cudnn8.9.6.50", "native", "cudart64_110.dll");
            var cudnnDependency = Path.Combine(targetRoot, "Runtime", "Paddle", "Dependencies", "cuda11.8-cudnn8.9.6.50", "native", "cudnn64_8.dll");
            var partialPackage = Path.Combine(targetRoot, "PaddleRuntimeDownload", "package.nupkg.download.part");
            var recognitionLog = Path.Combine(targetRoot, "RecognitionLogs", "session.log");
            foreach (var path in new[] { cudaDll, cudaCache, cudaDependency, cudnnDependency, partialPackage })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, "user-downloaded-content");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(recognitionLog)!);
            await File.WriteAllTextAsync(recognitionLog, "user-diagnostic");

            Assert.True(await CreateManager().ImportArchiveAsync(updateArchivePath, targetRoot));

            Assert.Contains("\"ModuleVersion\": \"2.0.0\"", await File.ReadAllTextAsync(Path.Combine(targetRoot, "component.json")));
            Assert.Equal("downloaded-paddle", await File.ReadAllTextAsync(paddleModel));
            foreach (var path in new[] { cudaDll, cudaCache, cudaDependency, cudnnDependency, partialPackage })
                Assert.Equal("user-downloaded-content", await File.ReadAllTextAsync(path));
            Assert.Equal("user-diagnostic", await File.ReadAllTextAsync(recognitionLog));
        }, TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task PendingArchiveImport_PreservesDownloadedModelDirectories_WhenCompletingAfterRestart()
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var targetRoot = Path.Combine(_root, "pending-with-models");
            var preparedRoot = CreatePendingTestModuleDirectory("2.0.0", includePackagedAssetDirectories: true);
            CopyTestDirectory(CreateTestModuleDirectory("1.0.0", includePackagedAssetDirectories: false), targetRoot);
            var tesseractData = Path.Combine(targetRoot, "OCRModels", "Tesseract", "tessdata", "chi_sim.traineddata");
            Directory.CreateDirectory(Path.GetDirectoryName(tesseractData)!);
            var downloadedTesseractData = Enumerable.Repeat((byte)0xD4, 2048).ToArray();
            await File.WriteAllBytesAsync(tesseractData, downloadedTesseractData);
            var cudaDependency = Path.Combine(targetRoot, "Runtime", "Paddle", "Dependencies", "cuda11.8-cudnn8.9.6.50", "native", "cudart64_110.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(cudaDependency)!);
            await File.WriteAllTextAsync(cudaDependency, "downloaded-cuda");
            Directory.CreateDirectory(AppConstants.AppDataPath);
            await File.WriteAllTextAsync(
                SmartBpModuleManager.StateFilePath,
                JsonSerializer.Serialize(
                    new SmartBpModuleState { ModuleRoot = targetRoot, InstallKind = "LocalDirectory" },
                    new JsonSerializerOptions { WriteIndented = true }));
            await File.WriteAllTextAsync(
                SmartBpModuleManager.MovePendingFilePath,
                JsonSerializer.Serialize(
                    new SmartBpModuleMovePendingState
                    {
                        SourceRoot = targetRoot,
                        TargetRoot = targetRoot,
                        PreparedRoot = preparedRoot,
                        InstallKind = "SettingsArchiveImport",
                        CreatedAt = DateTimeOffset.UtcNow
                    },
                    new JsonSerializerOptions { WriteIndented = true }));

            Assert.True(await CreateManager().TryLoadPersistedModuleAsync());

            Assert.Contains("\"ModuleVersion\": \"2.0.0\"", await File.ReadAllTextAsync(Path.Combine(targetRoot, "component.json")));
            Assert.Equal(downloadedTesseractData, await File.ReadAllBytesAsync(tesseractData));
            Assert.Equal("downloaded-cuda", await File.ReadAllTextAsync(cudaDependency));
            Assert.False(File.Exists(SmartBpModuleManager.MovePendingFilePath));
        }, TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task PendingPathChange_MigratesManagedModelsAndDeletesOldModuleAfterTargetLoads()
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var sourceRoot = CreateTestModuleDirectory("1.0.0", includePackagedAssetDirectories: false);
            var targetRoot = CreateTestModuleDirectory("2.0.0", includePackagedAssetDirectories: false);
            var sourceProfile = Path.Combine(sourceRoot, "OCRModels", "RapidOCR", "Models", "profile");
            Directory.CreateDirectory(sourceProfile);
            await File.WriteAllTextAsync(Path.Combine(sourceProfile, "det.onnx"), "active-det");
            await File.WriteAllTextAsync(Path.Combine(sourceProfile, "cls.onnx"), "active-cls");
            await File.WriteAllTextAsync(Path.Combine(sourceProfile, "rec.onnx"), "downloaded-model");
            await File.WriteAllTextAsync(Path.Combine(sourceProfile, "dict.txt"), "active-dictionary");
            var incompleteProfile = Path.Combine(targetRoot, "OCRModels", "RapidOCR", "Models", "profile");
            Directory.CreateDirectory(incompleteProfile);
            await File.WriteAllTextAsync(Path.Combine(incompleteProfile, "det.onnx"), "stale-det-only");
            await File.WriteAllTextAsync(Path.Combine(incompleteProfile, "target-only.txt"), "stale profile residue");

            var activeEnglishData = Enumerable.Repeat((byte)0xA1, 2048).ToArray();
            var targetChineseData = Enumerable.Repeat((byte)0xB2, 2048).ToArray();
            var staleEnglishData = Enumerable.Repeat((byte)0xC3, 2048).ToArray();
            var sourceTessdata = Path.Combine(sourceRoot, "OCRModels", "Tesseract", "tessdata");
            var targetTessdata = Path.Combine(targetRoot, "OCRModels", "Tesseract", "tessdata");
            Directory.CreateDirectory(sourceTessdata);
            Directory.CreateDirectory(targetTessdata);
            await File.WriteAllBytesAsync(Path.Combine(sourceTessdata, "eng.traineddata"), activeEnglishData);
            await File.WriteAllBytesAsync(Path.Combine(targetTessdata, "chi_sim.traineddata"), targetChineseData);
            await File.WriteAllBytesAsync(Path.Combine(targetTessdata, "eng.traineddata"), staleEnglishData);
            Directory.CreateDirectory(AppConstants.AppDataPath);
            await File.WriteAllTextAsync(
                SmartBpModuleManager.StateFilePath,
                JsonSerializer.Serialize(new SmartBpModuleState { ModuleRoot = targetRoot }));
            await File.WriteAllTextAsync(
                SmartBpModuleManager.MovePendingFilePath,
                JsonSerializer.Serialize(new SmartBpModuleMovePendingState
                {
                    SourceRoot = sourceRoot,
                    TargetRoot = targetRoot,
                    InstallKind = "DownloadDirectoryChange"
                }));

            Assert.True(await CreateManager().TryLoadPersistedModuleAsync());

            Assert.Equal("downloaded-model", await File.ReadAllTextAsync(Path.Combine(targetRoot, "OCRModels", "RapidOCR", "Models", "profile", "rec.onnx")));
            Assert.False(File.Exists(Path.Combine(targetRoot, "OCRModels", "RapidOCR", "Models", "profile", "target-only.txt")));
            Assert.Equal(activeEnglishData, await File.ReadAllBytesAsync(Path.Combine(targetTessdata, "eng.traineddata")));
            Assert.Equal(targetChineseData, await File.ReadAllBytesAsync(Path.Combine(targetTessdata, "chi_sim.traineddata")));
            Assert.False(Directory.Exists(sourceRoot));
            Assert.False(File.Exists(SmartBpModuleManager.MovePendingFilePath));
        }, TimeSpan.FromSeconds(30));
    }

    /// <summary>验证暂存包丢失不阻塞完整目标加载，也不丢弃原目录的用户模型。</summary>
    /// <param name="useSeparateSource">是否从另一个原目录迁移用户模型。</param>
    /// <returns>丢失暂存包后的启动恢复验证任务。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingPreparedDirectory_DoesNotBlockLoadingExistingTarget(bool useSeparateSource)
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var targetRoot = CreateTestModuleDirectory("1.0.0", includePackagedAssetDirectories: false);
            var sourceRoot = useSeparateSource ? CreateTestModuleDirectory("1.0.0", false) : targetRoot;
            var relativeModel = Path.Combine("OCRModels", "user", "model.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(sourceRoot, relativeModel))!);
            await File.WriteAllTextAsync(Path.Combine(sourceRoot, relativeModel), "keep-user-model");
            var missingPreparedRoot = Path.Combine(
                AppConstants.AppDataPath,
                "SmartBpModulePending",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(AppConstants.AppDataPath);
            await File.WriteAllTextAsync(
                SmartBpModuleManager.StateFilePath,
                JsonSerializer.Serialize(new SmartBpModuleState { ModuleRoot = targetRoot }));
            await File.WriteAllTextAsync(
                SmartBpModuleManager.MovePendingFilePath,
                JsonSerializer.Serialize(new SmartBpModuleMovePendingState
                {
                    SourceRoot = sourceRoot,
                    TargetRoot = targetRoot,
                    PreparedRoot = missingPreparedRoot,
                    InstallKind = "LiteDownload"
                }));

            Assert.True(await CreateManager().TryLoadPersistedModuleAsync());

            Assert.Equal("keep-user-model", await File.ReadAllTextAsync(Path.Combine(targetRoot, relativeModel)));
            Assert.False(File.Exists(SmartBpModuleManager.MovePendingFilePath));
        }, TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task ImportArchiveAsync_RejectsUnknownNonEmptyTargetAndPreservesUserFile()
    {
        var targetRoot = Path.Combine(_root, "unowned-target");
        var userFile = Path.Combine(targetRoot, "keep-me.txt");
        Directory.CreateDirectory(targetRoot);
        await File.WriteAllTextAsync(userFile, "user data");
        var archivePath = Path.Combine(_root, "SmartBpModule.zip");
        CreateModuleArchive(archivePath, ArchiveFormat.Zip);

        var imported = await CreateManager().ImportArchiveAsync(archivePath, targetRoot);

        Assert.False(imported);
        Assert.Equal("user data", await File.ReadAllTextAsync(userFile));
        Assert.False(File.Exists(Path.Combine(targetRoot, "component.json")));
    }

    /// <summary>拒绝把模块目标放在现有模块目录内，且不改变来源目录或状态。</summary>
    /// <returns>嵌套目标检查任务。</returns>
    [Fact]
    public async Task MigrateModuleRootPreferenceAsync_RejectsNestedTargetWithoutMutation()
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var sourceRoot = CreateTestModuleDirectory("1.0.0", includePackagedAssetDirectories: false);
            var targetRoot = Path.Combine(sourceRoot, "nested-target");
            Directory.CreateDirectory(AppConstants.AppDataPath);
            await File.WriteAllTextAsync(SmartBpModuleManager.StateFilePath,
                JsonSerializer.Serialize(new SmartBpModuleState { ModuleRoot = sourceRoot }));
            if (File.Exists(SmartBpModuleManager.MovePendingFilePath))
                File.Delete(SmartBpModuleManager.MovePendingFilePath);

            var manager = CreateManager();
            Assert.False(await manager.MigrateModuleRootPreferenceAsync(targetRoot));
            Assert.True(Directory.Exists(sourceRoot));
            Assert.False(Directory.Exists(targetRoot));
            Assert.Equal(sourceRoot, manager.ReadState()!.ModuleRoot);
            Assert.False(File.Exists(SmartBpModuleManager.MovePendingFilePath));
        }, TimeSpan.FromSeconds(30));
    }

    /// <summary>路径检查拒绝系统 Temp 根目录及其子目录作为模块目录。</summary>
    [Fact]
    public void IsUnsafeInstallPath_RejectsTemporaryDirectoryAndChildren()
    {
        var tempRoot = Path.GetFullPath(Path.GetTempPath());

        Assert.True(SmartBpModuleManager.IsUnsafeInstallPath(tempRoot));
        Assert.True(SmartBpModuleManager.IsUnsafeInstallPath(Path.Combine(tempRoot, "SmartBpModule")));
    }

    /// <summary>路径检查拒绝指向其他目录的符号链接和通过别名进入的子目录。</summary>
    [Fact]
    public void IsUnsafeInstallPath_RejectsReparsePointAliases()
    {
        var target = Path.Combine(_root, "real-module-directory");
        var alias = Path.Combine(_root, "module-alias");
        Directory.CreateDirectory(target);
        try
        {
            Directory.CreateSymbolicLink(alias, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Skip($"This environment cannot create directory symlinks: {ex.Message}");
            return;
        }

        try
        {
            Assert.True(SmartBpModuleManager.IsUnsafeInstallPath(alias));
            Assert.True(SmartBpModuleManager.IsUnsafeInstallPath(Path.Combine(alias, "nested")));
        }
        finally
        {
            Directory.Delete(alias);
        }
    }

    /// <summary>验证目标锁定时继续使用旧模块，下一次进程可恢复并提交暂存更新。</summary>
    /// <returns>重启安装恢复验证任务。</returns>
    [Fact]
    public async Task PendingArchiveImport_WhenTargetIsLocked_PreservesPendingAndRetriesBeforeLoading()
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var sourceRoot = CreateTestModuleDirectory("1.0.0", includePackagedAssetDirectories: false);
            var targetRoot = CreateTestModuleDirectory("1.0.0", includePackagedAssetDirectories: false);
            var preparedRoot = CreatePendingTestModuleDirectory("2.0.0", includePackagedAssetDirectories: false);
            Directory.CreateDirectory(AppConstants.AppDataPath);
            await File.WriteAllTextAsync(SmartBpModuleManager.StateFilePath,
                JsonSerializer.Serialize(new SmartBpModuleState { ModuleRoot = sourceRoot }));
            await File.WriteAllTextAsync(SmartBpModuleManager.MovePendingFilePath,
                JsonSerializer.Serialize(new SmartBpModuleMovePendingState
                {
                    SourceRoot = sourceRoot, TargetRoot = targetRoot, PreparedRoot = preparedRoot, InstallKind = "LiteDownload"
                }));
            using var manager = CreateManager();
            using (File.Open(Path.Combine(targetRoot, "component.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.True(await manager.TryLoadPersistedModuleAsync());
                Assert.True(manager.IsModuleLoaded);
                Assert.True(manager.IsRestartRequiredForPendingModuleImport);
                Assert.False(manager.IsModuleRepairRequired);
                var pendingTransaction = JsonSerializer.Deserialize<SmartBpModuleTransactionState>(
                    File.ReadAllText(SmartBpModuleManager.TransactionFilePath));
                Assert.NotNull(pendingTransaction);
                Assert.True(Directory.Exists(pendingTransaction!.StagingRoot));
                Assert.False(Directory.Exists(preparedRoot));
                Assert.True(File.Exists(SmartBpModuleManager.MovePendingFilePath));
                Assert.Equal(Path.GetFullPath(sourceRoot), Path.GetFullPath(manager.ModuleRoot));
                Assert.Equal("1.0.0", await File.ReadAllTextAsync(Path.Combine(targetRoot, "module-version.txt")));
            }
            manager.Dispose();
            using var restartedManager = CreateManager();
            var recovered = await restartedManager.TryLoadPersistedModuleAsync();
            Assert.True(recovered, $"{restartedManager.LastOperationStatus}: {restartedManager.LastFailureMessage}");
            Assert.False(restartedManager.IsRestartRequiredForPendingModuleImport);
            Assert.Equal(Path.GetFullPath(targetRoot), Path.GetFullPath(restartedManager.ModuleRoot));
            Assert.Equal("2.0.0", await File.ReadAllTextAsync(Path.Combine(targetRoot, "module-version.txt")));
        }, TimeSpan.FromSeconds(30));
    }

    /// <summary>验证显式迁移保留完整依赖树，并更新 CUDA 路径后才在下次加载时清理源目录。</summary>
    /// <returns>迁移和重启加载验证任务。</returns>
    [Fact]
    public async Task MigrateModuleRoot_PreservesDependenciesAndRelocatesCudaManifestBeforeSourceCleanup()
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var sourceRoot = CreateTestModuleDirectory("1.0.0", includePackagedAssetDirectories: false);
            var targetRoot = Path.Combine(_root, "migrated-module");
            var nativeRelative = Path.Combine("Runtime", "Paddle", "cuda", "1.0", "package", "native");
            var sourceNative = Path.Combine(sourceRoot, nativeRelative);
            Directory.CreateDirectory(sourceNative);
            await File.WriteAllTextAsync(Path.Combine(sourceNative, "dependency.dll"), "cuda-dependency");
            var manifestRelative = Path.Combine("Runtime", "Paddle", "cuda", "1.0", "package", "install.json");
            await File.WriteAllTextAsync(Path.Combine(sourceRoot, manifestRelative),
                JsonSerializer.Serialize(new { NativeDirectory = sourceNative, Verified = true }));
            var ridDependency = Path.Combine(sourceRoot, "runtimes", "win-x64", "native", "dependency.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(ridDependency)!);
            await File.WriteAllTextAsync(ridDependency, "rid-dependency");
            WriteTestOwnershipInventory(sourceRoot);
            Directory.CreateDirectory(AppConstants.AppDataPath);
            await File.WriteAllTextAsync(SmartBpModuleManager.StateFilePath,
                JsonSerializer.Serialize(new SmartBpModuleState { ModuleRoot = sourceRoot }));
            if (File.Exists(SmartBpModuleManager.MovePendingFilePath)) File.Delete(SmartBpModuleManager.MovePendingFilePath);

            Assert.True(await CreateManager().MigrateModuleRootPreferenceAsync(targetRoot));

            Assert.True(Directory.Exists(sourceRoot));
            Assert.Equal("cuda-dependency", await File.ReadAllTextAsync(Path.Combine(targetRoot, nativeRelative, "dependency.dll")));
            Assert.Equal("rid-dependency", await File.ReadAllTextAsync(Path.Combine(targetRoot, "runtimes", "win-x64", "native", "dependency.dll")));
            using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(targetRoot, manifestRelative)));
            Assert.Equal(Path.Combine(targetRoot, nativeRelative), manifest.RootElement.GetProperty("NativeDirectory").GetString());
            Assert.True(await CreateManager().TryLoadPersistedModuleAsync());
            Assert.False(Directory.Exists(sourceRoot));
            Assert.False(File.Exists(SmartBpModuleManager.MovePendingFilePath));
        }, TimeSpan.FromSeconds(30));
    }

    /// <summary>活动目录迁移等待重启期间新增模型与 CUDA 记录会在提交前同步。</summary>
    [Fact]
    public async Task MigrateModuleRoot_SynchronizesLatestAssetsBeforeRestartActivation()
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var sourceRoot = Path.Combine(_root, "late-sync-source");
            var targetRoot = Path.Combine(_root, "late-sync-target");
            var archivePath = Path.Combine(_root, "late-sync.zip");
            CreateModuleArchive(archivePath, ArchiveFormat.Zip);
            using var runningManager = CreateManager();
            Assert.True(await runningManager.ImportArchiveAsync(archivePath, sourceRoot));

            var model = Path.Combine(sourceRoot, "OCRModels", "custom", "model.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(model)!);
            await File.WriteAllTextAsync(model, "before-migration");
            var cudaRoot = Path.Combine(sourceRoot, "Runtime", "Paddle", "cuda", "1.0", "package");
            var nativeDirectory = Path.Combine(cudaRoot, "native");
            Directory.CreateDirectory(nativeDirectory);
            var dependency = Path.Combine(nativeDirectory, "dependency.dll");
            await File.WriteAllTextAsync(dependency, "old-dependency");
            var installManifest = Path.Combine(cudaRoot, "install.json");
            await File.WriteAllTextAsync(installManifest, JsonSerializer.Serialize(new { NativeDirectory = nativeDirectory, Generation = 1 }));

            Assert.True(await runningManager.MigrateModuleRootPreferenceAsync(targetRoot));
            await File.WriteAllTextAsync(model, "after-migration-preparation");
            await File.WriteAllTextAsync(dependency, "new-dependency");
            await File.WriteAllTextAsync(installManifest, JsonSerializer.Serialize(new { NativeDirectory = nativeDirectory, Generation = 2 }));
            File.SetLastWriteTimeUtc(model, DateTime.UtcNow.AddMinutes(1));
            File.SetLastWriteTimeUtc(dependency, DateTime.UtcNow.AddMinutes(1));
            File.SetLastWriteTimeUtc(installManifest, DateTime.UtcNow.AddMinutes(1));

            using var restartedManager = CreateManager();
            Assert.True(await restartedManager.TryLoadPersistedModuleAsync());
            Assert.Equal("after-migration-preparation", await File.ReadAllTextAsync(Path.Combine(targetRoot, "OCRModels", "custom", "model.bin")));
            Assert.Equal("new-dependency", await File.ReadAllTextAsync(Path.Combine(targetRoot, "Runtime", "Paddle", "cuda", "1.0", "package", "native", "dependency.dll")));
            using var relocatedManifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(targetRoot, "Runtime", "Paddle", "cuda", "1.0", "package", "install.json")));
            Assert.Equal(Path.Combine(targetRoot, "Runtime", "Paddle", "cuda", "1.0", "package", "native"), relocatedManifest.RootElement.GetProperty("NativeDirectory").GetString());
        }, TimeSpan.FromSeconds(30));
    }

    /// <summary>候选发布文件不得静默覆盖目录中同名的未知用户文件。</summary>
    [Fact]
    public async Task ImportArchiveAsync_RejectsUnknownTargetFileThatConflictsWithRelease()
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var targetRoot = CreateTestModuleDirectory("1.0.0", false);
            var conflictPath = Path.Combine(targetRoot, "new-release-file.txt");
            await File.WriteAllTextAsync(conflictPath, "user-owned");
            var candidateRoot = CreateTestModuleDirectory("2.0.0", false);
            await File.WriteAllTextAsync(Path.Combine(candidateRoot, "new-release-file.txt"), "release-owned");
            WriteTestIntegrity(candidateRoot);
            WriteTestOwnershipInventory(candidateRoot);
            var archivePath = Path.Combine(_root, "unknown-conflict.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(candidateRoot, archivePath);
            using var manager = CreateManager();

            Assert.False(await manager.ImportArchiveAsync(archivePath, targetRoot));
            Assert.Equal("user-owned", await File.ReadAllTextAsync(conflictPath));
            Assert.Equal("1.0.0", await File.ReadAllTextAsync(Path.Combine(targetRoot, "module-version.txt")));
        }, TimeSpan.FromSeconds(30));
    }

    /// <summary>验证缺失、截断、等长损坏和坏清单均在加载前被拒绝，并可保留模型原地修复。</summary>
    /// <param name="damage">文件损坏方式。</param>
    /// <returns>修复验证任务。</returns>
    [Theory]
    [InlineData("missing")]
    [InlineData("truncated")]
    [InlineData("same-size-corruption")]
    [InlineData("invalid-manifest")]
    [InlineData("oversized-manifest")]
    public async Task DamagedInstallation_IsRejectedBeforeLoadingAndCanBeRepairedWithoutRestart(string damage)
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var targetRoot = CreateTestModuleDirectory("1.0.0", false);
            var manifest = JsonSerializer.Deserialize<SmartBpModuleManifest>(
                await File.ReadAllTextAsync(Path.Combine(targetRoot, "component.json")))!;
            await File.WriteAllTextAsync(SmartBpModuleManager.StateFilePath, JsonSerializer.Serialize(new SmartBpModuleState
            {
                SchemaVersion = 2,
                ModuleRoot = targetRoot,
                PreferredModuleRoot = targetRoot,
                ModuleVersion = manifest.ModuleVersion,
                RuntimeAbiVersion = manifest.RuntimeAbiVersion,
                Rid = manifest.Rid,
                LastLoadedSuccessfully = true,
                LastKnownGoodInstallation = new SmartBpLastKnownGoodInstallation
                {
                    ModuleRoot = targetRoot,
                    ModuleVersion = manifest.ModuleVersion,
                    RuntimeAbiVersion = manifest.RuntimeAbiVersion,
                    Rid = manifest.Rid,
                    ContentFingerprint = "test-last-known-good-fingerprint",
                    OwnedFiles = manifest.Integrity!.Files.Select(file => file.Path).Append("component.json").ToList(),
                    ActivatedAt = DateTimeOffset.UtcNow
                }
            }));
            var versionFile = Path.Combine(targetRoot, "module-version.txt");
            switch (damage)
            {
                case "missing": File.Delete(versionFile); break;
                case "truncated": await File.WriteAllTextAsync(versionFile, "1"); break;
                case "same-size-corruption": await File.WriteAllTextAsync(versionFile, "9.9.9"); break;
                case "invalid-manifest": await File.WriteAllTextAsync(Path.Combine(targetRoot, "component.json"), "{"); break;
                case "oversized-manifest":
                    using (var stream = File.OpenWrite(Path.Combine(targetRoot, "component.json")))
                        stream.SetLength(SmartBpModuleConstants.MaxManifestBytes + 1L);
                    break;
            }
            var modelFile = Path.Combine(targetRoot, "OCRModels", "user", "model.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(modelFile)!);
            await File.WriteAllTextAsync(modelFile, "user-model");
            var manager = CreateManager();
            Assert.False(await manager.LoadModuleFromDirectoryAsync(targetRoot));
            Assert.True(manager.IsModuleRepairRequired);
            Assert.NotEmpty(manager.LastFailureMessage);

            var archive = Path.Combine(_root, "repair.zip");
            CreateModuleArchive(archive, ArchiveFormat.Zip);
            Assert.True(await manager.ImportArchiveAsync(archive, targetRoot));
            Assert.False(manager.IsRestartRequiredForPendingModuleImport);
            Assert.False(manager.IsModuleRepairRequired);
            Assert.Equal("1.0.0", manager.LoadedModuleVersion);
            Assert.Equal("1.0.0", await File.ReadAllTextAsync(versionFile));
            Assert.Equal("user-model", await File.ReadAllTextAsync(modelFile));
        }, TimeSpan.FromSeconds(30));
    }

    /// <summary>验证新旧迁移标记均能从完整来源恢复模块和截断模型，成功后再清理来源。</summary>
    /// <param name="installKind">迁移标记的来源标签。</param>
    /// <param name="damageStaticFile">是否同时损坏模块发布文件。</param>
    /// <returns>启动恢复验证任务。</returns>
    [Theory]
    [InlineData(null, true)]
    [InlineData("PathMigrationPending", true)]
    [InlineData("PathMigrationPending", false)]
    public async Task InterruptedMigration_RestoresStaticFilesAndTruncatedModelsFromSource(string? installKind, bool damageStaticFile)
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var sourceRoot = CreateTestModuleDirectory("1.0.0", false);
            var targetRoot = Path.Combine(_root, "interrupted-target");
            CopyTestDirectory(sourceRoot, targetRoot);
            if (damageStaticFile) await File.WriteAllTextAsync(Path.Combine(targetRoot, "module-version.txt"), "9.9.9");
            var relativeModel = Path.Combine("OCRModels", "user", "model.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(sourceRoot, relativeModel))!);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(targetRoot, relativeModel))!);
            await File.WriteAllTextAsync(Path.Combine(sourceRoot, relativeModel), "complete-model");
            await File.WriteAllTextAsync(Path.Combine(targetRoot, relativeModel), "broken");
            Directory.CreateDirectory(AppConstants.AppDataPath);
            await File.WriteAllTextAsync(SmartBpModuleManager.StateFilePath,
                JsonSerializer.Serialize(new SmartBpModuleState { ModuleRoot = sourceRoot }));
            await File.WriteAllTextAsync(SmartBpModuleManager.MovePendingFilePath,
                JsonSerializer.Serialize(new SmartBpModuleMovePendingState
                {
                    SourceRoot = sourceRoot, TargetRoot = targetRoot, InstallKind = installKind
                }));

            var manager = CreateManager();
            Assert.True(await manager.TryLoadPersistedModuleAsync());
            Assert.Equal("1.0.0", await File.ReadAllTextAsync(Path.Combine(targetRoot, "module-version.txt")));
            Assert.Equal("complete-model", await File.ReadAllTextAsync(Path.Combine(targetRoot, relativeModel)));
            Assert.False(Directory.Exists(sourceRoot));
            Assert.False(File.Exists(SmartBpModuleManager.MovePendingFilePath));
            Assert.Equal(targetRoot, manager.ReadState()!.ModuleRoot);
        }, TimeSpan.FromSeconds(30));
    }

    /// <summary>验证双方残缺时不循环要求重启，仍可通过导入包修复并保留已有模型。</summary>
    /// <returns>无完整来源的修复验证任务。</returns>
    [Fact]
    public async Task InterruptedMigration_WithoutCompleteSourceAllowsArchiveRepairAndRetainsModels()
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var sourceRoot = CreateTestModuleDirectory("1.0.0", false);
            var targetRoot = Path.Combine(_root, "broken-target");
            CopyTestDirectory(sourceRoot, targetRoot);
            File.Delete(Path.Combine(sourceRoot, "module-version.txt"));
            File.Delete(Path.Combine(targetRoot, "module-version.txt"));
            var sourceModel = Path.Combine(sourceRoot, "OCRModels", "user", "model.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(sourceModel)!);
            await File.WriteAllTextAsync(sourceModel, "keep-model");
            Directory.CreateDirectory(AppConstants.AppDataPath);
            await File.WriteAllTextAsync(SmartBpModuleManager.MovePendingFilePath,
                JsonSerializer.Serialize(new SmartBpModuleMovePendingState { SourceRoot = sourceRoot, TargetRoot = targetRoot }));
            var manager = CreateManager();
            Assert.False(await manager.TryLoadPersistedModuleAsync());
            Assert.True(manager.IsModuleRepairRequired);
            Assert.False(manager.IsRestartRequiredForPendingModuleImport);
            Assert.True(Directory.Exists(sourceRoot));

            var archive = Path.Combine(_root, "repair.zip");
            CreateModuleArchive(archive, ArchiveFormat.Zip);
            Assert.True(await manager.ImportArchiveAsync(archive, targetRoot));
            Assert.Equal("keep-model", await File.ReadAllTextAsync(Path.Combine(targetRoot, "OCRModels", "user", "model.bin")));
            Assert.False(File.Exists(SmartBpModuleManager.MovePendingFilePath));
        }, TimeSpan.FromSeconds(30));
    }

    /// <summary>验证旧包缺少关键组件时被拒绝，且旧清单不被自动改写。</summary>
    [Fact]
    public void LegacyModuleWithoutInventory_UsesProbesAndDoesNotRewriteManifest()
    {
        var moduleRoot = CreateTestModuleDirectory("1.0.0", false);
        var manifestPath = Path.Combine(moduleRoot, "component.json");
        var manifest = JsonSerializer.Deserialize<SmartBpModuleManifest>(File.ReadAllText(manifestPath))!;
        manifest.Integrity = null;
        var json = JsonSerializer.Serialize(manifest);
        File.WriteAllText(manifestPath, json);
        File.Delete(Path.Combine(moduleRoot, SmartBpModuleConstants.OwnershipManifestFileName));
        // 旧格式的入口和清单都在，但缺少原生 CPU 运行库和资源时不能误判为完整。
        Assert.False(CreateManager().ValidateModuleDirectory(moduleRoot, false, out _, out var error));
        Assert.NotEmpty(error);
        Assert.Equal(json, File.ReadAllText(manifestPath));
    }

    /// <summary>验证不完整的归档不能替换现有安装或覆盖用户模型。</summary>
    /// <returns>安装前完整性校验任务。</returns>
    [Fact]
    public async Task IncompleteArchive_DoesNotReplaceExistingModule()
    {
        await WpfTestThread.RunAsync(async () =>
        {
            var targetRoot = CreateTestModuleDirectory("1.0.0", false);
            var candidateRoot = CreateTestModuleDirectory("2.0.0", false);
            File.Delete(Path.Combine(candidateRoot, "module-version.txt"));
            var archive = Path.Combine(_root, "incomplete.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(candidateRoot, archive);

            var manager = CreateManager();
            Assert.False(await manager.ImportArchiveAsync(archive, targetRoot));
            Assert.False(manager.IsRestartRequiredForPendingModuleImport);
            Assert.Equal("1.0.0", await File.ReadAllTextAsync(Path.Combine(targetRoot, "module-version.txt")));
            Assert.True(manager.ValidateModuleDirectory(targetRoot, false, out _, out _));
        }, TimeSpan.FromSeconds(30));
    }

    public void Dispose()
    {
        foreach (var pendingTestRoot in _pendingTestRoots)
        {
            if (!Directory.Exists(pendingTestRoot))
                continue;
            try { Directory.Delete(pendingTestRoot, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        if (Directory.Exists(_root))
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        Directory.CreateDirectory(AppConstants.AppDataPath);
        if (_hadState && _stateBackup != null)
        {
            File.WriteAllText(SmartBpModuleManager.StateFilePath, _stateBackup);
        }
        else if (File.Exists(SmartBpModuleManager.StateFilePath))
        {
            File.Delete(SmartBpModuleManager.StateFilePath);
        }

        if (_hadMovePending && _movePendingBackup != null)
        {
            File.WriteAllText(SmartBpModuleManager.MovePendingFilePath, _movePendingBackup);
        }
        else if (File.Exists(SmartBpModuleManager.MovePendingFilePath))
        {
            File.Delete(SmartBpModuleManager.MovePendingFilePath);
        }
        if (_hadTransaction && _transactionBackup != null)
        {
            File.WriteAllText(SmartBpModuleManager.TransactionFilePath, _transactionBackup);
        }
        else if (File.Exists(SmartBpModuleManager.TransactionFilePath))
        {
            File.Delete(SmartBpModuleManager.TransactionFilePath);
        }
    }

    private SmartBpModuleManager CreateManager()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(Mock.Of<ISharedDataService>());
        services.AddSingleton(Mock.Of<IWindowCaptureService>());
        services.AddSingleton(Mock.Of<IFilePickerService>());
        services.AddSingleton(Mock.Of<ISettingsHostService>(service => service.Settings == new Settings()));
        services.AddSingleton(Mock.Of<ISmartBpOcrModelPathProvider>(provider => provider.RootDirectory == _root));
        var provider = services.BuildServiceProvider();

        return new SmartBpModuleManager(
            provider,
            NullLogger<SmartBpModuleManager>.Instance,
            provider.GetRequiredService<ISettingsHostService>(),
            new SevenZipArchiveService(),
            new FileDownloadService(() => new HttpClient()));
    }

    private void CreateModuleArchive(
        string archivePath,
        ArchiveFormat format,
        string moduleVersion = "1.0.0",
        bool includePackagedAssetDirectories = false)
    {
        var moduleRoot = CreateTestModuleDirectory(moduleVersion, includePackagedAssetDirectories);
        var files = Directory.EnumerateFiles(moduleRoot, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Assert.NotEmpty(files);

        if (format == ArchiveFormat.Zip)
        {
            System.IO.Compression.ZipFile.CreateFromDirectory(moduleRoot, archivePath);
            return;
        }

        var sevenZipExe = Path.Combine(AppContext.BaseDirectory, "Tools", "7Zip", "7z.exe");
        if (!File.Exists(sevenZipExe))
            throw new FileNotFoundException("Test requires 7z.exe at: " + sevenZipExe, sevenZipExe);

        var psi = new ProcessStartInfo(sevenZipExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = moduleRoot
        };
        psi.ArgumentList.Add("a");
        psi.ArgumentList.Add("-t7z");
        psi.ArgumentList.Add(archivePath);
        psi.ArgumentList.Add(".");
        psi.ArgumentList.Add("-y");
        var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start 7z.exe");
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"7z.exe packing failed with exit code {process.ExitCode}");
    }

    private string CreateTestModuleDirectory(string moduleVersion, bool includePackagedAssetDirectories, string? moduleRootOverride = null)
    {
        var moduleRoot = moduleRootOverride ?? Path.Combine(_root, "module-source", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(moduleRoot);
        var testAssemblyPath = typeof(neo_bpsys_wpf.SmartBp.Module.SmartBpModuleEntryPoint).Assembly.Location;
        File.Copy(
            testAssemblyPath,
            Path.Combine(moduleRoot, SmartBpModuleConstants.EntryAssemblyName),
            overwrite: true);
        File.WriteAllText(Path.Combine(moduleRoot, "module-version.txt"), moduleVersion);
        File.WriteAllText(Path.Combine(moduleRoot, "Sdcb.PaddleOCR.dll"), "test module payload");
        if (includePackagedAssetDirectories)
        {
            var packagedOcrAsset = Path.Combine(moduleRoot, "OCRModels", "packaged", "model.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(packagedOcrAsset)!);
            File.WriteAllText(packagedOcrAsset, "packaged-ocr");
            // 同名归档内容不能覆盖用户已有的 CUDA/Paddle 运行库或下载缓存。
            foreach (var relativePath in new[]
            {
                "Runtime/Paddle/cuda/1.0/package/native/dependency.dll",
                "Runtime/Paddle/Dependencies/cuda11.8-cudnn8.9.6.50/native/cudart64_110.dll",
                "Runtime/Paddle/Dependencies/cuda11.8-cudnn8.9.6.50/native/cudnn64_8.dll",
                "Runtime/Paddle/Downloads/NVIDIA/installer.exe",
                "PaddleRuntimeDownload/package.nupkg.download.part"
            })
            {
                var packagedAsset = Path.Combine(moduleRoot, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(packagedAsset)!);
                File.WriteAllText(packagedAsset, "packaged-runtime");
            }
        }

        File.WriteAllText(
            Path.Combine(moduleRoot, "component.json"),
            $$"""
            {
              "ComponentId": "SmartBpModule",
              "ModuleVersion": "{{moduleVersion}}",
              "RuntimeAbiVersion": 1,
              "Rid": "win-x64",
              "EntryAssembly": "neo-bpsys-wpf.SmartBp.Module.dll",
              "EntryType": "neo_bpsys_wpf.SmartBp.Module.SmartBpModuleEntryPoint"
            }
            """);
        WriteTestIntegrity(moduleRoot);
        WriteTestOwnershipInventory(moduleRoot);
        return moduleRoot;
    }

    private string CreatePendingTestModuleDirectory(string moduleVersion, bool includePackagedAssetDirectories)
    {
        var pendingParent = Path.Combine(AppConstants.AppDataPath, "SmartBpModulePending");
        var moduleRoot = Path.Combine(pendingParent, Guid.NewGuid().ToString("N"));
        _pendingTestRoots.Add(moduleRoot);
        return CreateTestModuleDirectory(moduleVersion, includePackagedAssetDirectories, moduleRoot);
    }

    private static void WriteTestOwnershipInventory(string moduleRoot)
    {
        var moduleManifest = JsonSerializer.Deserialize<SmartBpModuleManifest>(File.ReadAllText(Path.Combine(moduleRoot, "component.json")))!;
        var managedAssetRoots = new[]
        {
            "OCRModels/", "tessdata/", "AI/", "RecognitionLogs/", "Runtime/Paddle/cuda/", "Runtime/Paddle/Dependencies/",
            "Runtime/Paddle/Downloads/", "PaddleRuntimeDownload/"
        };
        var filePaths = Directory.EnumerateFiles(moduleRoot, "*", SearchOption.AllDirectories)
            .Where(file => !string.Equals(Path.GetFileName(file), SmartBpModuleConstants.OwnershipManifestFileName, StringComparison.OrdinalIgnoreCase))
            .Select(file => Path.GetRelativePath(moduleRoot, file).Replace('\\', '/'))
            .Where(relative => !managedAssetRoots.Any(root => relative.StartsWith(root, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        var lines = new[]
        {
            $"SmartBpModuleOwnership={SmartBpModuleConstants.OwnershipManifestVersion}",
            $"ComponentId={SmartBpModuleConstants.ComponentId}",
            $"ModuleVersion={moduleManifest.ModuleVersion}",
            $"RuntimeAbiVersion={SmartBpModuleConstants.RuntimeAbiVersion}",
            $"EntryAssembly={SmartBpModuleConstants.EntryAssemblyName}",
            "EntryType=neo_bpsys_wpf.SmartBp.Module.SmartBpModuleEntryPoint",
            "Files:"
        }.Concat(filePaths);
        File.WriteAllLines(Path.Combine(moduleRoot, SmartBpModuleConstants.OwnershipManifestFileName), lines, new System.Text.UTF8Encoding(false));
    }

    private static void WriteTestIntegrity(string moduleRoot)
    {
        var manifestPath = Path.Combine(moduleRoot, "component.json");
        var manifest = JsonSerializer.Deserialize<SmartBpModuleManifest>(File.ReadAllText(manifestPath))!;
        manifest.Integrity = new SmartBpModuleIntegrity
        {
            Version = 1,
            Files = Directory.EnumerateFiles(moduleRoot, "*", SearchOption.AllDirectories)
                .Where(file => file != manifestPath && !new[] { "OCRModels/", "tessdata/", "AI/", "RecognitionLogs/", "Runtime/Paddle/cuda/", "Runtime/Paddle/Dependencies/", "Runtime/Paddle/Downloads/", "PaddleRuntimeDownload/" }
                    .Any(root => Path.GetRelativePath(moduleRoot, file).Replace('\\', '/').StartsWith(root, StringComparison.OrdinalIgnoreCase)))
                .Select(file => new SmartBpModuleFile
                {
                    Path = Path.GetRelativePath(moduleRoot, file).Replace('\\', '/'),
                    Size = new FileInfo(file).Length,
                    Sha256 = SmartBpModuleManager.ComputeSha256(file)
                }).ToList()
        };
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void CopyTestDirectory(string source, string target)
    {
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }
}
