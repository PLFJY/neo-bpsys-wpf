using System.IO;
using System.Threading;

namespace neo_bpsys_wpf.Services.SmartBpModule;

/// <summary>持有已验证 SmartBP 发布归档的只读句柄，防止校验后文件被替换或写入。</summary>
public sealed class SmartBpVerifiedArchive : IDisposable
{
    private FileStream? _lease;

    internal SmartBpVerifiedArchive(
        string archivePath,
        string workingRoot,
        string source,
        long size,
        string sha256,
        bool reusedCache,
        FileStream lease)
    {
        ArchivePath = archivePath;
        WorkingRoot = workingRoot;
        Source = source;
        Size = size;
        Sha256 = sha256;
        ReusedCache = reusedCache;
        _lease = lease;
    }

    /// <summary>获取已验证归档的完整路径。</summary>
    public string ArchivePath { get; }

    /// <summary>获取归档所在的受管理工作缓存目录。</summary>
    public string WorkingRoot { get; }

    /// <summary>获取提供归档的发布来源。</summary>
    public string Source { get; }

    /// <summary>获取通过校验的归档大小（字节）。</summary>
    public long Size { get; }

    /// <summary>获取通过校验的归档 SHA-256。</summary>
    public string Sha256 { get; }

    /// <summary>获取该归档是否来自先前已经验证的缓存。</summary>
    public bool ReusedCache { get; }

    /// <summary>释放归档只读句柄，允许后续清理或替换该缓存文件。</summary>
    public void Dispose() => Interlocked.Exchange(ref _lease, null)?.Dispose();
}
