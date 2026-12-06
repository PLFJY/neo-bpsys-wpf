using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models;

namespace neo_bpsys_wpf.SmartBp.Module.PaddleRuntime;

/// <summary>
/// <see cref="IPaddleRuntimeBootstrapper"/> 的实现。在 SmartBP 模块加载前、
/// 任何 PaddleInference native P/Invoke 前选择并加载唯一的 native runtime（CPU 或 CUDA）。
/// </summary>
public sealed class PaddleRuntimeBootstrapper : IPaddleRuntimeBootstrapper
{
    /// <summary>
    /// PaddleInference native 入口模块文件名。
    /// </summary>
    private const string NativeModuleName = "paddle_inference_c.dll";

    /// <summary>
    /// 指示 <see cref="LoadLibraryExW"/> 在加载目标 DLL 时，同时把该 DLL 所在目录加入依赖项搜索路径。
    /// </summary>
    private const uint LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR = 0x100;

    /// <summary>
    /// 指示 DLL 搜索时应包含通过 <see cref="AddDllDirectory"/> 注册的用户目录。
    /// </summary>
    private const uint LOAD_LIBRARY_SEARCH_USER_DIRS = 0x400;

    /// <summary>
    /// 指示 DLL 搜索时应包含 system32 目录。
    /// </summary>
    private const uint LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x800;

    private static readonly object NativeSearchDirectoryLock = new();
    private static readonly Dictionary<string, IntPtr> NativeSearchDirectoryCookies = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> ActiveRuntimeSearchDirectories = new(StringComparer.OrdinalIgnoreCase);

    private sealed class SearchPathRegistrationAttempt
    {
        public List<string> AddedDirectories { get; } = [];
        public bool NativeLoadAttempted { get; set; }

        public void Commit()
        {
            lock (NativeSearchDirectoryLock)
                foreach (var directory in AddedDirectories)
                    ActiveRuntimeSearchDirectories.Add(directory);
        }

        public bool TryRollback()
        {
            if (NativeLoadAttempted) return false;
            lock (NativeSearchDirectoryLock)
            {
                var succeeded = true;
                foreach (var directory in AddedDirectories)
                {
                    if (ActiveRuntimeSearchDirectories.Contains(directory)) continue;
                    if (!NativeSearchDirectoryCookies.TryGetValue(directory, out var cookie)) continue;
                    if (!RemoveDllDirectory(cookie))
                    {
                        succeeded = false;
                        continue;
                    }
                    NativeSearchDirectoryCookies.Remove(directory);
                }
                return succeeded;
            }
        }
    }

    private readonly ISettingsHostService _settingsHost;
    private readonly ICudaDeviceDetector _cudaDetector;
    private readonly IPaddleRuntimeManifestProvider _manifestProvider;
    private readonly IPaddleRuntimeComponentService _componentService;
    private readonly IPaddleCudaPrerequisiteSetupService _prerequisiteSetupService;
    private readonly ISmartBpModuleStorageProvider _moduleStorage;
    private readonly PaddleRuntimeState _state;
    private readonly ILogger<PaddleRuntimeBootstrapper> _logger;

