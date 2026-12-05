using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Microsoft.Extensions.Logging;

namespace neo_bpsys_wpf.Services.SmartBpModule;

/// <summary>为 SmartBP 模块隔离私有托管依赖，并显式共享宿主契约程序集。</summary>
internal sealed class SmartBpModuleLoadContext : AssemblyLoadContext
{
    private static readonly IReadOnlyDictionary<string, string> PlatformAssemblyPaths = BuildPlatformAssemblyPaths();
    private static readonly HashSet<string> SharedAssemblyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "neo-bpsys-wpf.Core",
        "neo-bpsys-wpf.ProductTour",
        "CommunityToolkit.Mvvm",
        "Microsoft.Extensions.DependencyInjection",
        "Microsoft.Extensions.DependencyInjection.Abstractions",
        "Microsoft.Extensions.Logging",
        "Microsoft.Extensions.Logging.Abstractions",
        "Microsoft.Extensions.Options",
        "Microsoft.Xaml.Behaviors",
        "Wpf.Ui",
        "Wpf.Ui.Abstractions",
        "Wpf.Ui.DependencyInjection",
        "WPFLocalizeExtension"
    };

    private readonly string _moduleRoot;
    private readonly AssemblyDependencyResolver _dependencyResolver;
    private readonly ILogger _logger;

    /// <summary>创建非 collectible 的 SmartBP 模块加载上下文。</summary>
    /// <param name="moduleRoot">已校验的模块根目录。</param>
    /// <param name="entryAssemblyPath">模块入口程序集的完整路径。</param>
    /// <param name="logger">宿主加载诊断日志记录器。</param>
    internal SmartBpModuleLoadContext(string moduleRoot, string entryAssemblyPath, ILogger logger)
        : base($"SmartBpModule-{Guid.NewGuid():N}", isCollectible: false)
    {
        _moduleRoot = Path.GetFullPath(moduleRoot);
        _dependencyResolver = new AssemblyDependencyResolver(Path.GetFullPath(entryAssemblyPath));
        _logger = logger;
    }

    /// <summary>按显式共享清单或模块自己的依赖清单加载程序集。</summary>
    /// <param name="assemblyName">依赖程序集身份。</param>
    /// <returns>已加载程序集；仅资源卫星缺失时返回 <see langword="null"/> 以允许 culture 回退。</returns>
    /// <exception cref="FileNotFoundException">必需的共享或模块私有程序集缺失时抛出。</exception>
    /// <exception cref="FileLoadException">程序集身份或来源与模块契约冲突时抛出。</exception>
    protected override Assembly? Load(AssemblyName assemblyName)
    {
        ArgumentNullException.ThrowIfNull(assemblyName);
        var simpleName = assemblyName.Name;
        if (string.IsNullOrWhiteSpace(simpleName))
            throw new FileLoadException("SmartBP requested an assembly without a simple name.");

        if (simpleName.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
            return null;

        if (SharedAssemblyNames.Contains(simpleName))
            return LoadSharedAssembly(assemblyName);

        if (PlatformAssemblyPaths.TryGetValue(simpleName, out var platformPath))
            return LoadPlatformAssembly(assemblyName, platformPath);

        var modulePath = _dependencyResolver.ResolveAssemblyToPath(assemblyName);
        if (modulePath is null)
        {
            var cultureDirectory = string.IsNullOrWhiteSpace(assemblyName.CultureName)
                ? _moduleRoot
                : Path.Combine(_moduleRoot, assemblyName.CultureName);
            var candidate = Path.Combine(cultureDirectory, $"{simpleName}.dll");
            if (File.Exists(candidate))
                modulePath = candidate;
        }

        if (modulePath is not null)
        {
            modulePath = Path.GetFullPath(modulePath);
            if (!IsPathWithinModule(modulePath))
                throw new FileLoadException($"SmartBP dependency resolved outside its module directory: {assemblyName.FullName}");

            var actualName = AssemblyName.GetAssemblyName(modulePath);
            EnsureIdentityCompatible(assemblyName, actualName, modulePath);
            _logger.LogDebug("Resolved SmartBP private assembly. AssemblyName={AssemblyName}, Path={Path}, LoadContext={LoadContext}", assemblyName.FullName, modulePath, Name);
            return LoadFromAssemblyPath(modulePath);
        }

        _logger.LogError("Required SmartBP module dependency is missing. AssemblyName={AssemblyName}, ModuleRoot={ModuleRoot}, LoadContext={LoadContext}", assemblyName.FullName, _moduleRoot, Name);
        throw new FileNotFoundException($"Required SmartBP module dependency '{assemblyName.FullName}' was not found in the module package.");
    }

    private Assembly LoadSharedAssembly(AssemblyName requestedName)
    {
        var loaded = Default.Assemblies
            .Where(assembly => string.Equals(assembly.GetName().Name, requestedName.Name, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var matching = loaded.FirstOrDefault(assembly => IsIdentityCompatible(requestedName, assembly.GetName()));
        if (matching is not null)
        {
            _logger.LogDebug("Resolved SmartBP shared assembly from host context. AssemblyName={AssemblyName}, LoadContext={LoadContext}", requestedName.FullName, Name);
            return matching;
        }

        if (loaded.Length > 0)
            throw CreateIdentityMismatch(requestedName, loaded[0].GetName(), "host context");

        Assembly hostAssembly;
        try
        {
            // This path is restricted to the explicit host/shared contract allowlist.
            hostAssembly = Default.LoadFromAssemblyName(requestedName);
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException)
        {
            throw new FileNotFoundException($"Required shared SmartBP host assembly '{requestedName.FullName}' is unavailable.", ex);
        }

        EnsureIdentityCompatible(requestedName, hostAssembly.GetName(), "host context");
        _logger.LogDebug("Loaded SmartBP shared assembly into host context. AssemblyName={AssemblyName}, LoadContext={LoadContext}", requestedName.FullName, Name);
        return hostAssembly;
    }

    private Assembly LoadPlatformAssembly(AssemblyName requestedName, string platformPath)
    {
        var loaded = Default.Assemblies
            .Where(assembly => string.Equals(assembly.GetName().Name, requestedName.Name, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var matching = loaded.FirstOrDefault(assembly => IsIdentityCompatible(requestedName, assembly.GetName()));
        if (matching is not null) return matching;
        if (loaded.Length > 0)
            throw CreateIdentityMismatch(requestedName, loaded[0].GetName(), "shared framework");

        var platformIdentity = AssemblyName.GetAssemblyName(platformPath);
        EnsureIdentityCompatible(requestedName, platformIdentity, "shared framework");
        var assembly = Default.LoadFromAssemblyPath(platformPath);
        _logger.LogDebug("Resolved SmartBP framework assembly. AssemblyName={AssemblyName}, Path={Path}", requestedName.FullName, platformPath);
        return assembly;
    }

    private static IReadOnlyDictionary<string, string> BuildPlatformAssemblyPaths()
    {
        var trustedAssemblies = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (string.IsNullOrWhiteSpace(trustedAssemblies)) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var runtimeDirectory = Path.GetFullPath(RuntimeEnvironment.GetRuntimeDirectory());
        var sharedRoot = Directory.GetParent(runtimeDirectory)?.FullName;
        if (string.IsNullOrWhiteSpace(sharedRoot)) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        sharedRoot = Path.GetFullPath(sharedRoot);
        var runtimePrefix = runtimeDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var sharedPrefix = sharedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        var paths = trustedAssemblies.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(Path.GetFullPath)
            .Where(path => path.StartsWith(sharedPrefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path.StartsWith(runtimePrefix, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToArray();
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
            result.TryAdd(Path.GetFileNameWithoutExtension(path), path);
        return result;
    }

    private bool IsPathWithinModule(string path)
    {
        var relative = Path.GetRelativePath(_moduleRoot, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
               !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static bool IsIdentityCompatible(AssemblyName requested, AssemblyName actual)
    {
        if (!string.Equals(requested.Name, actual.Name, StringComparison.OrdinalIgnoreCase))
            return false;
        if (requested.Version is not null && requested.Version != actual.Version)
            return false;
        if (!string.Equals(requested.CultureName ?? string.Empty, actual.CultureName ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            return false;
        return (requested.GetPublicKeyToken() ?? []).SequenceEqual(actual.GetPublicKeyToken() ?? []);
    }

    private static void EnsureIdentityCompatible(AssemblyName requested, AssemblyName actual, string source)
    {
        if (!IsIdentityCompatible(requested, actual))
            throw CreateIdentityMismatch(requested, actual, source);
    }

    private static FileLoadException CreateIdentityMismatch(AssemblyName requested, AssemblyName actual, string source) =>
        new($"SmartBP dependency identity mismatch from {source}. Requested '{requested.FullName}', resolved '{actual.FullName}'.");
}
