#nullable enable

using neo_bpsys_wpf.Core.Models.FrontedLayout;
using neo_bpsys_wpf.Core.Models.FrontedLayout.Packages;
using neo_bpsys_wpf.Core.Services.FrontedLayout;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace neo_bpsys_wpf.Tests.Services;

public class FrontedLayoutPackageManagerTest : IDisposable
{
    private readonly Func<string, string>? _previousLocalizeTemplate;

    public FrontedLayoutPackageManagerTest()
    {
        _previousLocalizeTemplate = LegacyConvertMessageHelper.LocalizeTemplate;
        LegacyConvertMessageHelper.LocalizeTemplate = null;
    }

    public void Dispose()
    {
        LegacyConvertMessageHelper.LocalizeTemplate = _previousLocalizeTemplate;
    }

    [Fact]
    public async Task LegacyConverterCreatesCleanV3ManifestCopiesResourcesAndGeometry()
    {
        var root = CreateTempDirectory();
        try
        {
            var builtInRoot = Path.Combine(root, "builtIn");
            WriteBuiltInLayoutForLegacyConversion(builtInRoot);
            var legacyArchive = Path.Combine(root, "legacy.bpui");
            CreateLegacyBpuiArchive(
                legacyArchive,
                includeConfig: true,
                includeResource: true,
                includeKnownLayout: true,
                includeUnknownLayout: true);
            var converter = new FrontedLayoutPackageLegacyConverter(
                builtInRoot,
                Path.Combine(root, "temp"));

            var result = await converter.ConvertAsync(new FrontedLayoutPackageLegacyConvertRequest
            {
                LegacyPackagePath = legacyArchive,
                PackageId = "converted.legacy.test",
                Name = "legacy",
                Description = "Converted package",
                Author = string.Empty,
                MinVersion = "3.0.0"
            }, TestContext.Current.CancellationToken);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.True(File.Exists(result.ConvertedPackagePath));
            Assert.Equal(1, result.LayoutCount);
            Assert.Equal(1, result.ResourceCount);
            Assert.Contains(result.Infos, info => info.Contains("ResourceCopied", StringComparison.Ordinal));
            Assert.DoesNotContain(result.Warnings, warning => warning.Contains("Legacy resource copied", StringComparison.Ordinal));
            Assert.Contains(result.Warnings, warning => warning.Contains("UnknownLayoutFileSkipped", StringComparison.Ordinal));

            using var archive = ZipFile.OpenRead(result.ConvertedPackagePath!);
            var entryNames = archive.Entries.Select(entry => entry.FullName.Replace('\\', '/')).ToArray();
            Assert.Contains("manifest.json", entryNames);
            Assert.Contains("FrontedLayouts/ScoreSurWindow.json", entryNames);
            Assert.Contains(entryNames, name => name.StartsWith("resources/images/bg-", StringComparison.Ordinal));
            Assert.DoesNotContain("Config.json", entryNames);
            Assert.DoesNotContain(entryNames, name => name.StartsWith("CustomUi/", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entryNames, name => name.StartsWith("FrontElementsConfig/", StringComparison.OrdinalIgnoreCase));

            var manifestJson = ReadZipEntry(archive, "manifest.json");
            using var manifestDocument = JsonDocument.Parse(manifestJson);
            var manifestRoot = manifestDocument.RootElement;
            Assert.Equal("neo-bpsys-bpui", manifestRoot.GetProperty("Format").GetString());
            Assert.Equal(3, manifestRoot.GetProperty("FormatVersion").GetInt32());
            Assert.Equal(3, manifestRoot.GetProperty("LayoutSchemaVersion").GetInt32());
            Assert.Equal("legacy", manifestRoot.GetProperty("Name").GetString());
            Assert.Equal(string.Empty, manifestRoot.GetProperty("Author").GetString());
            Assert.Equal("3.0.0", manifestRoot.GetProperty("MinVersion").GetString());
            Assert.False(manifestRoot.TryGetProperty("App", out _));
            Assert.False(string.IsNullOrWhiteSpace(
                manifestRoot.GetProperty("Content").GetProperty("Resources")[0].GetProperty("Sha256").GetString()));
            Assert.Equal("WindowCentric", manifestRoot.GetProperty("LayoutModel").GetString());
            foreach (var layoutEntry in manifestRoot.GetProperty("Content").GetProperty("Layouts").EnumerateArray())
            {
                var window = layoutEntry.GetProperty("Window").GetString();
                Assert.Equal($"FrontedLayouts/{window}.json", layoutEntry.GetProperty("Path").GetString());
                Assert.False(layoutEntry.TryGetProperty("Canvas", out _));
            }

            var layoutJson = ReadZipEntry(archive, "FrontedLayouts/ScoreSurWindow.json");
            var layout = JsonSerializer.Deserialize<FrontedWindowConfig>(layoutJson)!;
            Assert.Equal(3, layout.Version);
            var control = layout.ControlLayout.Controls["SurTeamName"];
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task ImportRejectsCrossPackageLocalAndMissingResourceReferences()
    {
        var root = CreateTempDirectory();
        try
        {
            var importer = new FrontedLayoutPackageImporter(Path.Combine(root, "packages"), Path.Combine(root, "temp"));

            var crossPackage = Path.Combine(root, "cross.bpui");
            CreateBpuiArchive(crossPackage, "package-a", "bpui://package-b/resources/images/bg.png");
            var crossResult = await importer.ImportAsync(new FrontedLayoutPackageImportRequest
            {
                PackagePath = crossPackage
            }, TestContext.Current.CancellationToken);
            Assert.False(crossResult.Success);
            Assert.Contains("Cross-package", crossResult.ErrorMessage);

            var localPackage = Path.Combine(root, "local.bpui");
            CreateBpuiArchive(localPackage, "package-a", "bpui://local/resources/images/bg.png");
            var localResult = await importer.ImportAsync(new FrontedLayoutPackageImportRequest
            {
                PackagePath = localPackage
            }, TestContext.Current.CancellationToken);
            Assert.False(localResult.Success);
            Assert.Contains("bpui://local", localResult.ErrorMessage);

            var missingPackage = Path.Combine(root, "missing.bpui");
            CreateBpuiArchive(missingPackage, "package-a", "bpui://package-a/resources/images/missing.png", includeResource: false);
            var missingResult = await importer.ImportAsync(new FrontedLayoutPackageImportRequest
            {
                PackagePath = missingPackage
            }, TestContext.Current.CancellationToken);
            Assert.False(missingResult.Success);
            Assert.Contains("Missing package resource", missingResult.ErrorMessage);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task ExistingPackageRequiresReplaceAndFailedReplaceKeepsOldPackage()
    {
        var root = CreateTempDirectory();
        try
        {
            var packageRoot = Path.Combine(root, "packages");
            var archivePath = Path.Combine(root, "package.bpui");
            CreateBpuiArchive(archivePath, "package-a", "bpui://package-a/resources/images/bg.png");
            var importer = new FrontedLayoutPackageImporter(packageRoot, Path.Combine(root, "temp"));

            var first = await importer.ImportAsync(new FrontedLayoutPackageImportRequest
            {
                PackagePath = archivePath
            }, TestContext.Current.CancellationToken);
            Assert.True(first.Success, first.ErrorMessage);

            var duplicate = await importer.ImportAsync(new FrontedLayoutPackageImportRequest
            {
                PackagePath = archivePath
            }, TestContext.Current.CancellationToken);
            Assert.False(duplicate.Success);
            Assert.True(duplicate.PackageAlreadyExists);

            var oldMarker = Path.Combine(packageRoot, "package-a", "old.txt");
            File.WriteAllText(oldMarker, "old");
            var invalidReplacement = Path.Combine(root, "invalid.bpui");
            CreateBpuiArchive(invalidReplacement, "package-a", "bpui://package-b/resources/images/bg.png");
            var failedReplace = await importer.ImportAsync(new FrontedLayoutPackageImportRequest
            {
                PackagePath = invalidReplacement,
                ReplaceExisting = true
            }, TestContext.Current.CancellationToken);
            Assert.False(failedReplace.Success);
            Assert.True(File.Exists(oldMarker));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    private static void CreateBpuiArchive(
        string archivePath,
        string packageId,
        string backgroundImage,
        bool includeResource = true)
    {
        if (File.Exists(archivePath))
        {
            File.Delete(archivePath);
        }

        using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create);
        WriteZipEntry(archive, "manifest.json", JsonSerializer.Serialize(new FrontedLayoutPackageManifest
        {
            PackageId = packageId,
            Name = packageId,
            MinVersion = "0.0.1",
            Content = new FrontedLayoutPackageManifestContent
            {
                Layouts =
                [
                    new FrontedLayoutPackageLayoutEntry
                    {
                        Window = "BpWindow",
                        Path = "FrontedLayouts/BpWindow.json"
                    }
                ],
                Resources = includeResource
                    ?
                    [
                        new FrontedLayoutPackageResourceEntry
                        {
                            Id = "bg",
                            Kind = "Image",
                            Path = "resources/images/bg.png",
                            Uri = $"bpui://{packageId}/resources/images/bg.png"
                        }
                    ]
                    : []
            }
        }));
        WriteZipEntry(
            archive,
            "FrontedLayouts/BpWindow.json",
            $$"""
              {
                "Version": 3,
                "CanvasSettings": {
                  "CanvasWidth": 100,
                  "CanvasHeight": 100,
                  "BackgroundImage": "{{JsonEncodedText(backgroundImage)}}"
                },
                "ControlLayout": {
                  "RequiredPlugins": [],
                  "Controls": {}
                }
              }
              """);
        if (includeResource)
        {
            var resource = archive.CreateEntry("resources/images/bg.png");
            using var stream = resource.Open();
            stream.Write(TinyPngBytes);
        }
    }

    private static void CreateLegacyBpuiArchive(
        string archivePath,
        bool includeConfig,
        bool includeResource,
        bool includeKnownLayout,
        bool includeUnknownLayout = false,
        byte[]? resourceBytes = null)
    {
        if (File.Exists(archivePath))
        {
            File.Delete(archivePath);
        }

        using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create);
        if (includeConfig)
        {
            WriteZipEntry(
                archive,
                "Config.json",
                """
                {
                  "ScoreWindowSettings": {
                    "SurScoreBgImageUri": "C:\\legacy\\bg.png"
                  }
                }
                """);
        }

        if (includeResource)
        {
            var resource = archive.CreateEntry("CustomUi/bg.png");
            using var stream = resource.Open();
            stream.Write(resourceBytes ?? TinyPngBytes);
        }

        if (includeKnownLayout)
        {
            WriteZipEntry(
                archive,
                "FrontElementsConfig/ScoreSurWindowConfig-BaseCanvas.json",
                """
                {
                  "SurTeamName": {
                    "Width": 33,
                    "Height": 44,
                    "Left": 11,
                    "Top": 22
                  }
                }
                """);
        }

        if (includeUnknownLayout)
        {
            WriteZipEntry(
                archive,
                "FrontElementsConfig/UnknownWindowConfig-BaseCanvas.json",
            "{}");
        }
    }

    private static void WriteBuiltInLayoutForLegacyConversion(string builtInRoot)
    {
        var layoutPath = Path.Combine(builtInRoot, "ScoreSurWindow.json");
        Directory.CreateDirectory(Path.GetDirectoryName(layoutPath)!);
        var canvasConfig = JsonSerializer.Deserialize<FrontedCanvasConfig>(
            """
            {
              "Version": 3,
              "CanvasWidth": 1440,
              "CanvasHeight": 810,
              "BackgroundImage": "Resources/bp.png",
              "SurTeamName": {
                "ControlType": "Text",
                "Left": 1,
                "Top": 2,
                "Width": 3,
                "Height": 4,
                "Text": "Team"
              }
            }
            """)!;
        File.WriteAllText(layoutPath, JsonSerializer.Serialize(neo_bpsys_wpf.Core.Services.FrontedLayout.FrontedWindowConfigCanvasAdapter.FromCanvasConfig(canvasConfig)));
    }

    private static void WriteZipEntry(ZipArchive archive, string entryName, string text)
    {
        var entry = archive.CreateEntry(entryName);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream);
        writer.Write(text);
    }

    private static string JsonEncodedText(string value)
    {
        return value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
    }

    private static byte[] TinyPngBytes =>
        Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/p9sAAAAASUVORK5CYII=");

    private static string ReadZipEntry(ZipArchive archive, string entryName)
    {
        var entry = archive.GetEntry(entryName) ?? throw new InvalidOperationException($"Missing zip entry {entryName}.");
        using var stream = entry.Open();
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "neo-bpsys-wpf-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }
}