    /// <summary>
    /// 初始化 <see cref="PaddleRuntimeBootstrapper"/> 类的新实例。
    /// </summary>
    /// <param name="settingsHost">应用设置宿主服务，用于读取用户偏好与历史 CUDA 故障记录。</param>
    /// <param name="cudaDetector">CUDA 设备检测器，用于枚举系统 NVIDIA GPU。</param>
    /// <param name="manifestProvider">Paddle runtime manifest 提供者，用于按 Compute Capability 解析 CUDA 包。</param>
    /// <param name="componentService">Paddle CUDA runtime 组件管理服务，用于查询已安装的 CUDA runtime 状态。</param>
    /// <param name="prerequisiteSetupService">CUDA/cuDNN 可再发行依赖管理服务。</param>
    /// <param name="moduleStorage">SmartBP 模块存储提供者，用于解析模块自带的 CPU runtime。</param>
    /// <param name="state">Paddle runtime 运行时状态，由 Bootstrap 在启动时写入。</param>
    /// <param name="logger">日志记录器。</param>
    /// <exception cref="ArgumentNullException">任一参数为 <see langword="null"/>。</exception>
    public PaddleRuntimeBootstrapper(
        ISettingsHostService settingsHost,
        ICudaDeviceDetector cudaDetector,
        IPaddleRuntimeManifestProvider manifestProvider,
        IPaddleRuntimeComponentService componentService,
        IPaddleCudaPrerequisiteSetupService prerequisiteSetupService,
        ISmartBpModuleStorageProvider moduleStorage,
        IPaddleRuntimeState state,
        ILogger<PaddleRuntimeBootstrapper> logger)
    {
        _settingsHost = settingsHost ?? throw new ArgumentNullException(nameof(settingsHost));
        _cudaDetector = cudaDetector ?? throw new ArgumentNullException(nameof(cudaDetector));
        _manifestProvider = manifestProvider ?? throw new ArgumentNullException(nameof(manifestProvider));
        _componentService = componentService ?? throw new ArgumentNullException(nameof(componentService));
        _prerequisiteSetupService = prerequisiteSetupService ?? throw new ArgumentNullException(nameof(prerequisiteSetupService));
        _moduleStorage = moduleStorage ?? throw new ArgumentNullException(nameof(moduleStorage));
        _state = (PaddleRuntimeState)(state ?? throw new ArgumentNullException(nameof(state)));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    public void Bootstrap(bool forceCpu)
    {
        var settings = _settingsHost.Settings;
        var preferredBackend = settings.PreferredOcrBackend;

        _logger.LogInformation(
            "Paddle runtime bootstrap starting. ForceCpu={ForceCpu}, PreferredBackend={PreferredBackend}, ProcessArchitecture={ProcessArchitecture}",
            forceCpu,
            preferredBackend,
            RuntimeInformation.ProcessArchitecture);

        // 1. 命令行强制 CPU
        if (forceCpu)
        {
            _logger.LogInformation("Bootstrap forced to CPU by command line argument --force-cpu-ocr.");
            LoadCpuAndCommit(
                devices: null,
                selectedDevice: null,
                cudaInstalled: false,
                cudaCompatible: false,
                error: null);
            return;
        }

        // 2. 一次性 CPU 强制保护（防止 CUDA 故障重启死循环）。
        //    仅在本次启动消费，消费后立即置回 false，下次启动恢复正常 CUDA 尝试。
        //    LastCudaFailure 仅保留诊断信息，不参与后端决策。
        if (settings.ForceCpuForNextLaunch)
        {
            _logger.LogWarning(
                "Bootstrap selecting CPU because ForceCpuForNextLaunch is set (one-shot protection). " +
                "LastCudaFailure={LastCudaFailure}, RuntimeVersion={RuntimeVersion}. Consuming the flag.",
                settings.LastCudaFailure,
                _manifestProvider.PaddleInferenceVersion);
            settings.ForceCpuForNextLaunch = false;
            _ = _settingsHost.SaveConfigAsync();
            LoadCpuAndCommit(
                devices: null,
                selectedDevice: null,
                cudaInstalled: false,
                cudaCompatible: false,
                error: !string.IsNullOrEmpty(settings.LastCudaFailure)
                    ? $"Previous CUDA failure: {settings.LastCudaFailure}"
                    : "Previous CUDA failure (one-shot CPU fallback).");
            return;
        }

        // 3. 版本升级后清除过期的 CUDA 故障诊断信息（仅清理，不短路）。
        if (!string.IsNullOrEmpty(settings.LastCudaFailure)
            && !string.Equals(
                settings.LastCudaFailureRuntimeVersion,
                _manifestProvider.PaddleInferenceVersion,
                StringComparison.Ordinal))
        {
            _logger.LogInformation(
                "LastCudaFailure was recorded for runtime version {LastVersion} but current version is {CurrentVersion}. Clearing stale failure record.",
                settings.LastCudaFailureRuntimeVersion,
                _manifestProvider.PaddleInferenceVersion);
            settings.LastCudaFailure = null;
            settings.LastCudaFailureRuntimeVersion = null;
            settings.LastCudaFailureIdentity = null;
        }

        // 4. 进程架构检查：PaddleInference native runtime 仅支持 x64
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            _logger.LogWarning(
                "Bootstrap selecting CPU because process architecture is not X64. ProcessArchitecture={ProcessArchitecture}",
                RuntimeInformation.ProcessArchitecture);
            LoadCpuAndCommit(
                devices: null,
                selectedDevice: null,
                cudaInstalled: false,
                cudaCompatible: false,
                error: null);
            return;
        }

        // 5. 用户偏好 CPU
        if (preferredBackend == OcrInferenceBackend.Cpu)
        {
            _logger.LogInformation("Bootstrap selecting CPU because PreferredOcrBackend is Cpu.");
            LoadCpuAndCommit(
                devices: null,
                selectedDevice: null,
                cudaInstalled: false,
                cudaCompatible: false,
                error: null);
            return;
        }

        // 6. 尝试 CUDA
        _logger.LogInformation(
            "Attempting CUDA runtime bootstrap. PreferredBackend={PreferredBackend}",
            preferredBackend);

        var devices = _cudaDetector.DetectDevices();
        _logger.LogInformation("CUDA device detection completed. DeviceCount={DeviceCount}", devices.Count);

        // 选择设备：PreferredCudaDeviceId 优先（须存在且受支持），否则第一个 IsSupported
        CudaDeviceInfo? selectedDevice = null;
        if (settings.PreferredCudaDeviceId.HasValue)
        {
            var preferred = devices.FirstOrDefault(d => d.DeviceId == settings.PreferredCudaDeviceId.Value);
            if (preferred is { IsSupported: true })
            {
                selectedDevice = preferred;
            }
            else
            {
                _logger.LogWarning(
                    "Preferred CUDA device {PreferredDeviceId} is not available or not supported. PreferredFound={PreferredFound}, PreferredSupported={PreferredSupported}",
                    settings.PreferredCudaDeviceId.Value,
                    preferred != null,
                    preferred?.IsSupported ?? false);
            }
        }

        selectedDevice ??= devices.FirstOrDefault(d => d.IsSupported);

        if (selectedDevice == null)
        {
            _logger.LogWarning(
                "No supported CUDA device found. Falling back to CPU. DetectedDeviceCount={DeviceCount}",
                devices.Count);
            LoadCpuAndCommit(
                devices: devices,
                selectedDevice: null,
                cudaInstalled: false,
                cudaCompatible: false,
                error: "No supported CUDA device detected.");
            return;
        }

        _logger.LogInformation(
            "Selected CUDA device. DeviceId={DeviceId}, Name={DeviceName}, ComputeCapability={Major}.{Minor}",
            selectedDevice.DeviceId,
            selectedDevice.DeviceName,
            selectedDevice.ComputeCapabilityMajor,
            selectedDevice.ComputeCapabilityMinor);

        // 检查 CUDA runtime 组件安装状态
        var installInfo = _componentService.GetInstallStatus();
        var cudaInstalled = installInfo.Status != PaddleRuntimeInstallStatus.NotInstalled;
        var cudaCompatible = installInfo.Status == PaddleRuntimeInstallStatus.Installed;

        if (installInfo.Status != PaddleRuntimeInstallStatus.Installed)
        {
            _logger.LogWarning(
                "CUDA runtime component is not ready. Status={Status}, PackageId={PackageId}. Falling back to CPU.",
                installInfo.Status,
                installInfo.PackageId);
            LoadCpuAndCommit(
                devices: devices,
                selectedDevice: selectedDevice,
                cudaInstalled: cudaInstalled,
                cudaCompatible: cudaCompatible,
                error: $"CUDA runtime component status is {installInfo.Status}.");
            return;
        }

        // 确认 manifest 中存在匹配 Compute Capability 的包
        var package = _manifestProvider.ResolveByComputeCapability(
            selectedDevice.ComputeCapabilityMajor,
            selectedDevice.ComputeCapabilityMinor);
        if (package == null)
        {
            _logger.LogWarning(
                "No manifest package matches Compute Capability {Major}.{Minor}. Falling back to CPU.",
                selectedDevice.ComputeCapabilityMajor,
                selectedDevice.ComputeCapabilityMinor);
            LoadCpuAndCommit(
                devices: devices,
                selectedDevice: selectedDevice,
                cudaInstalled: cudaInstalled,
                cudaCompatible: cudaCompatible,
                error: $"No manifest package for Compute Capability {selectedDevice.ComputeCapabilityMajor}.{selectedDevice.ComputeCapabilityMinor}.");
            return;
        }

        var failureIdentity = BuildCudaFailureIdentity(selectedDevice, package);
        if (preferredBackend == OcrInferenceBackend.Cuda &&
            string.Equals(settings.LastCudaFailureIdentity, failureIdentity, StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "Skipping a previously failed CUDA initialization for the unchanged device/runtime identity. DeviceId={DeviceId}, DeviceName={DeviceName}, DriverVersion={DriverVersion}, PackageId={PackageId}, RuntimeVersion={RuntimeVersion}",
                selectedDevice.DeviceId,
                selectedDevice.DeviceName,
                selectedDevice.CudaDriverVersion,
                package.PackageId,
                _manifestProvider.PaddleInferenceVersion);
            LoadCpuAndCommit(
                devices,
                selectedDevice,
                cudaInstalled,
                cudaCompatible,
                $"CUDA initialization previously failed for this GPU and runtime: {settings.LastCudaFailure}");
            return;
        }

        var prerequisiteStatus = _prerequisiteSetupService.GetInstallStatus(package);
        if (prerequisiteStatus != PaddleCudaPrerequisiteInstallStatus.Installed)
        {
            _logger.LogWarning(
                "CUDA/cuDNN prerequisites are not ready. PackageId={PackageId}, CUDA={CudaVersion}, cuDNN={CudnnVersion}, Status={Status}. Falling back to CPU.",
                package.PackageId, package.CudaVersion, package.CudnnVersion, prerequisiteStatus);
            LoadCpuAndCommit(
                devices: devices,
                selectedDevice: selectedDevice,
                cudaInstalled: cudaInstalled,
                cudaCompatible: cudaCompatible,
                error: $"CUDA {package.CudaVersion} / cuDNN {package.CudnnVersion} prerequisites are not installed.");
            return;
        }

        // CUDA runtime native 目录来自 Paddle 包的 install.json。
        var cudaRuntimeDirectory = installInfo.NativeDirectory;
        if (string.IsNullOrWhiteSpace(cudaRuntimeDirectory) || !Directory.Exists(cudaRuntimeDirectory))
        {
            _logger.LogWarning(
                "CUDA runtime NativeDirectory is missing or does not exist. NativeDirectory={NativeDirectory}. Falling back to CPU.",
                cudaRuntimeDirectory);
            LoadCpuAndCommit(
                devices: devices,
                selectedDevice: selectedDevice,
                cudaInstalled: cudaInstalled,
                cudaCompatible: cudaCompatible,
                error: "CUDA runtime native directory is missing.");
            return;
        }

        _logger.LogInformation(
            "Loading CUDA Paddle runtime. DeviceId={DeviceId}, PackageId={PackageId}, NativeDirectory={NativeDirectory}",
            selectedDevice.DeviceId,
            package.PackageId,
            cudaRuntimeDirectory);

        var cudaSearchPathAttempt = new SearchPathRegistrationAttempt();
        if (!RegisterPrerequisiteSearchDirectories(package, cudaSearchPathAttempt))
        {
            if (!cudaSearchPathAttempt.TryRollback())
            {
                MarkCudaRestartRequired(devices, selectedDevice, cudaInstalled, cudaCompatible,
                    "CUDA search paths could not be safely rolled back; restarting is required.", null);
                return;
            }
            LoadCpuAndCommit(devices, selectedDevice, cudaInstalled, cudaCompatible,
                "Unable to register the selected CUDA dependency DLL directories.");
            return;
        }

        // 尝试加载 CUDA DLL
        if (TryLoadNativeRuntime(cudaRuntimeDirectory, out var cudaModulePath, cudaSearchPathAttempt))
        {
            cudaSearchPathAttempt.Commit();
            _logger.LogInformation(
                "CUDA Paddle runtime native DLL loaded. ModulePath={ModulePath}", cudaModulePath);

            // 真实 GPU Predictor probe：LoadLibrary 成功 ≠ Predictor 能在 GPU 上跑。
            // runtime 与驱动/cuDNN 不匹配、显存初始化失败等只在实际创建 Predictor 时才暴露。
            // probe 失败则回退 CPU，避免 UI 显示 CUDA 启用但实际推理走 CPU 的假状态。
            if (!PaddleRuntimeProbe.TryProbeCudaPredictor(selectedDevice.DeviceId, _logger))
            {
                const string error = "CUDA Predictor probe failed after CUDA native runtime was loaded; CPU switching is deferred until restart.";
                _logger.LogError(
                    "CUDA Predictor probe failed after native load. CPU runtime will not be loaded into this process. DeviceId={DeviceId}, DeviceName={DeviceName}, DriverVersion={DriverVersion}, PackageId={PackageId}, RuntimeVersion={RuntimeVersion}, NativeModule={NativeModule}",
                    selectedDevice.DeviceId,
                    selectedDevice.DeviceName,
                    selectedDevice.CudaDriverVersion,
                    package.PackageId,
                    _manifestProvider.PaddleInferenceVersion,
                    cudaModulePath);
                RecordCudaFailure(settings, failureIdentity, error);
                _state.SetDetectedDevices(devices, selectedDevice);
                _state.SetCudaRuntimeStatus(cudaInstalled, cudaCompatible);
                _state.MarkUnavailable(error, cudaModulePath);
                _state.SetRestartRequired(true);
                return;
            }

            _logger.LogInformation(
                "CUDA Paddle runtime ready (probe passed). ModulePath={ModulePath}", cudaModulePath);
            _state.SetDetectedDevices(devices, selectedDevice);
            _state.SetCudaRuntimeStatus(cudaInstalled, cudaCompatible);
            _state.SetActiveBackend(OcrInferenceBackend.Cuda, selectedDevice.DeviceId, cudaModulePath);
            _state.SetRuntimeLoadError(null);
            return;
        }

        // CUDA 加载失败，回退 CPU
        _logger.LogWarning(
            "CUDA Paddle runtime load failed. Falling back to CPU. NativeDirectory={NativeDirectory}",
            cudaRuntimeDirectory);
        if (cudaModulePath is not null)
        {
            const string error = "A Paddle native module was already loaded from an unexpected path; switching to CPU requires restarting the process.";
            RecordCudaFailure(settings, failureIdentity, error);
            _state.SetDetectedDevices(devices, selectedDevice);
            _state.SetCudaRuntimeStatus(cudaInstalled, cudaCompatible);
            _state.MarkUnavailable(error, cudaModulePath);
            _state.SetRestartRequired(true);
            return;
        }
        if (cudaSearchPathAttempt.NativeLoadAttempted)
        {
            MarkCudaRestartRequired(devices, selectedDevice, cudaInstalled, cudaCompatible,
                "CUDA native loading failed after Windows began resolving the runtime; switching to CPU requires restarting the process.", null);
            return;
        }
        if (!cudaSearchPathAttempt.TryRollback())
        {
            MarkCudaRestartRequired(devices, selectedDevice, cudaInstalled, cudaCompatible,
                "CUDA search paths could not be safely rolled back; switching to CPU requires restarting the process.", null);
            return;
        }
        RecordCudaFailure(settings, failureIdentity, "CUDA Paddle runtime failed to load before the selected module became active.");
        LoadCpuAndCommit(
            devices: devices,
            selectedDevice: selectedDevice,
            cudaInstalled: cudaInstalled,
            cudaCompatible: cudaCompatible,
            error: "GPU runtime load failed.");
    }

