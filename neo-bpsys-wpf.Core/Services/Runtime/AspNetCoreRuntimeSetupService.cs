using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core.Abstractions.Services;

namespace neo_bpsys_wpf.Core.Services.Runtime;

/// <summary>
/// ASP.NET Core Runtime 安装引导流程的状态。
/// </summary>
public enum AspNetCoreRuntimeSetupState
{
    /// <summary>空闲，尚未开始或已重置。</summary>
    Idle,
    /// <summary>正在在线查询最新版本。</summary>
    FetchingRelease,
    /// <summary>正在下载 installer。</summary>
    Downloading,
    /// <summary>installer 下载已暂停。</summary>
    Paused,
    /// <summary>正在校验 installer 哈希。</summary>
    Verifying,
    /// <summary>正在执行静默安装（等待 UAC 确认与 installer 退出）。</summary>
    Installing,
    /// <summary>安装已完成并通过重新检测，等待用户重启应用。</summary>
    AwaitingRestart,
    /// <summary>流程失败，参见 <see cref="AspNetCoreRuntimeSetupStatus.ErrorMessage"/>。</summary>
    Failed
}

/// <summary>
/// 表示 <see cref="AspNetCoreRuntimeSetupService"/> 的当前状态快照。
/// </summary>
/// <param name="State">当前阶段。</param>
/// <param name="DownloadProgress">下载进度，范围 0-100；非下载阶段为 0。</param>
/// <param name="PendingVersion">正在处理的 ASP.NET Core Runtime 版本号；尚未获取则为 <c>null</c>。</param>
/// <param name="ErrorMessage">失败原因；非失败状态为 <c>null</c>。</param>
public sealed record AspNetCoreRuntimeSetupStatus(
    AspNetCoreRuntimeSetupState State,
    double DownloadProgress,
    string? PendingVersion,
    string? ErrorMessage)
{
    /// <summary>
    /// 默认的空闲状态。
    /// </summary>
    public static AspNetCoreRuntimeSetupStatus Idle { get; } = new(AspNetCoreRuntimeSetupState.Idle, 0, null, null);

    /// <summary>
    /// 当前是否处于忙态（任何进行中的阶段）。
    /// </summary>
    public bool IsBusy => State is AspNetCoreRuntimeSetupState.FetchingRelease
        or AspNetCoreRuntimeSetupState.Downloading
        or AspNetCoreRuntimeSetupState.Paused
        or AspNetCoreRuntimeSetupState.Verifying
        or AspNetCoreRuntimeSetupState.Installing;
}

/// <summary>
/// 封装 ASP.NET Core Runtime 的下载、校验、静默安装与重启标记流程。
/// </summary>
public sealed class AspNetCoreRuntimeSetupService
{
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(5);
    private static readonly string DownloadDirectory = Path.Combine(Path.GetTempPath(), "neo-bpsys-wpf_WebRenderer");

    private readonly AspNetCoreRuntimeDetector _runtimeDetector;
    private readonly AspNetCoreRuntimeReleaseFeed _releaseFeed;
    private readonly IGlobalRestartService _globalRestartService;
    private readonly ILogger<AspNetCoreRuntimeSetupService> _logger;
    private readonly IFileDownloadService _fileDownloadService;
    private int _running;
    private AspNetCoreRuntimeSetupStatus _status = AspNetCoreRuntimeSetupStatus.Idle;
    private IFileDownloadOperation? _currentDownload;
    private CancellationTokenSource? _setupCancellation;

    /// <summary>
    /// 初始化 <see cref="AspNetCoreRuntimeSetupService"/>。
    /// </summary>
    /// <param name="runtimeDetector">ASP.NET Core Runtime 检测器。</param>
    /// <param name="releaseFeed">官方 release metadata 查询服务。</param>
    /// <param name="globalRestartService">全局重启状态服务。</param>
    /// <param name="logger">日志记录器。</param>
    /// <param name="fileDownloadService">统一文件下载服务。</param>
    public AspNetCoreRuntimeSetupService(
        AspNetCoreRuntimeDetector runtimeDetector,
        AspNetCoreRuntimeReleaseFeed releaseFeed,
        IGlobalRestartService globalRestartService,
        ILogger<AspNetCoreRuntimeSetupService> logger,
        IFileDownloadService fileDownloadService)
    {
        _runtimeDetector = runtimeDetector;
        _releaseFeed = releaseFeed;
        _globalRestartService = globalRestartService;
        _logger = logger;
        _fileDownloadService = fileDownloadService;
    }

