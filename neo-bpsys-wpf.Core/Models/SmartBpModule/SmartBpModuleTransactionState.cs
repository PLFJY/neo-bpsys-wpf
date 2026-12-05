namespace neo_bpsys_wpf.Core.Models.SmartBpModule;

/// <summary>SmartBP 模块安装事务类型。</summary>
public enum SmartBpModuleTransactionKind
{
    /// <summary>首次安装。</summary>
    Install,
    /// <summary>更新或修复。</summary>
    Update,
    /// <summary>本地归档导入。</summary>
    ArchiveImport,
    /// <summary>模块目录迁移。</summary>
    PathMigration
}

/// <summary>可从持久化记录恢复的 SmartBP 模块安装事务阶段。</summary>
public enum SmartBpModuleTransactionPhase
{
    /// <summary>正在目标卷准备候选目录。</summary>
    Preparing,
    /// <summary>候选目录已完成完整性校验。</summary>
    Prepared,
    /// <summary>候选目录已准备，等待下次进程激活。</summary>
    AwaitingRestart,
    /// <summary>原目标已移入备份目录。</summary>
    BackupMoved,
    /// <summary>候选目录已提交到目标路径，尚未完成初始化。</summary>
    CandidateCommitted,
    /// <summary>新模块已完成初始化。</summary>
    Activated,
    /// <summary>等待下次进程执行兼容回滚。</summary>
    RollbackPending,
    /// <summary>模块已激活，只剩安全清理工作。</summary>
    CleanupPending,
    /// <summary>失败安装已回退至原目录，记录保留供后续新候选安全替换。</summary>
    RolledBack,
    /// <summary>模块已激活；未知文件或不可安全删除的旧目录已终态保留。</summary>
    CleanupRetained
}

/// <summary>最近一次 SmartBP 生命周期操作的对外状态。</summary>
public enum SmartBpModuleOperationStatus
{
    /// <summary>当前没有待报告操作。</summary>
    Idle,
    /// <summary>操作正在执行。</summary>
    Running,
    /// <summary>操作成功且模块可用。</summary>
    Ready,
    /// <summary>操作成功，但模块当前未加载或活动目录没有改变。</summary>
    Succeeded,
    /// <summary>候选安装已安全暂存，需重启后激活。</summary>
    PendingRestart,
    /// <summary>其他生命周期操作正在执行。</summary>
    Busy,
    /// <summary>操作在提交前已取消。</summary>
    Cancelled,
    /// <summary>未找到可加载或修复的安装。</summary>
    NotInstalled,
    /// <summary>模块需要修复或回滚。</summary>
    RepairRequired,
    /// <summary>操作失败。</summary>
    Failed
}

/// <summary>
/// SmartBP 模块安装或迁移的持久化事务记录。该记录只描述恢复所需事实，不承担通用工作流用途。
/// </summary>
public sealed class SmartBpModuleTransactionState
{
    /// <summary>事务协议版本。</summary>
    public int ProtocolVersion { get; set; } = 1;

    /// <summary>关联安装、迁移及诊断日志的唯一操作标识。</summary>
    public string OperationId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>事务类型。</summary>
    public SmartBpModuleTransactionKind Kind { get; set; }

    /// <summary>事务当前持久化阶段。</summary>
    public SmartBpModuleTransactionPhase Phase { get; set; }

    /// <summary>当前运行或迁移来源路径。</summary>
    public string? SourceRoot { get; set; }

    /// <summary>本次事务的最终安装路径。</summary>
    public string TargetRoot { get; set; } = string.Empty;

    /// <summary>位于目标卷、用于原子目录重命名的完整候选路径。</summary>
    public string StagingRoot { get; set; } = string.Empty;

    /// <summary>目标卷上暂存的旧安装备份路径。</summary>
    public string BackupRoot { get; set; } = string.Empty;

    /// <summary>候选模块版本。</summary>
    public string? ModuleVersion { get; set; }

    /// <summary>候选模块运行时 ABI。</summary>
    public int? RuntimeAbiVersion { get; set; }

    /// <summary>候选模块 RID。</summary>
    public string? Rid { get; set; }

    /// <summary>候选发布文件的内容指纹。</summary>
    public string? ContentFingerprint { get; set; }

    /// <summary>事务创建时间。</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>最近一次初始化尝试次数，用于阻止无限失败重启。</summary>
    public int ActivationAttemptCount { get; set; }

    /// <summary>清理暂时性失败重试次数。</summary>
    public int CleanupAttemptCount { get; set; }

    /// <summary>激活成功时间。</summary>
    public DateTimeOffset? ActivatedAt { get; set; }

    /// <summary>最近失败阶段。</summary>
    public string? LastFailedStage { get; set; }

    /// <summary>最近一次操作或恢复错误。</summary>
    public string? LastError { get; set; }

    /// <summary>旧安装清理结果说明；无法确认归属的文件以保留结果记录。</summary>
    public string? CleanupResult { get; set; }

    /// <summary>替换待处理计划后，仍待安全回收的旧暂存目录。</summary>
    public List<SmartBpModuleStagingReference> SupersededStagingRoots { get; set; } = [];
}

/// <summary>旧事务暂存目录的路径所有权信息。</summary>
public sealed class SmartBpModuleStagingReference
{
    /// <summary>旧操作的唯一标识；旧版 Pending 目录使用 <c>legacy</c>。</summary>
    public string OperationId { get; set; } = string.Empty;

    /// <summary>旧暂存目录对应的安装目标。</summary>
    public string TargetRoot { get; set; } = string.Empty;

    /// <summary>旧暂存目录路径。</summary>
    public string StagingRoot { get; set; } = string.Empty;

    /// <summary>该路径是旧安装备份目录，必须通过模块归属验证后才可删除。</summary>
    public bool IsBackup { get; set; }
}