    /// <summary>
    /// 加载 CPU runtime 并把最终状态写入 <see cref="IPaddleRuntimeState"/>。
    /// CPU runtime 目录为 <c>{ModuleRoot}/Runtime/Paddle/cpu/{PaddleInferenceRuntimeVersion}/native</c>。
    /// </summary>
    /// <param name="devices">已检测到的 CUDA 设备列表；尚未检测时为 <see langword="null"/>。</param>
    /// <param name="selectedDevice">已选中的 CUDA 设备；无设备时为 <see langword="null"/>。</param>
    /// <param name="cudaInstalled">CUDA runtime 组件是否已安装（用于状态展示）。</param>
    /// <param name="cudaCompatible">CUDA runtime 组件是否与当前版本兼容（用于状态展示）。</param>
    /// <param name="error">回退原因；正常选择 CPU 时为 <see langword="null"/>。</param>
    private void LoadCpuAndCommit(
        IReadOnlyList<CudaDeviceInfo>? devices,
        CudaDeviceInfo? selectedDevice,
        bool cudaInstalled,
        bool cudaCompatible,
        string? error)
    {
        var cpuRuntimeDirectory = Path.Combine(
            _moduleStorage.PaddleRuntimeRoot,
            "cpu",
            _manifestProvider.PaddleInferenceVersion,
            "native");

        string? modulePath = null;
        if (TryLoadNativeRuntime(cpuRuntimeDirectory, out var loadedPath))
        {
            modulePath = loadedPath;
            _logger.LogInformation("CPU Paddle runtime loaded. ModulePath={ModulePath}", modulePath);
        }
        else
        {
            _logger.LogError(
                "CPU Paddle runtime load failed. Directory={Directory}",
                cpuRuntimeDirectory);
            error ??= "CPU runtime load failed.";
        }

        _state.SetDetectedDevices(devices ?? Array.Empty<CudaDeviceInfo>(), selectedDevice);
        _state.SetCudaRuntimeStatus(cudaInstalled, cudaCompatible);
        _state.SetActiveBackend(modulePath is null ? OcrInferenceBackend.Unavailable : OcrInferenceBackend.Cpu, -1, modulePath);
        _state.SetRuntimeLoadError(error);
    }

