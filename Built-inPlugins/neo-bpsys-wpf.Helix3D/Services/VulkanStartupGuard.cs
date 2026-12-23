using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Helix3D.Controls;
using Vortice.Vulkan;

namespace neo_bpsys_wpf.Helix3D.Services;

/// <summary>
/// 在主进程创建 Vulkan 渲染器之前，用独立子进程做一次相同的初始化探测。
/// 显卡驱动在原生初始化阶段异常退出时只会结束子进程，主程序可以显示可读的错误。
/// </summary>
internal static class VulkanStartupGuard
{
    private static ILogger Log => PluginLogger.For("neo_bpsys_wpf.Helix3D.Services.VulkanStartupGuard");
    private const string ProbeVariable = "HELIX3D_VULKAN_PROBE";
    private const string ResultVariable = "HELIX3D_VULKAN_PROBE_RESULT";
    private const string SettingsVariable = "HELIX3D_VULKAN_PROBE_SETTINGS";
    private const int ProbeTimeoutMilliseconds = 30000;

    private static readonly object Gate = new();
    private static bool? _probeSucceeded;
    private static string? _probeError;
    private static readonly string ProbeCachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "neo-bpsys-wpf", "Helix3D", "vulkan-probe.cache");

    private static bool IsProbeProcess =>
        string.Equals(Environment.GetEnvironmentVariable(ProbeVariable), "1", StringComparison.Ordinal);

    /// <summary>
    /// 子进程入口：按宿主传入的渲染设置初始化一次渲染器，写入结果后退出。
    /// 不在探测模式时返回 false。
    /// </summary>
    internal static bool TryRunProbe()
    {
        if (!IsProbeProcess) return false;
        var resultPath = Environment.GetEnvironmentVariable(ResultVariable);
        var settingsPath = Environment.GetEnvironmentVariable(SettingsVariable);
        try
        {
            var settings = new RenderQualitySettings();
            if (!string.IsNullOrWhiteSpace(settingsPath) && File.Exists(settingsPath))
            {
                var json = File.ReadAllText(settingsPath);
                settings = JsonSerializer.Deserialize<RenderQualitySettings>(json, JsonOptions) ?? settings;
            }
            using var renderer = new SceneRenderer();
            renderer.Initialize(settings);
            if (!string.IsNullOrWhiteSpace(resultPath)) File.WriteAllText(resultPath, "OK");
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[Helix3D] Vulkan 探测子进程初始化失败");
            if (!string.IsNullOrWhiteSpace(resultPath))
            {
                try { File.WriteAllText(resultPath, "FAIL:" + ex.GetType().Name + ": " + ex.Message); }
                catch { }
            }
            Environment.Exit(1);
        }
        return true;
    }

    /// <summary>
    /// 确保当前进程可以初始化 Vulkan 渲染器；每个进程只做一次探测。
    /// </summary>
    /// <param name="settings">本次渲染器将使用的渲染质量设置。</param>
    /// <exception cref="InvalidOperationException">显卡、驱动或 Vulkan 运行库不可用时抛出。</exception>
    internal static void EnsureReady(RenderQualitySettings settings)
    {
        if (IsProbeProcess) return;
        lock (Gate)
        {
            if (_probeSucceeded == true) return;
            if (_probeSucceeded == false) throw new InvalidOperationException(_probeError ?? "3D 渲染初始化失败。");

            var executable = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executable))
            {
                _probeSucceeded = false;
                _probeError = "无法定位 3D 渲染检测程序。";
                throw new InvalidOperationException(_probeError);
            }
            // A lightweight in-process Vulkan query gives us the GPU/driver signature and
            // proves that the loader can create an instance and see a device. The expensive
            // full engine probe then only needs to run once per GPU/driver/settings profile.
            var (probeOk, signature, probeFailure) = QueryVulkanSignature();
            if (!probeOk)
            {
                Log.LogError("[Helix3D] Vulkan 轻量探测失败：{Failure}", probeFailure);
                _probeSucceeded = false;
                _probeError = "当前显卡或驱动无法初始化 3D 渲染所需的 Vulkan 环境。请更新显卡驱动后重试。"
                    + "（" + probeFailure + "）";
                throw new InvalidOperationException(_probeError);
            }
            var cacheKey = BuildCacheKey(settings, signature);
            if (IsCachedSuccess(cacheKey))
            {
                Log.LogDebug("[Helix3D] 使用缓存的 Vulkan 探测结果：{Key}", cacheKey);
                _probeSucceeded = true;
                return;
            }

            Log.LogInformation("[Helix3D] 开始 Vulkan 初始化探测，质量设置：{Settings}", JsonSerializer.Serialize(settings, JsonOptions));
            var resultPath = Path.Combine(Path.GetTempPath(), "helix3d-probe-" + Guid.NewGuid().ToString("N") + ".txt");
            var settingsPath = Path.Combine(Path.GetTempPath(), "helix3d-probe-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                File.WriteAllText(settingsPath, JsonSerializer.Serialize(settings, JsonOptions));
                var start = new ProcessStartInfo
                {
                    FileName = executable,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                start.Environment[ProbeVariable] = "1";
                start.Environment[ResultVariable] = resultPath;
                start.Environment[SettingsVariable] = settingsPath;
                // The probe is a short-lived helper, not a second user instance: let it start
                // even while the real application owns the single-instance mutex.
                start.Environment["NEO_BPSYS_SKIP_SINGLE_INSTANCE"] = "1";

                using var process = Process.Start(start)
                    ?? throw new InvalidOperationException("无法启动 3D 渲染检测程序。");
                var exited = process.WaitForExit(ProbeTimeoutMilliseconds);
                if (!exited)
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    throw new InvalidOperationException("3D 渲染检测超时。");
                }
                var result = File.Exists(resultPath) ? File.ReadAllText(resultPath).Trim() : "";
                if (process.ExitCode == 0 && result == "OK")
                {
                    WriteCache(cacheKey);
                    Log.LogInformation("[Helix3D] Vulkan 初始化探测成功");
                    _probeSucceeded = true;
                    return;
                }
                var detail = string.IsNullOrWhiteSpace(result) ? "渲染设备初始化异常退出" : result;
                Log.LogError("[Helix3D] Vulkan 初始化探测失败：{Detail}", detail);
                throw new InvalidOperationException(detail);
            }
            catch (Exception ex)
            {
                Log.LogError(ex, "[Helix3D] Vulkan 初始化探测异常");
                _probeSucceeded = false;
                _probeError = "当前显卡或驱动无法初始化 3D 渲染所需的 Vulkan 环境。请更新显卡驱动后重试。"
                    + "（" + ex.Message + "）";
                throw new InvalidOperationException(_probeError, ex);
            }
            finally
            {
                try { if (File.Exists(resultPath)) File.Delete(resultPath); } catch { }
                try { if (File.Exists(settingsPath)) File.Delete(settingsPath); } catch { }
            }
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        IncludeFields = true,
        PropertyNameCaseInsensitive = true
    };

    private static unsafe (bool Ok, string Signature, string Failure) QueryVulkanSignature()
    {
        try
        {
            var initialized = Vulkan.vkInitialize("vulkan-1.dll");
            if (initialized != VkResult.Success)
                return (false, "", "Vulkan 加载器初始化失败（" + initialized + "）");
            var appInfo = new VkApplicationInfo
            {
                sType = VkStructureType.ApplicationInfo,
                apiVersion = new VkVersion(1, 0, 0)
            };
            var createInfo = new VkInstanceCreateInfo
            {
                sType = VkStructureType.InstanceCreateInfo,
                pApplicationInfo = &appInfo
            };
            VkInstance instance;
            var created = Vulkan.vkCreateInstance(&createInfo, null, &instance);
            if (created != VkResult.Success)
                return (false, "", "Vulkan 实例创建失败（" + created + "）");
            try
            {
                Vulkan.vkLoadInstance(instance);
                uint count = 0;
                var enumerated = Vulkan.vkEnumeratePhysicalDevices(instance, &count, null);
                if (enumerated != VkResult.Success || count == 0)
                    return (false, "", "未检测到可用的 Vulkan 物理设备");
                var probeCount = Math.Min(count, 16u);
                var devices = stackalloc VkPhysicalDevice[(int)probeCount];
                if (Vulkan.vkEnumeratePhysicalDevices(instance, &count, devices) != VkResult.Success || count == 0)
                    return (false, "", "无法枚举 Vulkan 物理设备");
                var used = Math.Min(count, probeCount);
                var ids = new StringBuilder();
                for (var i = 0; i < used; i++)
                {
                    VkPhysicalDeviceProperties properties;
                    Vulkan.vkGetPhysicalDeviceProperties(devices[i], &properties);
                    ids.Append($"{properties.vendorID:X8}-{properties.deviceID:X8}-{properties.driverVersion:X8};");
                }
                return (true, ids.ToString(), "");
            }
            finally
            {
                Vulkan.vkDestroyInstance(instance, null);
            }
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }

    private static string BuildCacheKey(RenderQualitySettings settings, string signature)
    {
        var settingsJson = JsonSerializer.Serialize(settings, JsonOptions);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(settingsJson + "|" + signature + "|" + Environment.OSVersion.VersionString));
        return Convert.ToHexString(bytes);
    }

    private static bool IsCachedSuccess(string key)
    {
        try
        {
            return File.Exists(ProbeCachePath) &&
                string.Equals(File.ReadAllText(ProbeCachePath).Trim(), key, StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static void WriteCache(string key)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ProbeCachePath)!);
            File.WriteAllText(ProbeCachePath, key);
        }
        catch { }
    }
}