    /// <summary>
    /// 当前状态快照。
    /// </summary>
    public AspNetCoreRuntimeSetupStatus Status => _status;

    /// <summary>
    /// 状态变化时触发；订阅者应在 UI 线程上刷新。
    /// </summary>
    public event EventHandler? StatusChanged;

    /// <summary>暂停 runtime installer 下载。</summary>
    public void PauseDownload() => _currentDownload?.Pause();

    /// <summary>恢复 runtime installer 下载。</summary>
    public void ResumeDownload() => _currentDownload?.Resume();

    /// <summary>取消安装引导流程并保留部分下载文件。</summary>
    public void Cancel() => _setupCancellation?.Cancel();

    /// <summary>
    /// 执行完整的下载-校验-安装-重启标记流程。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>异步任务。流程结束后的最终状态通过 <see cref="Status"/> 与 <see cref="StatusChanged"/> 暴露。</returns>
    public async Task RunSetupAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            return;
        _setupCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            await RunSetupCoreAsync(_setupCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_setupCancellation.IsCancellationRequested)
        {
            SetStatus(AspNetCoreRuntimeSetupStatus.Idle);
        }
        finally
        {
            _setupCancellation.Dispose();
            _setupCancellation = null;
            _running = 0;
        }
    }

    private async Task RunSetupCoreAsync(CancellationToken cancellationToken)
    {
        SetStatus(new AspNetCoreRuntimeSetupStatus(AspNetCoreRuntimeSetupState.FetchingRelease, 0, null, null));

        var release = await _releaseFeed.FetchLatestAsync(cancellationToken).ConfigureAwait(false);
        if (release is null)
        {
            _logger.LogWarning("Online release metadata fetch failed; falling back to known version {Version}", AspNetCoreRuntimeReleaseFeed.KnownFallbackVersion);
            release = _releaseFeed.GetFallback();
        }

        // 远端 feed 的版本号与下载地址属于外部输入：先做版本号字符集与受信任下载地址校验，
        // 避免把下载内容写到临时目录之外，或以管理员权限执行任意可执行文件。
        if (!IsSafeVersionComponent(release.Version)
            || !TryGetTrustedInstallerUri(release.DownloadUrl, out var installerUri))
        {
            _logger.LogError(
                "Rejected ASP.NET Core runtime release metadata. Version={Version}, DownloadUrl={DownloadUrl}",
                release.Version, release.DownloadUrl);
            SetStatus(new AspNetCoreRuntimeSetupStatus(AspNetCoreRuntimeSetupState.Failed, 0, release.Version,
                "官方运行时版本或下载地址校验失败，已取消安装。请稍后重试或使用“打开官方下载页”手动安装。"));
            return;
        }

        SetStatus(new AspNetCoreRuntimeSetupStatus(AspNetCoreRuntimeSetupState.Downloading, 0, release.Version, null));

        Directory.CreateDirectory(DownloadDirectory);
        var installerPath = Path.Combine(DownloadDirectory, $"aspnetcore-runtime-{release.Version}-win-x64.exe");
        if (!IsUnderDirectory(installerPath, DownloadDirectory))
        {
            _logger.LogError("Resolved installer path escapes the download directory: {InstallerPath}", installerPath);
            SetStatus(new AspNetCoreRuntimeSetupStatus(AspNetCoreRuntimeSetupState.Failed, 0, release.Version,
                "安装包路径校验失败，已取消安装。请稍后重试或使用“打开官方下载页”手动安装。"));
            return;
        }
        CleanupFile(installerPath);

        try
        {
            await DownloadInstallerAsync(installerUri, installerPath, release.Version, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Failed to download ASP.NET Core runtime installer from {Url}", release.DownloadUrl);
            CleanupFile(installerPath);
            SetStatus(new AspNetCoreRuntimeSetupStatus(AspNetCoreRuntimeSetupState.Failed, 0, release.Version, $"下载失败：{ex.Message}"));
            return;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            CleanupFile(installerPath);
            SetStatus(AspNetCoreRuntimeSetupStatus.Idle);
            return;
        }

        // 自动安装必须以管理员权限执行下载文件，因此没有官方校验值时拒绝继续，避免执行未校验内容。
        if (string.IsNullOrWhiteSpace(release.Sha512))
        {
            CleanupFile(installerPath);
            _logger.LogError("ASP.NET Core runtime release metadata did not provide SHA-512; refusing to execute an unverified installer.");
            SetStatus(new AspNetCoreRuntimeSetupStatus(AspNetCoreRuntimeSetupState.Failed, 0, release.Version,
                "官方元数据未提供安装包校验值，已取消自动安装。请稍后重试或使用“打开官方下载页”手动安装。"));
            return;
        }

        SetStatus(new AspNetCoreRuntimeSetupStatus(AspNetCoreRuntimeSetupState.Verifying, 0, release.Version, null));
        if (!await VerifySha512Async(installerPath, release.Sha512, cancellationToken).ConfigureAwait(false))
        {
            CleanupFile(installerPath);
            SetStatus(new AspNetCoreRuntimeSetupStatus(AspNetCoreRuntimeSetupState.Failed, 0, release.Version, "installer 校验失败，文件可能已损坏。"));
            return;
        }

        SetStatus(new AspNetCoreRuntimeSetupStatus(AspNetCoreRuntimeSetupState.Installing, 0, release.Version, null));

        int exitCode;
        try
        {
            exitCode = await RunInstallerAsync(installerPath, cancellationToken).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            _logger.LogWarning(ex, "UAC elevation was declined by the user.");
            SetStatus(new AspNetCoreRuntimeSetupStatus(AspNetCoreRuntimeSetupState.Failed, 0, release.Version, "安装被取消（UAC 未授权）。可点击“打开官方下载页”手动安装。"));
            return;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Installer execution failed.");
            SetStatus(new AspNetCoreRuntimeSetupStatus(AspNetCoreRuntimeSetupState.Failed, 0, release.Version, $"安装执行失败：{ex.Message}"));
            return;
        }

        if (exitCode != 0)
        {
            _logger.LogError("ASP.NET Core runtime installer exited with code {ExitCode}", exitCode);
            SetStatus(new AspNetCoreRuntimeSetupStatus(AspNetCoreRuntimeSetupState.Failed, 0, release.Version, $"安装失败，installer 退出码：{exitCode}。可点击“打开官方下载页”手动安装。"));
            return;
        }

        var recheck = await _runtimeDetector.DetectAsync().ConfigureAwait(false);
        if (!recheck.IsAvailable)
        {
            _logger.LogError("Recheck after install reported runtime still unavailable: {Error}", recheck.ErrorMessage);
            SetStatus(new AspNetCoreRuntimeSetupStatus(AspNetCoreRuntimeSetupState.Failed, 0, release.Version, "安装已完成，但未能检测到 ASP.NET Core Runtime。请重启应用后再试，或手动从官方下载页安装。"));
            return;
        }

        _globalRestartService.IsRestartRequired = true;
        SetStatus(new AspNetCoreRuntimeSetupStatus(AspNetCoreRuntimeSetupState.AwaitingRestart, 100, release.Version, null));
    }

    private async Task DownloadInstallerAsync(Uri downloadUri, string installerPath, string version, CancellationToken cancellationToken)
    {
        var operation = _fileDownloadService.CreateDownload(new FileDownloadRequest(
            downloadUri,
            installerPath)
        {
            UserAgent = "neo-bpsys-wpf"
        });
        _currentDownload = operation;
        operation.StateChanged += OnStateChanged;
        try
        {
            await operation.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            operation.StateChanged -= OnStateChanged;
            if (ReferenceEquals(_currentDownload, operation))
                _currentDownload = null;
        }

        void OnStateChanged(object? sender, EventArgs args)
        {
            var state = operation.State == FileDownloadState.Paused
                ? AspNetCoreRuntimeSetupState.Paused
                : AspNetCoreRuntimeSetupState.Downloading;
            SetStatus(new AspNetCoreRuntimeSetupStatus(
                state,
                operation.Progress.Percentage ?? 0,
                version,
                null));
        }
    }

    private static async Task<bool> VerifySha512Async(string filePath, string expectedHash, CancellationToken cancellationToken)
    {
        var normalized = expectedHash.Trim().ToUpperInvariant();
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
        var actualBytes = await SHA512.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        var actual = Convert.ToHexString(actualBytes);
        return string.Equals(actual, normalized, StringComparison.Ordinal);
    }

    private async Task<int> RunInstallerAsync(string installerPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo(installerPath)
        {
            Arguments = "/quiet /norestart",
            Verb = "runas",
            UseShellExecute = true
        };
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 installer 进程。");
        // 安装进程已提交给 Windows 后，取消下载流程不能提前释放全局安装门闩。
        // 否则另一个模块可能在旧安装器尚未退出时启动第二个安装器。
        using var cts = new CancellationTokenSource(InstallTimeout);
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try { process.Kill(true); }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                { _logger.LogWarning(ex, "Runtime installer is still running; keeping installation serialized until it exits"); }
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            throw new TimeoutException($"安装超时（{InstallTimeout.TotalMinutes:0} 分钟）。");
        }
        return process.ExitCode;
    }

    private void SetStatus(AspNetCoreRuntimeSetupStatus status)
    {
        _status = status;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 校验远端返回的版本号可以安全地作为本地安装包文件名的一部分。
    /// 仅允许 ASCII 字母、数字、<c>.</c>、<c>-</c>、<c>+</c>，并拒绝路径穿越形式。
    /// </summary>
    /// <param name="version">远程 release metadata 中的版本号。</param>
    /// <returns>可安全用于文件名时返回 <see langword="true"/>。</returns>
    internal static bool IsSafeVersionComponent(string version)
    {
        if (string.IsNullOrWhiteSpace(version) || version.Length > 64)
            return false;
        if (version[0] == '.' || version[^1] == '.')
            return false;
        foreach (var character in version)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-' or '+'))
                return false;
        }

        return !version.Contains("..", StringComparison.Ordinal);
    }

    /// <summary>官方 ASP.NET Core Runtime installer 允许的下载主机。</summary>
    private static readonly string[] TrustedInstallerHosts =
    [
        "dotnet.microsoft.com",
        "dotnetcli.azureedge.net",
        "dotnetbuilds.azureedge.net",
        "download.visualstudio.microsoft.com"
    ];

    /// <summary>
    /// 校验远端下载地址是官方 HTTPS 地址，避免以管理员权限执行任意来源的可执行文件。
    /// </summary>
    /// <param name="downloadUrl">release metadata 中的 win-x64 installer 直链。</param>
    /// <param name="uri">校验通过后的绝对 URI。</param>
    /// <returns>地址受信任时返回 <see langword="true"/>。</returns>
    internal static bool TryGetTrustedInstallerUri(string downloadUrl, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps)
            return false;

        var host = parsed.DnsSafeHost;
        if (!TrustedInstallerHosts.Any(trusted =>
                string.Equals(host, trusted, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + trusted, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    /// <summary>
    /// 判断路径是否位于指定目录内（含大小写不敏感比较与目录边界检查）。
    /// </summary>
    /// <param name="path">待校验路径。</param>
    /// <param name="directory">目标目录。</param>
    /// <returns>路径位于目录内时返回 <see langword="true"/>。</returns>
    internal static bool IsUnderDirectory(string path, string directory)
    {
        var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                   + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static void CleanupFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