    private void MarkCudaRestartRequired(
        IReadOnlyList<CudaDeviceInfo> devices,
        CudaDeviceInfo selectedDevice,
        bool cudaInstalled,
        bool cudaCompatible,
        string error,
        string? modulePath)
    {
        _state.SetDetectedDevices(devices, selectedDevice);
        _state.SetCudaRuntimeStatus(cudaInstalled, cudaCompatible);
        _state.MarkUnavailable(error, modulePath);
        _state.SetRestartRequired(true);
    }

    /// <summary>
    /// 在指定 runtime 目录中加载 <c>paddle_inference_c.dll</c>，并验证实际加载模块路径位于该目录内。
    /// </summary>
    /// <param name="runtimeDirectory">runtime native 目录绝对路径。</param>
    /// <param name="modulePath">加载成功时输出实际模块完整路径；失败时为 <see langword="null"/>。</param>
    /// <returns>加载并验证成功返回 <see langword="true"/>；否则 <see langword="false"/>。</returns>
    private bool TryLoadNativeRuntime(
        string runtimeDirectory,
        [NotNullWhen(true)] out string? modulePath,
        SearchPathRegistrationAttempt? attempt = null)
    {
        modulePath = null;

        if (string.IsNullOrWhiteSpace(runtimeDirectory) || !Directory.Exists(runtimeDirectory))
        {
            _logger.LogWarning("Runtime directory does not exist. Directory={Directory}", runtimeDirectory);
            return false;
        }

        var dllPath = Path.Combine(runtimeDirectory, NativeModuleName);
        if (!File.Exists(dllPath))
        {
            _logger.LogWarning("Paddle native module does not exist. Path={Path}", dllPath);
            return false;
        }

        // 注册 runtime 目录为用户 DLL 搜索目录
        if (!RegisterNativeSearchDirectory(runtimeDirectory, attempt))
            return false;

        // 加载 paddle_inference_c.dll
        var flags = LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_USER_DIRS | LOAD_LIBRARY_SEARCH_SYSTEM32;
        if (attempt is not null) attempt.NativeLoadAttempted = true;
        var handle = LoadLibraryExW(dllPath, IntPtr.Zero, flags);
        if (handle == IntPtr.Zero)
        {
            var win32Error = Marshal.GetLastWin32Error();
            _logger.LogError(
                "LoadLibraryExW failed. Path={Path}, Win32Error={Win32Error}",
                dllPath,
                win32Error);
            return false;
        }

        // 验证实际加载的模块路径，确保 Windows 没有加载到错误版本
        if (!TryVerifyLoadedModulePath(runtimeDirectory, out var actualPath))
        {
            _logger.LogError(
                "Loaded paddle_inference_c.dll is not located in the selected runtime directory. SelectedDirectory={Directory}, ActualPath={ActualPath}",
                runtimeDirectory,
                actualPath);
            modulePath = actualPath;
            FreeLibrary(handle);
            return false;
        }

        var version = FileVersionInfo.GetVersionInfo(actualPath!).FileVersion ?? "unknown";
        _logger.LogInformation(
            "Verified loaded Paddle native module. ActualPath={ActualPath}, FileVersion={FileVersion}, ProcessArchitecture={ProcessArchitecture}",
            actualPath,
            version,
            RuntimeInformation.ProcessArchitecture);
        modulePath = actualPath!;
        return true;
    }

