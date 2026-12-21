using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using neo_bpsys_wpf.Core.Services.Archives;
using Xunit;

namespace neo_bpsys_wpf.Tests.Services;

public sealed class ArchiveServiceTest : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "neo-bpsys-wpf-tests", Guid.NewGuid().ToString("N"));

    private readonly SevenZipArchiveService _archiveService = new();

    public ArchiveServiceTest()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public async Task ExtractToDirectory_RejectsTraversalEntry()
    {
        var archivePath = Path.Combine(_root, "traversal.zip");
        CreateZipArchive(archivePath, ("../escape.txt", "bad"));

        await Assert.ThrowsAsync<IOException>(() =>
            _archiveService.ExtractToDirectoryAsync(archivePath, Path.Combine(_root, "extract")));
    }

    [Fact]
    public async Task ExtractToDirectory_RejectsAbsoluteEntry()
    {
        var archivePath = Path.Combine(_root, "absolute.zip");
        CreateZipArchive(archivePath, ("/absolute.txt", "bad"));

        await Assert.ThrowsAsync<IOException>(() =>
            _archiveService.ExtractToDirectoryAsync(archivePath, Path.Combine(_root, "extract")));
    }

    [Fact]
    public async Task ExtractToDirectory_RejectsNormalizedEscape()
    {
        var archivePath = Path.Combine(_root, "escape.zip");
        CreateZipArchive(archivePath, ("safe/../../escape.txt", "bad"));

        await Assert.ThrowsAsync<IOException>(() =>
            _archiveService.ExtractToDirectoryAsync(archivePath, Path.Combine(_root, "extract")));
    }

    [Fact]
    public async Task ExtractToDirectory_PreservesNestedStructure()
    {
        var archivePath = Path.Combine(_root, "nested.7z");
        CreateSevenZipArchive(archivePath, ("a/b/c.txt", "ok"));
        var extractPath = Path.Combine(_root, "extract");

        await _archiveService.ExtractToDirectoryAsync(archivePath, extractPath);

        Assert.Equal("ok", File.ReadAllText(Path.Combine(extractPath, "a", "b", "c.txt")));
    }

    [Fact]
    public async Task ExtractToDirectory_UnknownFormatRejected()
    {
        var archivePath = Path.Combine(_root, "not-an-archive.7z");
        File.WriteAllText(archivePath, "this is not a 7z archive");
        var extractPath = Path.Combine(_root, "extract-unknown");

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _archiveService.ExtractToDirectoryAsync(archivePath, extractPath));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static void CreateZipArchive(string archivePath, params (string EntryName, string Text)[] entries)
    {
        using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create);
        foreach (var (entryName, text) in entries)
        {
            var entry = archive.CreateEntry(entryName);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(text);
        }
    }

    private static void CreateSevenZipArchive(string archivePath, params (string EntryName, string Text)[] entries)
    {
        var sevenZipExe = Path.Combine(AppContext.BaseDirectory, "Tools", "7Zip", "7z.exe");
        if (!File.Exists(sevenZipExe))
            throw new FileNotFoundException("Test requires 7z.exe at: " + sevenZipExe, sevenZipExe);

        var tempDir = Path.Combine(Path.GetDirectoryName(archivePath)!, Path.GetFileNameWithoutExtension(archivePath) + "-src");
        Directory.CreateDirectory(tempDir);
        try
        {
            foreach (var (entryName, text) in entries)
            {
                var fullPath = Path.Combine(tempDir, entryName);
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                File.WriteAllText(fullPath, text);
            }

            var psi = new ProcessStartInfo(sevenZipExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = tempDir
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
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }
}
