using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Models;
using neo_bpsys_wpf.Services;
using neo_bpsys_wpf.Tests.Controls;
using neo_bpsys_wpf.Controls.Modern.Motion;
using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace neo_bpsys_wpf.Tests.Services;

/// <summary>验证设置重置的持久化、订阅和退役接口边界。</summary>
[Collection(WpfUiCollectionDefinition.Name)]
public class SettingsHostServiceTest : IDisposable
{
    private readonly PageTransitionAnimationMode _previousMotionMode = ApplicationMotion.Mode;

    /// <summary>恢复测试前的应用 Motion 投影，避免设置替换影响其他控件验证。</summary>
    public void Dispose() => ApplicationMotion.Mode = _previousMotionMode;

    /// <summary>重置恢复默认值，旧接口不写文件，旧设置不再发布事件。</summary>
    /// <returns>验证完成的任务。</returns>
    [Fact]
    public async Task ResetPersistsDefaultsAndReplacesSettingsWithoutMigratingOrChangingLayouts()
    {
        var root = Path.Combine(Path.GetTempPath(), "settings-reset-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var configPath = Path.Combine(root, "Config.json");
            var layoutPath = Path.Combine(root, "layout.json");
            await File.WriteAllTextAsync(layoutPath, "unchanged");
            var migration = new Mock<ILegacyV2StartupMigrationService>(MockBehavior.Strict);
            var service = new SettingsHostService(NullLogger<SettingsHostService>.Instance, migration.Object, configPath);
            await File.WriteAllTextAsync(configPath, "{\"Version\":null}");
#pragma warning disable CS0618 // Verify the intentionally retained compatibility contract.
            var retired = new SettingsMigrationService(NullLogger<SettingsMigrationService>.Instance);
            Assert.False(retired.IsLegacyConfig(configPath));
            var retiredResult = await retired.MigrateLegacyConfigToV3Async(configPath, new System.Threading.CancellationToken(true));
            Assert.False(retiredResult.Success);
            Assert.False(retiredResult.Migrated);
            Assert.Contains("retired", retiredResult.ErrorMessage);
            await service.ResetConfigAsync((FrontedWindowType)(-1));
#pragma warning restore CS0618
            Assert.Equal("{\"Version\":null}", await File.ReadAllTextAsync(configPath));
            Assert.Equal(2, Directory.GetFiles(root).Length);
            var defaults = new Settings();
            var previous = new Settings { GhProxyMirror = "custom", Language = LanguageKey.en_US };
            if (Equals(previous.CultureInfo, defaults.CultureInfo)) previous.Language = LanguageKey.ja_JP;
            service.Settings = previous;
            var changes = 0;
            var languages = 0;
            service.SettingsChanged += (_, _) => changes++;
            service.LanguageSettingChanged += (_, args) => languages++;

            await service.ResetConfigAsync();

            Assert.NotSame(previous, service.Settings);
            Assert.Equal(defaults.GhProxyMirror, service.Settings.GhProxyMirror);
            Assert.Equal(defaults.Language, service.Settings.Language);
            Assert.Equal(1, changes);
            Assert.Equal(1, languages);
            var persisted = System.Text.Json.JsonSerializer.Deserialize<Settings>(await File.ReadAllTextAsync(configPath));
            Assert.Equal(defaults.GhProxyMirror, persisted!.GhProxyMirror);
            Assert.Equal(defaults.Version, persisted.Version);
            previous.Language = LanguageKey.zh_Hans;
            Assert.Equal(1, languages);
            Assert.Equal("unchanged", await File.ReadAllTextAsync(layoutPath));
            migration.VerifyNoOtherCalls();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>旧版配置升级时按默认开启 A8 优化并写回新版本；新版配置中的显式关闭保持不变。</summary>
    /// <returns>验证完成的任务。</returns>
    [Fact]
    public async Task LoadConfigMigratesHardwareAlphaDefaultOnlyForOlderVersions()
    {
        var root = Path.Combine(Path.GetTempPath(), "settings-migrate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var configPath = Path.Combine(root, "Config.json");
            var migration = new Mock<ILegacyV2StartupMigrationService>(MockBehavior.Strict);
            var service = new SettingsHostService(NullLogger<SettingsHostService>.Instance, migration.Object, configPath);
            await File.WriteAllTextAsync(
                configPath,
                "{\"Version\":3,\"IsHardwareAlphaFrontedEnabled\":false}");

            await service.LoadConfig();

            Assert.True(service.Settings.IsHardwareAlphaFrontedEnabled);
            Assert.Equal(4, service.Settings.Version);
            var migrated = System.Text.Json.JsonSerializer.Deserialize<Settings>(
                await File.ReadAllTextAsync(configPath));
            Assert.NotNull(migrated);
            Assert.True(migrated.IsHardwareAlphaFrontedEnabled);
            Assert.Equal(4, migrated.Version);

            await File.WriteAllTextAsync(
                configPath,
                "{\"Version\":4,\"IsHardwareAlphaFrontedEnabled\":false}");

            await service.LoadConfig();

            Assert.False(service.Settings.IsHardwareAlphaFrontedEnabled);
            migration.VerifyNoOtherCalls();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
    /// <summary>动画迁移以实际字段存在性为准，新值优先，写回后只保留新配置。</summary>
    /// <param name="fields">输入动画字段。</param>
    /// <param name="expected">期望模式，null 表示首次系统偏好。</param>
    /// <returns>持久化和再次加载验证任务。</returns>
    [Theory]
    [InlineData("", null)]
    [InlineData(" ,\"IsPageTransitionAnimationEnabled\":true", PageTransitionAnimationMode.Fast)]
    [InlineData(" ,\"IsPageTransitionAnimationEnabled\":false", PageTransitionAnimationMode.Disabled)]
    [InlineData(" ,\"PageTransitionAnimationMode\":0,\"IsPageTransitionAnimationEnabled\":false", PageTransitionAnimationMode.Standard)]
    [InlineData(" ,\"PageTransitionAnimationMode\":1", PageTransitionAnimationMode.Fast)]
    [InlineData(" ,\"PageTransitionAnimationMode\":2", PageTransitionAnimationMode.Disabled)]
    public async Task MotionMigrationPersistsOnlyExplicitApplicationMode(string fields, PageTransitionAnimationMode? expected)
    {
        var root = Path.Combine(Path.GetTempPath(), "motion-migration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "Config.json");
            await File.WriteAllTextAsync(path, "{\"Version\":4" + fields + "}");
            var migration = new Mock<ILegacyV2StartupMigrationService>(MockBehavior.Strict);
            var service = new SettingsHostService(NullLogger<SettingsHostService>.Instance, migration.Object, path);
            await service.LoadConfig();
            var mode = expected ?? (System.Windows.SystemParameters.ClientAreaAnimation
                ? PageTransitionAnimationMode.Fast : PageTransitionAnimationMode.Disabled);
            Assert.Equal(mode, service.Settings.PageTransitionAnimationMode);
            await service.SaveConfigCheckedAsync();
            using var persisted = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
            Assert.False(persisted.RootElement.TryGetProperty("IsPageTransitionAnimationEnabled", out _));
            Assert.Equal((int)mode, persisted.RootElement.GetProperty("PageTransitionAnimationMode").GetInt32());
            await service.LoadConfig();
            Assert.Equal(mode, service.Settings.PageTransitionAnimationMode);
            migration.VerifyNoOtherCalls();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

}