    /// <summary>
    /// 将明确匹配所选 Paddle 包的系统或模块私有 CUDA/cuDNN 目录加入当前进程的安全 DLL 搜索路径。
    /// </summary>
    /// <param name="package">选中设备对应的 Paddle 包。</param>
    /// <returns>所有依赖目录均成功注册时返回 true；缺失或注册失败时返回 false。</returns>
    private bool RegisterPrerequisiteSearchDirectories(PaddleRuntimePackageInfo package, SearchPathRegistrationAttempt attempt)
    {
        var directories = _prerequisiteSetupService.GetDllSearchDirectories(package);
        if (directories.Count == 0) return false;
        foreach (var directory in directories)
        {
            if (!Directory.Exists(directory))
                return false;

            if (!RegisterNativeSearchDirectory(directory, attempt))
            {
                _logger.LogWarning(
                    "AddDllDirectory failed for CUDA prerequisite directory. Directory={Directory}, Win32Error={Win32Error}",
                    directory,
                    Marshal.GetLastWin32Error());
                return false;
            }
            else
            {
                _logger.LogInformation("Registered CUDA prerequisite DLL directory. Directory={Directory}", directory);
            }
        }
        return true;
    }

    private bool RegisterNativeSearchDirectory(string directory, SearchPathRegistrationAttempt? attempt = null)
    {
        var normalized = Path.GetFullPath(directory);
        lock (NativeSearchDirectoryLock)
        {
            if (NativeSearchDirectoryCookies.ContainsKey(normalized))
                return true;

            var cookie = AddDllDirectory(normalized);
            if (cookie == IntPtr.Zero)
            {
                _logger.LogWarning(
                    "AddDllDirectory failed. Directory={Directory}, Win32Error={Win32Error}, ProcessArchitecture={ProcessArchitecture}",
                    normalized,
                    Marshal.GetLastWin32Error(),
                    RuntimeInformation.ProcessArchitecture);
                return false;
            }

            // Runtime handles are process-lifetime resources. Keep the directory cookie
            // for the lifetime of a committed runtime. A failed pre-load attempt owns
            // this cookie and can remove it before any native load was attempted.
            NativeSearchDirectoryCookies.Add(normalized, cookie);
            attempt?.AddedDirectories.Add(normalized);
            _logger.LogInformation("Registered native DLL search directory. Directory={Directory}", normalized);
            return true;
        }
    }

