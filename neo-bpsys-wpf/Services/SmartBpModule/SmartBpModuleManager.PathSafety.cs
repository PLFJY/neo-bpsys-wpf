using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core.Helpers;
using neo_bpsys_wpf.Core.Models.SmartBpModule;
using neo_bpsys_wpf.Helpers;

namespace neo_bpsys_wpf.Services.SmartBpModule;

/// <summary>SmartBP 模块目标目录归属、路径标准化和 reparse point 检查。</summary>
public sealed partial class SmartBpModuleManager
{
    private enum ModuleDirectoryOwnership
    {
        Missing,
        Empty,
        Owned,
        Unknown,
        Unsafe
    }

    private static ModuleDirectoryOwnership InspectModuleDirectoryOwnership(string path, out string reason)
    {
        reason = string.Empty;
        string fullPath;
        try
        {
            fullPath = NormalizePath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            reason = $"Invalid module path: {ex.Message}";
            return ModuleDirectoryOwnership.Unsafe;
        }

        if (HasReparsePointInPath(fullPath))
        {
            reason = "The module path or one of its existing parent directories is a reparse point.";
            return ModuleDirectoryOwnership.Unsafe;
        }

        if (!Directory.Exists(fullPath))
        {
            if (File.Exists(fullPath))
            {
                reason = "The target path is an existing file.";
                return ModuleDirectoryOwnership.Unsafe;
            }

            return ModuleDirectoryOwnership.Missing;
        }

        try
        {
            if (ContainsReparsePoint(fullPath))
            {
                reason = "The target contains a junction, symbolic link, or other reparse point.";
                return ModuleDirectoryOwnership.Unsafe;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = $"The target directory cannot be inspected safely: {ex.Message}";
            return ModuleDirectoryOwnership.Unsafe;
        }

        try
        {
            if (!Directory.EnumerateFileSystemEntries(fullPath).Any())
                return ModuleDirectoryOwnership.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = $"The target directory cannot be inspected: {ex.Message}";
            return ModuleDirectoryOwnership.Unsafe;
        }

        var hasInventory = TryReadOwnershipInventory(fullPath, out var ownedFiles, out var inventoryError);
        var hasComponentIdentity = TryReadComponentIdentity(fullPath, out var componentManifest);
        if (hasInventory)
        {
            var presentOwnedFiles = ownedFiles.Count(relative => File.Exists(ResolveModuleRelativePath(fullPath, relative)));
            var entryExists = File.Exists(Path.Combine(fullPath, SmartBpModuleConstants.EntryAssemblyName));
            if (entryExists || presentOwnedFiles >= 2 || hasComponentIdentity)
                return ModuleDirectoryOwnership.Owned;

            reason = "Ownership manifest has no remaining SmartBP module file evidence.";
            return ModuleDirectoryOwnership.Unknown;
        }

        if (hasComponentIdentity && HasLegacyModuleEvidence(fullPath, componentManifest!))
            return ModuleDirectoryOwnership.Owned;

        // A broken legacy component.json must not block repair. Require the entry
        // assembly and a second SmartBP-specific payload file before recognizing it.
        if (HasLegacyModuleFileSetEvidence(fullPath))
            return ModuleDirectoryOwnership.Owned;

        reason = string.IsNullOrWhiteSpace(inventoryError)
            ? "The non-empty directory does not contain sufficient SmartBP ownership evidence."
            : inventoryError;
        return ModuleDirectoryOwnership.Unknown;
    }

    private static bool TryReadComponentIdentity(string moduleRoot, out SmartBpModuleManifest? manifest)
    {
        manifest = null;
        var componentPath = Path.Combine(moduleRoot, "component.json");
        if (!File.Exists(componentPath) || (File.GetAttributes(componentPath) & FileAttributes.ReparsePoint) != 0)
            return false;

        try
        {
            var fileInfo = new FileInfo(componentPath);
            if (fileInfo.Length is <= 0 or > SmartBpModuleConstants.MaxManifestBytes)
                return false;

            using var stream = new FileStream(componentPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            manifest = JsonSerializer.Deserialize<SmartBpModuleManifest>(stream, JsonOptions);
            return IsSmartBpComponentIdentity(manifest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return false;
        }
    }

    private static bool IsSmartBpComponentIdentity(SmartBpModuleManifest? manifest) =>
        manifest is not null &&
        string.Equals(manifest.ComponentId, SmartBpModuleConstants.ComponentId, StringComparison.Ordinal) &&
        string.Equals(manifest.EntryAssembly, SmartBpModuleConstants.EntryAssemblyName, StringComparison.Ordinal) &&
        string.Equals(manifest.EntryType, "neo_bpsys_wpf.SmartBp.Module.SmartBpModuleEntryPoint", StringComparison.Ordinal) &&
        !string.IsNullOrWhiteSpace(manifest.ModuleVersion) &&
        Version.TryParse(manifest.ModuleVersion.Replace('-', '.'), out _);

    private static bool HasLegacyModuleEvidence(string moduleRoot, SmartBpModuleManifest manifest)
    {
        if (File.Exists(Path.Combine(moduleRoot, SmartBpModuleConstants.EntryAssemblyName)))
            return true;

        if (manifest.Integrity?.Files is { Count: > 0 } files)
        {
            var present = files.Count(file =>
                file is not null && IsSafeModuleRelativePath(file.Path) &&
                File.Exists(ResolveModuleRelativePath(moduleRoot, file.Path)));
            if (present >= 2)
                return true;
        }

        return new[]
        {
            "Sdcb.PaddleOCR.dll",
            "Sdcb.PaddleInference.dll",
            "OpenCvSharp.dll",
            "Resources/SmartBp/BpRecognitionLayoutProfile.json",
            "runtimes/win-x64/native/OpenCvSharpExtern.dll"
        }.Count(relative => File.Exists(ResolveModuleRelativePath(moduleRoot, relative))) >= 2;
    }

    private static bool HasLegacyModuleFileSetEvidence(string moduleRoot) =>
        File.Exists(Path.Combine(moduleRoot, SmartBpModuleConstants.EntryAssemblyName)) &&
        new[]
        {
            "Sdcb.PaddleOCR.dll",
            "Sdcb.PaddleInference.dll",
            "OpenCvSharp.dll",
            "Resources/SmartBp/BpRecognitionLayoutProfile.json",
            "runtimes/win-x64/native/OpenCvSharpExtern.dll"
        }.Any(relative => File.Exists(ResolveModuleRelativePath(moduleRoot, relative)));

    private static bool TryReadOwnershipInventory(string moduleRoot, out HashSet<string> files, out string error)
    {
        files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        error = string.Empty;
        var inventoryPath = Path.Combine(moduleRoot, SmartBpModuleConstants.OwnershipManifestFileName);
        if (!File.Exists(inventoryPath))
            return false;

        try
        {
            if ((File.GetAttributes(inventoryPath) & FileAttributes.ReparsePoint) != 0 ||
                new FileInfo(inventoryPath).Length is <= 0 or > 2 * 1024 * 1024)
            {
                error = "SmartBP ownership inventory is invalid or too large.";
                return false;
            }

            var lines = File.ReadAllLines(inventoryPath);
            if (lines.Length < 9 ||
                lines[0] != $"SmartBpModuleOwnership={SmartBpModuleConstants.OwnershipManifestVersion}" ||
                lines[1] != $"ComponentId={SmartBpModuleConstants.ComponentId}" ||
                !Version.TryParse(lines[2].StartsWith("ModuleVersion=", StringComparison.Ordinal) ? lines[2][14..] : string.Empty, out _) ||
                !int.TryParse(lines[3].StartsWith("RuntimeAbiVersion=", StringComparison.Ordinal) ? lines[3][18..] : string.Empty, out var abi) || abi <= 0 ||
                lines[4] != $"EntryAssembly={SmartBpModuleConstants.EntryAssemblyName}" ||
                lines[5] != "EntryType=neo_bpsys_wpf.SmartBp.Module.SmartBpModuleEntryPoint" ||
                lines[6] != "Files:")
            {
                error = "SmartBP ownership inventory has an invalid header.";
                return false;
            }

            var inventoryModuleVersion = lines[2][14..];
            if (!TryReadComponentIdentity(moduleRoot, out var manifest) ||
                !string.Equals(manifest!.ModuleVersion, inventoryModuleVersion, StringComparison.Ordinal) ||
                manifest.RuntimeAbiVersion != abi ||
                !string.Equals(manifest.Rid, SmartBpModuleConstants.Rid, StringComparison.OrdinalIgnoreCase))
            {
                error = "SmartBP ownership inventory does not match the component manifest.";
                return false;
            }

            foreach (var relativePath in lines.Skip(7))
            {
                if (!IsSafeModuleRelativePath(relativePath) || !files.Add(relativePath))
                {
                    error = $"SmartBP ownership inventory contains an invalid or duplicate file path: {relativePath}";
                    files.Clear();
                    return false;
                }
            }

            if (!files.Contains("component.json") || !files.Contains(SmartBpModuleConstants.EntryAssemblyName))
            {
                error = "SmartBP ownership inventory does not list the component manifest and module entry assembly.";
                files.Clear();
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = $"SmartBP ownership inventory cannot be read: {ex.Message}";
            files.Clear();
            return false;
        }
    }

    private static bool CanDeleteOwnedModuleDirectory(string moduleRoot, out string reason)
    {
        reason = string.Empty;
        if (InspectModuleDirectoryOwnership(moduleRoot, out reason) != ModuleDirectoryOwnership.Owned ||
            !TryReadOwnershipInventory(moduleRoot, out var ownedFiles, out reason))
        {
            reason = string.IsNullOrWhiteSpace(reason) ? "A complete ownership inventory is required for recursive cleanup." : reason;
            return false;
        }

        var allowedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in ownedFiles)
        {
            var parent = Path.GetDirectoryName(file.Replace('/', Path.DirectorySeparatorChar));
            while (!string.IsNullOrWhiteSpace(parent))
            {
                allowedDirectories.Add(parent.Replace(Path.DirectorySeparatorChar, '/'));
                parent = Path.GetDirectoryName(parent);
            }
        }

        var pending = new Stack<(string FullPath, string RelativePath)>();
        pending.Push((moduleRoot, string.Empty));
        while (pending.Count > 0)
        {
            var (directoryPath, relativeDirectory) = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directoryPath))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    reason = $"Recursive cleanup refused a reparse point: {entry}";
                    return false;
                }

                var relative = Path.GetRelativePath(moduleRoot, entry).Replace('\\', '/');
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (!IsManagedAssetDirectory(relative) && !allowedDirectories.Contains(relative))
                    {
                        reason = $"Recursive cleanup found an unowned directory: {relative}";
                        return false;
                    }
                    pending.Push((entry, relative));
                    continue;
                }

                if (!ownedFiles.Contains(relative) &&
                    !string.Equals(relative, SmartBpModuleConstants.OwnershipManifestFileName, StringComparison.OrdinalIgnoreCase) &&
                    !IsManagedAssetPath(relative))
                {
                    reason = $"Recursive cleanup found an unowned file: {relative}";
                    return false;
                }
            }
        }

        return true;
    }

    private static bool IsSafeModuleRelativePath(string? relativePath) =>
        !string.IsNullOrWhiteSpace(relativePath) &&
        !relativePath.Contains('\\') &&
        !relativePath.Contains(':') &&
        !relativePath.StartsWith('/') &&
        relativePath.Split('/').All(segment => segment is not ("" or "." or ".."));

    private static string ResolveModuleRelativePath(string moduleRoot, string relativePath) =>
        Path.Combine(moduleRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));

    private static bool IsManagedAssetPath(string relativePath) => ManagedAssetRootNames.Any(root =>
        relativePath.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        relativePath.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase));

    private static bool IsManagedAssetDirectory(string relativePath) =>
        IsManagedAssetPath(relativePath) || ManagedAssetRootNames.Any(root =>
            root.StartsWith(relativePath + "/", StringComparison.OrdinalIgnoreCase));

    private static string NormalizePath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath);
        return string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase)
            ? fullPath
            : fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool HasReparsePointInPath(string path)
    {
        var fullPath = NormalizePath(path);
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(root))
            return true;

        var current = root;
        if (PathEntryIsReparsePoint(current))
            return true;

        foreach (var segment in fullPath[root.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (PathEntryIsReparsePoint(current))
                return true;
        }
        return false;
    }

    private static bool PathEntryIsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (UnauthorizedAccessException) { return true; }
    }

    private static bool ContainsReparsePoint(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return true;
                if ((attributes & FileAttributes.Directory) != 0)
                    pending.Push(entry);
            }
        }
        return false;
    }

    private static bool IsSameOrChildPath(string child, string parent)
    {
        var normalizedChild = NormalizePath(child);
        var normalizedParent = NormalizePath(parent);
        return string.Equals(normalizedChild, normalizedParent, StringComparison.OrdinalIgnoreCase) ||
               normalizedChild.StartsWith(normalizedParent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar,
                   StringComparison.OrdinalIgnoreCase);
    }

    private bool TryValidateModuleOperationTarget(string path, string operation, out ModuleDirectoryOwnership ownership)
    {
        ownership = ModuleDirectoryOwnership.Unsafe;
        if (IsUnsafeInstallPath(path))
        {
            LastFailureMessage = I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "SmartBpModulePathUnsafe");
            _logger.LogWarning(
                "Rejected unsafe SmartBP module operation target. Operation={Operation}, TargetRoot={TargetRoot}, Ownership={Ownership}",
                operation,
                path,
                ownership);
            return false;
        }

        ownership = InspectModuleDirectoryOwnership(path, out var reason);
        if (ownership is ModuleDirectoryOwnership.Unknown or ModuleDirectoryOwnership.Unsafe)
        {
            LastFailureMessage = I18nHelper.GetLocalizedString(
                AppI18nDictionaries.Settings,
                "SmartBpModuleTargetDirectoryUnowned");
            _logger.LogWarning(
                "Rejected SmartBP module operation because the target directory is not owned by SmartBP. Operation={Operation}, TargetRoot={TargetRoot}, Ownership={Ownership}, Reason={Reason}",
                operation,
                path,
                ownership,
                reason);
            return false;
        }

        return true;
    }

    private bool TryDeleteOwnedModuleDirectory(string moduleRoot, string operation)
    {
        if (!CanDeleteOwnedModuleDirectory(moduleRoot, out var reason))
        {
            _logger.LogWarning(
                "Preserved SmartBP directory because recursive cleanup could not prove ownership of every file. Operation={Operation}, ModuleRoot={ModuleRoot}, Reason={Reason}",
                operation,
                moduleRoot,
                reason);
            return false;
        }

        Directory.Delete(moduleRoot, recursive: true);
        _logger.LogInformation("Deleted confirmed SmartBP module directory. Operation={Operation}, ModuleRoot={ModuleRoot}", operation, moduleRoot);
        return true;
    }

    private static void DeletePrivateStagingDirectory(string stagingRoot, string expectedParent)
    {
        var normalizedStagingRoot = NormalizePath(stagingRoot);
        var normalizedParent = NormalizePath(expectedParent);
        if (!string.Equals(Path.GetDirectoryName(normalizedStagingRoot), normalizedParent, StringComparison.OrdinalIgnoreCase) ||
            HasReparsePointInPath(normalizedStagingRoot) ||
            ContainsReparsePoint(normalizedStagingRoot))
        {
            throw new IOException($"Refused to recursively clean an unsafe SmartBP staging directory: {normalizedStagingRoot}");
        }

        Directory.Delete(normalizedStagingRoot, recursive: true);
    }
}