    private string BuildCudaFailureIdentity(CudaDeviceInfo device, PaddleRuntimePackageInfo package)
    {
        var identity = string.Join(
            "|",
            _manifestProvider.PaddleInferenceVersion,
            package.PackageId,
            package.CudaVersion,
            package.CudnnVersion,
            device.DeviceId,
            device.DeviceName,
            $"{device.ComputeCapabilityMajor}.{device.ComputeCapabilityMinor}",
            device.CudaDriverVersion);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
    }

    private void RecordCudaFailure(Settings settings, string failureIdentity, string message)
    {
        settings.LastCudaFailure = message;
        settings.LastCudaFailureRuntimeVersion = _manifestProvider.PaddleInferenceVersion;
        settings.LastCudaFailureIdentity = failureIdentity;
        settings.ForceCpuForNextLaunch = true;
        _ = _settingsHost.SaveConfigAsync();
    }

    /// <summary>
    /// 在当前进程已加载模块中查找 <c>paddle_inference_c.dll</c>，并验证其路径位于指定目录内。
    /// </summary>
    /// <param name="expectedDirectory">期望的 runtime 目录绝对路径。</param>
    /// <param name="actualPath">输出实际模块路径；未找到时为 <see langword="null"/>。</param>
    /// <returns>模块已加载且路径位于期望目录内返回 <see langword="true"/>；否则 <see langword="false"/>。</returns>
    private bool TryVerifyLoadedModulePath(string expectedDirectory, out string? actualPath)
    {
        actualPath = null;
        try
        {
            var module = Process.GetCurrentProcess().Modules.OfType<ProcessModule>()
                .FirstOrDefault(m => string.Equals(m.ModuleName, NativeModuleName, StringComparison.OrdinalIgnoreCase));
            if (module == null)
            {
                _logger.LogWarning("paddle_inference_c.dll was not found in loaded process modules.");
                return false;
            }

            actualPath = module.FileName;
            if (string.IsNullOrWhiteSpace(actualPath))
            {
                return false;
            }

            var normalizedExpected = Path.GetFullPath(expectedDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var normalizedActual = Path.GetFullPath(actualPath);
            if (!normalizedActual.StartsWith(normalizedExpected, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to verify loaded module path. ExpectedDirectory={Directory}",
                expectedDirectory);
            return false;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr AddDllDirectory(string lpPathName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveDllDirectory(IntPtr cookie);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr hModule);
}
