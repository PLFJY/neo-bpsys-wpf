using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Models.SmartBpModule;

namespace neo_bpsys_wpf.Services.SmartBpModule;

/// <summary>SmartBP 模块候选安装、同卷提交及持久化恢复。</summary>
public sealed partial class SmartBpModuleManager
{
    private const string ModuleTransactionFileName = "SmartBpModuleTransaction.json";

    /// <summary>当前 SmartBP 安装事务文件。</summary>
    public static string TransactionFilePath => Path.Combine(AppConstants.AppDataPath, ModuleTransactionFileName);

    private SmartBpModuleTransactionState PrepareTransactionalModuleRoot(
        string candidateRoot,
        string targetRoot,
        string? sourceRoot,
        SmartBpModuleTransactionKind kind,
        bool relocateRuntime,
        CancellationToken cancellationToken = default)
    {
        var candidate = NormalizePath(candidateRoot);
        var target = NormalizePath(targetRoot);
        var source = string.IsNullOrWhiteSpace(sourceRoot) ? null : NormalizePath(sourceRoot);
        if (IsSameOrChildPath(candidate, target) || IsSameOrChildPath(target, candidate) ||
            (source is not null && !string.Equals(source, target, StringComparison.OrdinalIgnoreCase) &&
             (IsSameOrChildPath(source, target) || IsSameOrChildPath(target, source))))
            throw new InvalidOperationException("SmartBP transaction paths overlap.");
        if (!ValidateModuleDirectoryCore(candidate, allowDevelopmentDirectory: false, out var manifest, out var candidateError, verifyHashes: true))
            throw new InvalidOperationException($"SmartBP transaction candidate is invalid: {candidateError}");
        if (!TryValidateModuleOperationTarget(target, "transaction preparation", out var targetOwnership))
            throw new InvalidOperationException(LastFailureMessage);
        if (targetOwnership is not (ModuleDirectoryOwnership.Missing or ModuleDirectoryOwnership.Empty or ModuleDirectoryOwnership.Owned))
            throw new InvalidOperationException("SmartBP transaction target contains files whose ownership cannot be confirmed.");
        if (source is not null && !Directory.Exists(source))
            throw new DirectoryNotFoundException($"SmartBP transaction source directory does not exist: {source}");

        var targetParent = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(targetParent);
        EnsureTargetVolumeHasSpace(candidate, targetParent, targetOwnership == ModuleDirectoryOwnership.Owned ? target : source, cancellationToken);

        var operationId = _currentLifecycleOperationId ?? Guid.NewGuid().ToString("N");
        var targetName = Path.GetFileName(target);
        var staging = Path.Combine(targetParent, $".{targetName}.install-{operationId}");
        var backup = Path.Combine(targetParent, $".{targetName}.backup-{operationId}");
        var previous = ReadModuleTransactionState(out var transactionReadError);
        if (transactionReadError is not null)
            throw new InvalidDataException("SmartBP transaction state cannot be read; existing recovery evidence was retained.", transactionReadError);
        if (previous is not null && previous.Phase is not (SmartBpModuleTransactionPhase.Prepared or SmartBpModuleTransactionPhase.AwaitingRestart or SmartBpModuleTransactionPhase.Activated or SmartBpModuleTransactionPhase.CleanupPending or SmartBpModuleTransactionPhase.CleanupRetained or SmartBpModuleTransactionPhase.RollbackPending or SmartBpModuleTransactionPhase.RolledBack))
            throw new InvalidOperationException($"SmartBP transaction {previous.OperationId} is still committing and cannot be replaced.");
        if (previous is not null && previous.Phase is SmartBpModuleTransactionPhase.Prepared or SmartBpModuleTransactionPhase.AwaitingRestart)
        {
            if (!Directory.Exists(previous.TargetRoot) && !Directory.Exists(previous.StagingRoot) && !Directory.Exists(previous.BackupRoot))
            {
                ClearTransactionMovePending(previous);
                ClearPendingModuleRootIfMatches(previous.TargetRoot);
                RemoveModuleTransactionState(previous);
                previous = null;
            }
            else
            {
                ValidateTransactionPrivatePaths(previous);
                var previousCandidateError = "staging directory is missing";
                if (!Directory.Exists(previous.StagingRoot) ||
                    !ValidateTransactionCandidateIdentity(previous, previous.StagingRoot, out previousCandidateError))
                    throw new InvalidDataException($"The existing pending SmartBP candidate cannot be safely replaced: {previousCandidateError}");
            }
        }
        var existingMovePending = ReadMovePendingState();
        var legacyPreparedRoot = previous is null && existingMovePending is not null &&
                                 !string.IsNullOrWhiteSpace(existingMovePending.PreparedRoot) &&
                                 IsManagedPendingArchivePath(existingMovePending.PreparedRoot)
            ? NormalizePath(existingMovePending.PreparedRoot)
            : null;
        if (legacyPreparedRoot is not null &&
            !ValidateModuleDirectoryCore(legacyPreparedRoot, allowDevelopmentDirectory: false, out _, out var legacyPreparedError, verifyHashes: true))
            throw new InvalidDataException($"The legacy pending SmartBP candidate cannot be safely replaced: {legacyPreparedError}");

        var state = new SmartBpModuleTransactionState
        {
            OperationId = operationId,
            Kind = kind,
            Phase = SmartBpModuleTransactionPhase.Preparing,
            SourceRoot = source,
            TargetRoot = target,
            StagingRoot = staging,
            BackupRoot = backup,
            ModuleVersion = manifest?.ModuleVersion,
            RuntimeAbiVersion = manifest?.RuntimeAbiVersion,
            Rid = manifest?.Rid
        };
        if (previous is null)
            WriteModuleTransactionState(state);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(staging);
            CopyDirectory(candidate, staging, cancellationToken: cancellationToken);

            var assetSources = new[] { target, source, previous?.StagingRoot, legacyPreparedRoot }
                .Where(path => path is not null && Directory.Exists(path))
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var assetSource in assetSources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var preferExistingAssets = !relocateRuntime && string.Equals(assetSource, target, StringComparison.OrdinalIgnoreCase);
                MergeManagedAssetsForTransaction(assetSource, staging, preferExistingAssets, cancellationToken);
            }

            if (Directory.Exists(target))
                PreserveUnknownTargetFiles(target, staging, cancellationToken);
            if (previous is not null && Directory.Exists(previous.StagingRoot))
                PreserveUnknownTargetFiles(previous.StagingRoot, staging, cancellationToken);
            if (legacyPreparedRoot is not null && Directory.Exists(legacyPreparedRoot))
                PreserveUnknownTargetFiles(legacyPreparedRoot, staging, cancellationToken);

            if (relocateRuntime && source is not null)
                RelocateCudaInstallManifests(staging, source, target);

            if (!ValidateModuleDirectoryCore(staging, allowDevelopmentDirectory: false, out var stagedManifest, out var stagedError, verifyHashes: true))
                throw new InvalidOperationException($"Prepared SmartBP module failed verification: {stagedError}");

            state.ModuleVersion = stagedManifest?.ModuleVersion;
            state.RuntimeAbiVersion = stagedManifest?.RuntimeAbiVersion;
            state.Rid = stagedManifest?.Rid;
            state.ContentFingerprint = ComputeModuleContentFingerprint(staging, stagedManifest, cancellationToken);
            state.Phase = SmartBpModuleTransactionPhase.Prepared;
            cancellationToken.ThrowIfCancellationRequested();
            if (previous is not null)
            {
                state.SupersededStagingRoots.AddRange(previous.SupersededStagingRoots);
                if (!string.IsNullOrWhiteSpace(previous.StagingRoot) && Directory.Exists(previous.StagingRoot))
                    state.SupersededStagingRoots.Add(new SmartBpModuleStagingReference
                    {
                        OperationId = previous.OperationId,
                        TargetRoot = previous.TargetRoot,
                        StagingRoot = previous.StagingRoot
                    });
                if (!string.IsNullOrWhiteSpace(previous.BackupRoot) && Directory.Exists(previous.BackupRoot))
                    state.SupersededStagingRoots.Add(new SmartBpModuleStagingReference
                    {
                        OperationId = previous.OperationId,
                        TargetRoot = previous.TargetRoot,
                        StagingRoot = previous.BackupRoot,
                        IsBackup = true
                    });
            }
            if (legacyPreparedRoot is not null && Directory.Exists(legacyPreparedRoot))
                state.SupersededStagingRoots.Add(new SmartBpModuleStagingReference
                {
                    OperationId = "legacy",
                    TargetRoot = existingMovePending!.TargetRoot,
                    StagingRoot = legacyPreparedRoot
                });
            WriteModuleTransactionState(state);
            CleanupSupersededTransactionStaging(state);
            _logger.LogInformation(
                "SmartBP module candidate prepared. OperationId={OperationId}, Kind={Kind}, TargetRoot={TargetRoot}, StagingRoot={StagingRoot}, ModuleVersion={ModuleVersion}, RuntimeAbiVersion={RuntimeAbiVersion}, Rid={Rid}, ContentFingerprint={ContentFingerprint}",
                state.OperationId, state.Kind, state.TargetRoot, state.StagingRoot, state.ModuleVersion, state.RuntimeAbiVersion, state.Rid, state.ContentFingerprint);
            return state;
        }
        catch (Exception ex)
        {
            state.LastFailedStage = "Preparing";
            state.LastError = FormatExceptionForUser(ex);
            try
            {
                if (previous is null)
                {
                    WriteModuleTransactionState(state);
                    if (Directory.Exists(staging))
                        DeletePrivateStagingDirectory(staging, targetParent);
                    RemoveModuleTransactionState(state);
                }
                else if (Directory.Exists(staging))
                {
                    DeletePrivateStagingDirectory(staging, targetParent);
                }
            }
            catch (Exception cleanupException)
            {
                _logger.LogWarning(cleanupException, "Failed to clean incomplete SmartBP transaction staging directory. OperationId={OperationId}, StagingRoot={StagingRoot}", state.OperationId, staging);
            }
            throw;
        }
    }

    private void CommitTransactionalModuleRoot(SmartBpModuleTransactionState state)
    {
        ValidateTransactionPrivatePaths(state);
        try
        {
            if (Directory.Exists(state.TargetRoot) && !Directory.Exists(state.BackupRoot))
            {
                var ownership = InspectModuleDirectoryOwnership(state.TargetRoot, out var reason);
                if (ownership is not (ModuleDirectoryOwnership.Empty or ModuleDirectoryOwnership.Owned))
                    throw new InvalidOperationException($"SmartBP target ownership changed before commit: {reason}");
                EnsureTransactionalTargetFilesUnlocked(state.TargetRoot);
                Directory.Move(state.TargetRoot, state.BackupRoot);
                state.Phase = SmartBpModuleTransactionPhase.BackupMoved;
                WriteModuleTransactionState(state);
            }

            if (!Directory.Exists(state.TargetRoot))
            {
                if (!Directory.Exists(state.StagingRoot))
                    throw new DirectoryNotFoundException($"SmartBP transaction staging directory is missing: {state.StagingRoot}");
                Directory.Move(state.StagingRoot, state.TargetRoot);
            }

            if (!ValidateTransactionCandidateIdentity(state, state.TargetRoot, out var error))
                throw new InvalidDataException($"Committed SmartBP candidate does not match the transaction identity: {error}");

            state.Phase = SmartBpModuleTransactionPhase.CandidateCommitted;
            state.LastFailedStage = null;
            state.LastError = null;
            WriteModuleTransactionState(state);
            _logger.LogInformation("Committed SmartBP module candidate. OperationId={OperationId}, TargetRoot={TargetRoot}, BackupRoot={BackupRoot}", state.OperationId, state.TargetRoot, state.BackupRoot);
        }
        catch (Exception ex)
        {
            state.LastFailedStage ??= state.Phase.ToString();
            state.LastError = FormatExceptionForUser(ex);
            try
            {
                if (!Directory.Exists(state.TargetRoot) && Directory.Exists(state.BackupRoot))
                {
                    Directory.Move(state.BackupRoot, state.TargetRoot);
                    state.Phase = SmartBpModuleTransactionPhase.Prepared;
                }
                WriteModuleTransactionState(state);
            }
            catch (Exception rollbackException)
            {
                _logger.LogCritical(rollbackException, "SmartBP transaction could not restore its backup after commit failed. OperationId={OperationId}, TargetRoot={TargetRoot}, BackupRoot={BackupRoot}", state.OperationId, state.TargetRoot, state.BackupRoot);
            }
            throw;
        }
    }

    private bool TryRecoverModuleTransaction()
    {
        var transaction = ReadModuleTransactionState(out var readError);
        if (readError is not null)
        {
            LastFailureMessage = $"SmartBP transaction recovery record is unreadable and was preserved: {FormatExceptionForUser(readError)}";
            IsModuleRepairRequired = true;
            _logger.LogError(readError, "SmartBP transaction recovery record is unreadable; no transaction paths were changed.");
            return false;
        }
        if (transaction is null)
            return true;

        try
        {
            ValidateTransactionPrivatePaths(transaction);
            if (transaction.Phase == SmartBpModuleTransactionPhase.Activated)
            {
                FinalizeTransactionState(transaction);
                MarkMovePendingTransactionCommitted(transaction);
                CleanupCompletedTransaction(transaction);
                return true;
            }

            if (transaction.Phase == SmartBpModuleTransactionPhase.CleanupPending)
            {
                CleanupCompletedTransaction(transaction);
                return true;
            }

            if (transaction.Phase is SmartBpModuleTransactionPhase.CleanupRetained or SmartBpModuleTransactionPhase.RolledBack)
                return true;

            if (transaction.Phase == SmartBpModuleTransactionPhase.Preparing)
            {
                if (Directory.Exists(transaction.StagingRoot))
                    DeletePrivateStagingDirectory(transaction.StagingRoot, Path.GetDirectoryName(transaction.TargetRoot)!);
                if (!Directory.Exists(transaction.TargetRoot) && Directory.Exists(transaction.BackupRoot))
                    Directory.Move(transaction.BackupRoot, transaction.TargetRoot);
                ClearPendingModuleRootIfMatches(transaction.TargetRoot);
                RemoveModuleTransactionState(transaction);
                return Directory.Exists(transaction.TargetRoot) || string.IsNullOrWhiteSpace(transaction.SourceRoot);
            }

            if (transaction.Phase == SmartBpModuleTransactionPhase.CandidateCommitted && transaction.ActivationAttemptCount > 0)
                return TryRollbackFailedActivation(transaction);

            if (transaction.Phase == SmartBpModuleTransactionPhase.RollbackPending)
                return false;

            if (transaction.Phase == SmartBpModuleTransactionPhase.BackupMoved)
            {
                if (Directory.Exists(transaction.TargetRoot) && ValidateTransactionCandidateIdentity(transaction, transaction.TargetRoot, out _))
                {
                    transaction.Phase = SmartBpModuleTransactionPhase.CandidateCommitted;
                    WriteModuleTransactionState(transaction);
                }
                else if (Directory.Exists(transaction.StagingRoot))
                {
                    if (!Directory.Exists(transaction.TargetRoot))
                        Directory.Move(transaction.StagingRoot, transaction.TargetRoot);
                    if (!ValidateTransactionCandidateIdentity(transaction, transaction.TargetRoot, out var error))
                        throw new InvalidDataException($"Recovered SmartBP candidate failed identity validation: {error}");
                    transaction.Phase = SmartBpModuleTransactionPhase.CandidateCommitted;
                    WriteModuleTransactionState(transaction);
                }
                else if (Directory.Exists(transaction.BackupRoot) && !Directory.Exists(transaction.TargetRoot))
                {
                    Directory.Move(transaction.BackupRoot, transaction.TargetRoot);
                    RemoveModuleTransactionState(transaction);
                    return true;
                }
            }

            if (transaction.Phase is SmartBpModuleTransactionPhase.Prepared or SmartBpModuleTransactionPhase.AwaitingRestart)
            {
                var candidateError = "Prepared candidate is missing.";
                if (Directory.Exists(transaction.StagingRoot) &&
                    !ValidateTransactionCandidateIdentity(transaction, transaction.StagingRoot, out candidateError))
                {
                    transaction.LastFailedStage = "Prepared";
                    transaction.LastError = candidateError;
                    if (Directory.Exists(transaction.BackupRoot) && !Directory.Exists(transaction.TargetRoot))
                        Directory.Move(transaction.BackupRoot, transaction.TargetRoot);
                    if (!Directory.Exists(transaction.BackupRoot))
                        RemoveModuleTransactionState(transaction);
                    ClearPendingModuleRootIfMatches(transaction.TargetRoot);
                    return Directory.Exists(transaction.TargetRoot) || string.IsNullOrWhiteSpace(transaction.SourceRoot);
                }

                if (!Directory.Exists(transaction.StagingRoot))
                {
                    transaction.LastFailedStage = "Prepared";
                    transaction.LastError = candidateError;
                    if (Directory.Exists(transaction.BackupRoot) && !Directory.Exists(transaction.TargetRoot))
                        Directory.Move(transaction.BackupRoot, transaction.TargetRoot);
                    if (!Directory.Exists(transaction.BackupRoot))
                        RemoveModuleTransactionState(transaction);
                    ClearPendingModuleRootIfMatches(transaction.TargetRoot);
                    return Directory.Exists(transaction.TargetRoot) || string.IsNullOrWhiteSpace(transaction.SourceRoot);
                }

                SynchronizeLatestManagedAssets(transaction);
                CommitTransactionalModuleRoot(transaction);
            }

            if (transaction.Phase == SmartBpModuleTransactionPhase.CandidateCommitted)
                MarkMovePendingTransactionCommitted(transaction);
            return true;
        }
        catch (Exception ex)
        {
            transaction.LastFailedStage ??= transaction.Phase.ToString();
            transaction.LastError = FormatExceptionForUser(ex);
            try { WriteModuleTransactionState(transaction); }
            catch (Exception writeException) { _logger.LogError(writeException, "Failed to persist SmartBP transaction recovery failure. OperationId={OperationId}", transaction.OperationId); }
            LastFailureMessage = transaction.LastError;
            if (IsModuleFileLockException(ex))
                IsRestartRequiredForPendingModuleImport = true;
            _logger.LogError(ex, "SmartBP transaction recovery failed. OperationId={OperationId}, Phase={Phase}, TargetRoot={TargetRoot}", transaction.OperationId, transaction.Phase, transaction.TargetRoot);
            return false;
        }
    }

    private void BeginModuleTransactionActivation(string moduleRoot)
    {
        var transaction = ReadModuleTransactionState(out var error);
        if (error is not null || transaction is null || transaction.Phase != SmartBpModuleTransactionPhase.CandidateCommitted ||
            !string.Equals(NormalizePath(transaction.TargetRoot), NormalizePath(moduleRoot), StringComparison.OrdinalIgnoreCase))
            return;
        transaction.ActivationAttemptCount++;
        WriteModuleTransactionState(transaction);
    }

    private void MarkModuleTransactionActivated(string moduleRoot)
    {
        var transaction = ReadModuleTransactionState(out var error);
        if (error is not null || transaction is null || transaction.Phase != SmartBpModuleTransactionPhase.CandidateCommitted ||
            !string.Equals(NormalizePath(transaction.TargetRoot), NormalizePath(moduleRoot), StringComparison.OrdinalIgnoreCase))
            return;
        if (!ValidateTransactionCandidateIdentity(transaction, moduleRoot, out var identityError))
        {
            _logger.LogWarning("Loaded SmartBP directory does not match the pending transaction candidate; the transaction remains recoverable. OperationId={OperationId}, Error={Error}", transaction.OperationId, identityError);
            return;
        }
        transaction.Phase = SmartBpModuleTransactionPhase.Activated;
        transaction.ActivatedAt = DateTimeOffset.UtcNow;
        transaction.LastFailedStage = null;
        transaction.LastError = null;
        WriteModuleTransactionState(transaction);
    }

    private void FinalizeTransactionState(SmartBpModuleTransactionState transaction)
    {
        var state = ReadState() ?? new SmartBpModuleState();
        state.SchemaVersion = 2;
        state.ModuleRoot = transaction.TargetRoot;
        state.PreferredModuleRoot = string.IsNullOrWhiteSpace(state.PreferredModuleRoot) ? transaction.TargetRoot : state.PreferredModuleRoot;
        state.PendingModuleRoot = null;
        state.ModuleVersion = transaction.ModuleVersion;
        state.RuntimeAbiVersion = transaction.RuntimeAbiVersion;
        state.Rid = transaction.Rid;
        state.InstallKind = transaction.Kind.ToString();
        state.LastLoadedSuccessfully = true;
        state.LastLoadedAt = transaction.ActivatedAt;
        state.LastKnownGoodInstallation = new SmartBpLastKnownGoodInstallation
        {
            ModuleRoot = transaction.TargetRoot,
            ModuleVersion = transaction.ModuleVersion,
            RuntimeAbiVersion = transaction.RuntimeAbiVersion,
            Rid = transaction.Rid,
            ContentFingerprint = transaction.ContentFingerprint,
            OwnedFiles = ReadPublishedModuleFileList(transaction.TargetRoot),
            ActivatedAt = transaction.ActivatedAt ?? DateTimeOffset.UtcNow
        };
        WriteState(state);
    }

    private bool TryRollbackFailedActivation(SmartBpModuleTransactionState transaction)
    {
        ValidateTransactionPrivatePaths(transaction);
        SmartBpModuleManifest? backupManifest = null;
        string? backupError = "backup is missing";
        if (Directory.Exists(transaction.BackupRoot))
        {
            if (!ValidateModuleDirectoryCore(transaction.BackupRoot, allowDevelopmentDirectory: false, out backupManifest, out var validationError, verifyHashes: true))
                backupError = validationError;
            else
            {
            if (Directory.Exists(transaction.TargetRoot))
            {
                var failedRoot = transaction.TargetRoot + $".failed-{transaction.OperationId}";
                if (!Directory.Exists(failedRoot))
                    Directory.Move(transaction.TargetRoot, failedRoot);
            }
            Directory.Move(transaction.BackupRoot, transaction.TargetRoot);
            var state = ReadState() ?? new SmartBpModuleState();
            state.SchemaVersion = 2;
            state.ModuleRoot = transaction.TargetRoot;
            state.PendingModuleRoot = null;
            state.ModuleVersion = backupManifest?.ModuleVersion;
            state.RuntimeAbiVersion = backupManifest?.RuntimeAbiVersion;
            state.Rid = backupManifest?.Rid;
            state.LastLoadedSuccessfully = false;
            state.InstallKind = "TransactionRollbackPending";
            state.LastKnownGoodInstallation = new SmartBpLastKnownGoodInstallation
            {
                ModuleRoot = transaction.TargetRoot,
                ModuleVersion = backupManifest?.ModuleVersion,
                RuntimeAbiVersion = backupManifest?.RuntimeAbiVersion,
                Rid = backupManifest?.Rid,
                ContentFingerprint = ComputeModuleContentFingerprint(transaction.TargetRoot, backupManifest),
                OwnedFiles = GetPublishedModuleFileList(backupManifest),
                ActivatedAt = DateTimeOffset.UtcNow
            };
            WriteState(state);
            LastFailureMessage = "The new SmartBP module failed its first activation attempt. The compatible last known good installation was restored.";
            ClearTransactionMovePending(transaction);
            RemoveModuleTransactionState(transaction);
            _logger.LogWarning("Rolled back failed SmartBP activation to compatible backup. OperationId={OperationId}, BackupManifestVersion={ModuleVersion}", transaction.OperationId, backupManifest?.ModuleVersion);
            return true;
            }
        }

        transaction.Phase = SmartBpModuleTransactionPhase.RollbackPending;
        transaction.LastFailedStage = "Activation";
        transaction.LastError = $"New SmartBP module activation failed. No compatible backup could be restored: {backupError ?? "backup is missing"}";
        var sourceRoot = transaction.SourceRoot;
        SmartBpModuleManifest? sourceManifest = null;
        var sourceError = "source is missing";
        if (!string.IsNullOrWhiteSpace(sourceRoot) &&
            !string.Equals(NormalizePath(sourceRoot), NormalizePath(transaction.TargetRoot), StringComparison.OrdinalIgnoreCase) &&
            ValidateModuleDirectoryCore(sourceRoot, allowDevelopmentDirectory: false, out sourceManifest, out sourceError, verifyHashes: true))
        {
            var state = ReadState() ?? new SmartBpModuleState();
            state.SchemaVersion = 2;
            state.ModuleRoot = NormalizePath(sourceRoot);
            state.PendingModuleRoot = null;
            state.ModuleVersion = sourceManifest?.ModuleVersion;
            state.RuntimeAbiVersion = sourceManifest?.RuntimeAbiVersion;
            state.Rid = sourceManifest?.Rid;
            state.LastLoadedSuccessfully = false;
            state.InstallKind = "TransactionRollbackPending";
            state.LastKnownGoodInstallation = new SmartBpLastKnownGoodInstallation
            {
                ModuleRoot = state.ModuleRoot,
                ModuleVersion = sourceManifest?.ModuleVersion,
                RuntimeAbiVersion = sourceManifest?.RuntimeAbiVersion,
                Rid = sourceManifest?.Rid,
                ContentFingerprint = ComputeModuleContentFingerprint(state.ModuleRoot, sourceManifest),
                OwnedFiles = GetPublishedModuleFileList(sourceManifest),
                ActivatedAt = DateTimeOffset.UtcNow
            };
            WriteState(state);
            transaction.Phase = SmartBpModuleTransactionPhase.RolledBack;
            transaction.LastError = "New SmartBP module activation failed; the compatible source directory was restored as the active path.";
            WriteModuleTransactionState(transaction);
            ClearTransactionMovePending(transaction);
            LastFailureMessage = transaction.LastError;
            _logger.LogWarning("Rolled back failed SmartBP migration to compatible source. OperationId={OperationId}, SourceRoot={SourceRoot}", transaction.OperationId, state.ModuleRoot);
            return true;
        }
        else if (!string.IsNullOrWhiteSpace(sourceRoot))
        {
            transaction.LastError += $" SourceRoot was not recoverable: {sourceError ?? "source is missing"}.";
        }

        WriteModuleTransactionState(transaction);
        IsModuleRepairRequired = true;
        LastFailureMessage = transaction.LastError;
        return false;
    }

    private void MarkMovePendingTransactionCommitted(SmartBpModuleTransactionState transaction)
    {
        var pending = ReadMovePendingState();
        if (pending is null || !string.Equals(pending.TransactionOperationId, transaction.OperationId, StringComparison.Ordinal))
            return;
        pending.PreparedRoot = null;
        pending.LastCleanupError = null;
        TryRecordPendingFailure(pending, "transaction candidate committed");
    }

    private void ClearTransactionMovePending(SmartBpModuleTransactionState transaction)
    {
        var pending = ReadMovePendingState();
        if (pending is null || !string.Equals(pending.TransactionOperationId, transaction.OperationId, StringComparison.Ordinal))
            return;
        try
        {
            ClearPendingModuleRootIfMatches(transaction.TargetRoot);
            if (File.Exists(MovePendingFilePath))
                File.Delete(MovePendingFilePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clear rolled-back SmartBP pending path. OperationId={OperationId}", transaction.OperationId);
        }
    }

    private void ClearPendingModuleRootIfMatches(string targetRoot)
    {
        var state = ReadState();
        if (state is null || !string.Equals(state.PendingModuleRoot, targetRoot, StringComparison.OrdinalIgnoreCase))
            return;
        state.PendingModuleRoot = null;
        WriteState(state);
    }

    private bool ValidateTransactionCandidateIdentity(SmartBpModuleTransactionState transaction, string candidateRoot, out string error)
    {
        if (!ValidateModuleDirectoryCore(candidateRoot, allowDevelopmentDirectory: false, out var manifest, out error, verifyHashes: true))
            return false;
        if (!string.Equals(manifest?.ModuleVersion, transaction.ModuleVersion, StringComparison.Ordinal) ||
            manifest?.RuntimeAbiVersion != transaction.RuntimeAbiVersion ||
            !string.Equals(manifest?.Rid, transaction.Rid, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(ComputeModuleContentFingerprint(candidateRoot, manifest), transaction.ContentFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            error = "Candidate module version, ABI, RID, or content fingerprint differs from the transaction record.";
            return false;
        }
        error = string.Empty;
        return true;
    }

    private void ValidateTransactionPrivatePaths(SmartBpModuleTransactionState transaction)
    {
        var target = NormalizePath(transaction.TargetRoot);
        var parent = Path.GetDirectoryName(target)!;
        if (!IsTransactionSiblingPath(transaction.StagingRoot, parent, $".{Path.GetFileName(target)}.install-{transaction.OperationId}") ||
            !IsTransactionSiblingPath(transaction.BackupRoot, parent, $".{Path.GetFileName(target)}.backup-{transaction.OperationId}") ||
            HasReparsePointInPath(transaction.StagingRoot) || HasReparsePointInPath(transaction.BackupRoot))
            throw new InvalidDataException("SmartBP transaction contains unsafe or unexpected private paths.");
    }

    private static bool IsTransactionSiblingPath(string path, string parent, string expectedName)
    {
        try
        {
            var normalized = NormalizePath(path);
            return string.Equals(Path.GetDirectoryName(normalized), NormalizePath(parent), StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(Path.GetFileName(normalized), expectedName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private SmartBpModuleTransactionState? ReadModuleTransactionState(out Exception? error)
    {
        error = null;
        try
        {
            if (!File.Exists(TransactionFilePath))
                return null;
            using var stream = new FileStream(TransactionFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var state = JsonSerializer.Deserialize<SmartBpModuleTransactionState>(stream, JsonOptions);
            if (state is null || state.ProtocolVersion != 1 || string.IsNullOrWhiteSpace(state.OperationId) || string.IsNullOrWhiteSpace(state.TargetRoot))
                throw new InvalidDataException("SmartBP transaction file is empty or uses an unsupported protocol.");
            return state;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            error = ex;
            return null;
        }
    }

    private void WriteModuleTransactionState(SmartBpModuleTransactionState state)
    {
        Directory.CreateDirectory(AppConstants.AppDataPath);
        WriteJsonAtomically(TransactionFilePath, state);
        _logger.LogDebug("SmartBP module transaction state written. OperationId={OperationId}, Kind={Kind}, Phase={Phase}, SourceRoot={SourceRoot}, TargetRoot={TargetRoot}, StagingRoot={StagingRoot}, BackupRoot={BackupRoot}",
            state.OperationId, state.Kind, state.Phase, state.SourceRoot, state.TargetRoot, state.StagingRoot, state.BackupRoot);
    }

    private void RemoveModuleTransactionState(SmartBpModuleTransactionState transaction)
    {
        var current = ReadModuleTransactionState(out var error);
        if (error is not null || current is null || !string.Equals(current.OperationId, transaction.OperationId, StringComparison.Ordinal))
            return;
        File.Delete(TransactionFilePath);
    }

    private void CleanupCompletedTransaction(SmartBpModuleTransactionState transaction)
    {
        if (!string.IsNullOrWhiteSpace(transaction.BackupRoot) && Directory.Exists(transaction.BackupRoot))
        {
            if (TryDeleteOwnedModuleDirectory(transaction.BackupRoot, "completed transaction backup cleanup"))
                transaction.CleanupResult = "BackupDeleted";
            else
                transaction.CleanupResult = "BackupRetainedWithUnownedFiles";
        }
        else
        {
            transaction.CleanupResult = "NoBackup";
        }
        CleanupSupersededTransactionStaging(transaction);
        if (transaction.SupersededStagingRoots.Count > 0 || transaction.CleanupResult == "BackupRetainedWithUnownedFiles")
        {
            transaction.CleanupAttemptCount++;
            transaction.Phase = transaction.CleanupResult == "BackupRetainedWithUnownedFiles" || transaction.CleanupAttemptCount >= 3
                ? SmartBpModuleTransactionPhase.CleanupRetained
                : SmartBpModuleTransactionPhase.CleanupPending;
            try { WriteModuleTransactionState(transaction); }
            catch (Exception ex) { _logger.LogError(ex, "SmartBP module activated, but cleanup state could not be persisted. OperationId={OperationId}", transaction.OperationId); }
        }
        else
        {
            RemoveModuleTransactionState(transaction);
        }
    }

    private void CleanupSupersededTransactionStaging(SmartBpModuleTransactionState transaction)
    {
        for (var i = transaction.SupersededStagingRoots.Count - 1; i >= 0; i--)
        {
            var reference = transaction.SupersededStagingRoots[i];
            var path = reference.StagingRoot;
            try
            {
                var full = NormalizePath(path);
                if (!Directory.Exists(full))
                {
                    transaction.SupersededStagingRoots.RemoveAt(i);
                    continue;
                }
                var expectedParent = Path.GetDirectoryName(reference.TargetRoot)!;
                var suffix = reference.IsBackup ? "backup" : "install";
                var expectedName = $".{Path.GetFileName(reference.TargetRoot)}.{suffix}-{reference.OperationId}";
                var generatedTransactionPath = reference.OperationId != "legacy" && IsTransactionSiblingPath(full, expectedParent, expectedName);
                var legacyManagedPath = reference.OperationId == "legacy" && IsManagedPendingArchivePath(full);
                if ((!generatedTransactionPath && !legacyManagedPath) || HasReparsePointInPath(full) || ContainsReparsePoint(full))
                    throw new IOException("Refused to remove a superseded SmartBP staging path that failed private directory checks.");
                if (reference.IsBackup && !TryDeleteOwnedModuleDirectory(full, "superseded transaction backup cleanup"))
                {
                    transaction.CleanupResult = "BackupRetainedWithUnownedFiles";
                    continue;
                }
                if (reference.IsBackup)
                {
                    transaction.SupersededStagingRoots.RemoveAt(i);
                    continue;
                }
                Directory.Delete(full, recursive: true);
                transaction.SupersededStagingRoots.RemoveAt(i);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Retaining superseded SmartBP transaction staging directory. OperationId={OperationId}, StagingRoot={StagingRoot}", transaction.OperationId, path);
            }
        }
    }

    private static void EnsureTargetVolumeHasSpace(string candidateRoot, string targetParent, string? existingRoot, CancellationToken cancellationToken = default)
    {
        long required = GetDirectorySize(candidateRoot, cancellationToken);
        if (!string.IsNullOrWhiteSpace(existingRoot) && Directory.Exists(existingRoot))
        {
            foreach (var assetRoot in ManagedAssetRootNames)
            {
                var asset = Path.Combine(existingRoot, assetRoot);
                if (Directory.Exists(asset))
                    required = checked(required + GetDirectorySize(asset, cancellationToken));
            }
        }
        var root = Path.GetPathRoot(targetParent);
        if (string.IsNullOrWhiteSpace(root))
            throw new IOException($"Unable to identify the target volume for SmartBP installation: {targetParent}");
        try
        {
            var available = new DriveInfo(root).AvailableFreeSpace;
            if (available < required)
                throw new IOException($"Insufficient free space on target volume {root}. Required about {required} bytes; available {available} bytes.");
        }
        catch (ArgumentException ex)
        {
            throw new IOException($"Unable to inspect available space on target volume {root}.", ex);
        }
    }

    private static long GetDirectorySize(string root, CancellationToken cancellationToken = default)
    {
        long size = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            size = checked(size + new FileInfo(file).Length);
        }
        return size;
    }

    private static void MergeManagedAssetsForTransaction(
        string sourceRoot,
        string stagingRoot,
        bool preferExistingOnCollision,
        CancellationToken cancellationToken = default)
    {
        foreach (var assetRoot in ManagedAssetRootNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = Path.Combine(sourceRoot, assetRoot);
            if (!Directory.Exists(source))
                continue;
            var destination = Path.Combine(stagingRoot, assetRoot);
            if (!Directory.Exists(destination))
            {
                CopyDirectory(source, destination, overwrite: false, cancellationToken: cancellationToken);
                continue;
            }

            if (string.Equals(assetRoot, "OCRModels", StringComparison.OrdinalIgnoreCase))
            {
                MergeOcrModelDirectories(source, destination, preferExistingOnCollision, cancellationToken);
                SynchronizeOcrTopLevelFiles(source, destination, Guid.NewGuid().ToString("N"), cancellationToken);
            }
            else
            {
                CopyDirectory(source, destination, overwrite: preferExistingOnCollision, cancellationToken: cancellationToken);
            }
        }
    }

    private void SynchronizeLatestManagedAssets(SmartBpModuleTransactionState transaction)
    {
        if (string.IsNullOrWhiteSpace(transaction.SourceRoot) || !Directory.Exists(transaction.SourceRoot) ||
            !Directory.Exists(transaction.StagingRoot))
        {
            _logger.LogDebug("Skipping final SmartBP asset synchronization because the source is unavailable. OperationId={OperationId}, SourceRoot={SourceRoot}", transaction.OperationId, transaction.SourceRoot);
            return;
        }
        if (InspectModuleDirectoryOwnership(transaction.SourceRoot, out var ownershipReason) != ModuleDirectoryOwnership.Owned)
        {
            _logger.LogDebug("Skipping final SmartBP asset synchronization because the source is not owned. OperationId={OperationId}, SourceRoot={SourceRoot}, Reason={Reason}", transaction.OperationId, transaction.SourceRoot, ownershipReason);
            return;
        }

        foreach (var assetRoot in ManagedAssetRootNames)
        {
            var source = Path.Combine(transaction.SourceRoot, assetRoot);
            var destination = Path.Combine(transaction.StagingRoot, assetRoot);
            if (!Directory.Exists(source))
                continue;
            if (string.Equals(assetRoot, "OCRModels", StringComparison.OrdinalIgnoreCase))
            {
                SynchronizeOcrModelAssets(source, destination);
                continue;
            }
            SynchronizeNewerAssetFiles(source, destination, transaction.OperationId);
        }

        if (transaction.Kind == SmartBpModuleTransactionKind.PathMigration ||
            !string.IsNullOrWhiteSpace(transaction.SourceRoot))
            RelocateCudaInstallManifests(transaction.StagingRoot, transaction.SourceRoot, transaction.TargetRoot);
    }

    private static void SynchronizeOcrModelAssets(string sourceRoot, string destinationRoot)
    {
        Directory.CreateDirectory(destinationRoot);
        foreach (var modelDirectory in Directory.EnumerateDirectories(sourceRoot))
        {
            var destination = Path.Combine(destinationRoot, Path.GetFileName(modelDirectory));
            var modelDirectoryName = Path.GetFileName(modelDirectory);
            if (string.Equals(modelDirectoryName, "RapidOCR", StringComparison.OrdinalIgnoreCase))
            {
                MergeRapidOcrDirectories(modelDirectory, destination, preferSource: true);
                continue;
            }
            if (string.Equals(modelDirectoryName, "Tesseract", StringComparison.OrdinalIgnoreCase))
            {
                MergeTesseractDirectories(modelDirectory, destination, preferSource: true);
                continue;
            }
            if (!Directory.Exists(destination))
            {
                CopyDirectory(modelDirectory, destination, overwrite: false);
                continue;
            }
            var sourceComplete = IsProviderManagedModelDirectoryComplete(modelDirectory);
            var destinationComplete = IsProviderManagedModelDirectoryComplete(destination);
            // SourceRoot is the still-active user directory during restart synchronization.
            // Select the same provider's whole model directory when completeness is tied.
            if ((sourceComplete && !destinationComplete) || sourceComplete == destinationComplete)
            {
                DeleteFileSystemEntry(destination);
                CopyDirectory(modelDirectory, destination, overwrite: false);
            }
        }
        SynchronizeOcrTopLevelFiles(sourceRoot, destinationRoot, Guid.NewGuid().ToString("N"));
    }

    private static void SynchronizeOcrTopLevelFiles(
        string sourceRoot,
        string destinationRoot,
        string operationId,
        CancellationToken cancellationToken = default)
    {
        foreach (var sourceFile in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((File.GetAttributes(sourceFile) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"SmartBP managed asset contains a reparse point: {sourceFile}");
            var destinationFile = Path.Combine(destinationRoot, Path.GetFileName(sourceFile));
            if (File.Exists(destinationFile) && File.GetLastWriteTimeUtc(sourceFile) <= File.GetLastWriteTimeUtc(destinationFile))
                continue;
            var temporary = destinationFile + $".{operationId}.sync";
            try
            {
                File.Copy(sourceFile, temporary, overwrite: true);
                File.Move(temporary, destinationFile, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    private static void SynchronizeNewerAssetFiles(string sourceRoot, string destinationRoot, string operationId)
    {
        foreach (var sourceFile in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            if ((File.GetAttributes(sourceFile) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"SmartBP managed asset contains a reparse point: {sourceFile}");
            var relative = Path.GetRelativePath(sourceRoot, sourceFile);
            var destinationFile = Path.Combine(destinationRoot, relative);
            if (File.Exists(destinationFile) && File.GetLastWriteTimeUtc(sourceFile) <= File.GetLastWriteTimeUtc(destinationFile))
                continue;
            Directory.CreateDirectory(Path.GetDirectoryName(destinationFile)!);
            var temporary = destinationFile + $".{operationId}.sync";
            try
            {
                File.Copy(sourceFile, temporary, overwrite: true);
                File.Move(temporary, destinationFile, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    private static void MergeOcrModelDirectories(
        string sourceRoot,
        string destinationRoot,
        bool preferExistingOnCollision,
        CancellationToken cancellationToken = default)
    {
        foreach (var source in Directory.EnumerateDirectories(sourceRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destination = Path.Combine(destinationRoot, Path.GetFileName(source));
            var modelDirectoryName = Path.GetFileName(source);
            if (string.Equals(modelDirectoryName, "RapidOCR", StringComparison.OrdinalIgnoreCase))
            {
                MergeRapidOcrDirectories(source, destination, preferExistingOnCollision, cancellationToken);
                continue;
            }
            if (string.Equals(modelDirectoryName, "Tesseract", StringComparison.OrdinalIgnoreCase))
            {
                MergeTesseractDirectories(source, destination, preferExistingOnCollision, cancellationToken);
                continue;
            }
            if (!Directory.Exists(destination))
            {
                CopyDirectory(source, destination, overwrite: false, cancellationToken: cancellationToken);
                continue;
            }
            var sourceComplete = IsProviderManagedModelDirectoryComplete(source);
            var destinationComplete = IsProviderManagedModelDirectoryComplete(destination);
            var useSourceDirectory = sourceComplete &&
                                     (!destinationComplete || !preferExistingOnCollision);
            if (useSourceDirectory)
            {
                DeleteFileSystemEntry(destination);
                CopyDirectory(source, destination, overwrite: false, cancellationToken: cancellationToken);
            }
        }
    }

    private static bool IsProviderManagedModelDirectoryComplete(string directory)
    {
        var directoryName = Path.GetFileName(directory);
        if (KnownOcrModelKeys.Contains(directoryName, StringComparer.OrdinalIgnoreCase))
            return IsLegacyModelReady(directory);

        try
        {
            if (!Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 || ContainsReparsePoint(directory))
                return false;
            return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Any(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 && new FileInfo(path).Length > 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void MergeRapidOcrDirectories(
        string sourceRoot,
        string destinationRoot,
        bool preferSource,
        CancellationToken cancellationToken = default)
    {
        CopyDirectory(sourceRoot, destinationRoot, overwrite: preferSource,
            skipRelativePath: relativePath => string.Equals(relativePath, "Models", StringComparison.OrdinalIgnoreCase) ||
                                              relativePath.StartsWith("Models/", StringComparison.OrdinalIgnoreCase),
            cancellationToken: cancellationToken);

        var sourceModelsRoot = Path.Combine(sourceRoot, "Models");
        if (!Directory.Exists(sourceModelsRoot)) return;
        var destinationModelsRoot = Path.Combine(destinationRoot, "Models");
        Directory.CreateDirectory(destinationModelsRoot);
        foreach (var sourceProfile in Directory.EnumerateDirectories(sourceModelsRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destinationProfile = Path.Combine(destinationModelsRoot, Path.GetFileName(sourceProfile));
            if (Path.GetFileName(sourceProfile).StartsWith(".", StringComparison.Ordinal))
            {
                if (!Directory.Exists(destinationProfile) || preferSource)
                {
                    if (Directory.Exists(destinationProfile)) DeleteFileSystemEntry(destinationProfile);
                    CopyDirectory(sourceProfile, destinationProfile, overwrite: false, cancellationToken: cancellationToken);
                }
                continue;
            }
            if (!Directory.Exists(destinationProfile))
            {
                CopyDirectory(sourceProfile, destinationProfile, overwrite: false, cancellationToken: cancellationToken);
                continue;
            }

            var sourceComplete = IsRapidOcrProfileDirectoryComplete(sourceProfile);
            var destinationComplete = IsRapidOcrProfileDirectoryComplete(destinationProfile);
            if ((sourceComplete && !destinationComplete) || (sourceComplete == destinationComplete && preferSource))
            {
                DeleteFileSystemEntry(destinationProfile);
                CopyDirectory(sourceProfile, destinationProfile, overwrite: false, cancellationToken: cancellationToken);
            }
        }
    }

    private static bool IsRapidOcrProfileDirectoryComplete(string profileDirectory)
    {
        try
        {
            if (!Directory.Exists(profileDirectory) ||
                (File.GetAttributes(profileDirectory) & FileAttributes.ReparsePoint) != 0 ||
                ContainsReparsePoint(profileDirectory))
                return false;

            var manifestPath = Path.Combine(profileDirectory, ".smartbp-install.json");
            if (File.Exists(manifestPath))
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
                var root = document.RootElement;
                if (!TryGetJsonProperty(root, "ProfileId", out var profileId) ||
                    !string.Equals(profileId.GetString(), Path.GetFileName(profileDirectory), StringComparison.Ordinal) ||
                    !TryGetJsonProperty(root, "Files", out var files) || files.ValueKind != JsonValueKind.Array)
                    return false;

                var fileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var onnxCount = 0;
                var dictionaryCount = 0;
                foreach (var file in files.EnumerateArray())
                {
                    if (!TryGetJsonProperty(file, "FileName", out var nameElement) ||
                        !TryGetJsonProperty(file, "Length", out var lengthElement) ||
                        !TryGetJsonProperty(file, "Sha256", out var hashElement))
                        return false;
                    var fileName = nameElement.GetString();
                    var expectedHash = hashElement.GetString();
                    if (!IsSafeModelFileName(fileName) || !lengthElement.TryGetInt64(out var expectedLength) || expectedLength <= 0 ||
                        expectedHash is not { Length: 64 } || !expectedHash.All(Uri.IsHexDigit) || !fileNames.Add(fileName))
                        return false;

                    var path = Path.Combine(profileDirectory, fileName);
                    if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                        return false;
                    using var stream = File.OpenRead(path);
                    if (stream.Length != expectedLength ||
                        !string.Equals(Convert.ToHexString(SHA256.HashData(stream)), expectedHash, StringComparison.OrdinalIgnoreCase))
                        return false;
                    if (Path.GetExtension(fileName).Equals(".onnx", StringComparison.OrdinalIgnoreCase)) onnxCount++;
                    if (Path.GetExtension(fileName).Equals(".txt", StringComparison.OrdinalIgnoreCase)) dictionaryCount++;
                }
                return fileNames.Count >= 4 && onnxCount >= 3 && dictionaryCount >= 1;
            }

            var onnxFiles = Directory.EnumerateFiles(profileDirectory, "*.onnx", SearchOption.TopDirectoryOnly).ToArray();
            var dictionaryFiles = Directory.EnumerateFiles(profileDirectory, "*.txt", SearchOption.TopDirectoryOnly).ToArray();
            return onnxFiles.Length >= 3 && dictionaryFiles.Length > 0 &&
                   onnxFiles.Concat(dictionaryFiles).All(path =>
                       (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 && new FileInfo(path).Length > 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsSafeModelFileName(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName) && string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal) &&
        fileName is not "." and not "..";

    private static bool TryGetJsonProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static void MergeTesseractDirectories(
        string sourceRoot,
        string destinationRoot,
        bool preferSource,
        CancellationToken cancellationToken = default)
    {
        CopyDirectory(sourceRoot, destinationRoot, overwrite: preferSource,
            skipRelativePath: IsTesseractLanguageDataPath,
            cancellationToken: cancellationToken);

        var sourceDataRoot = Path.Combine(sourceRoot, "tessdata");
        if (!Directory.Exists(sourceDataRoot)) return;
        if (ContainsReparsePoint(sourceDataRoot))
            throw new IOException($"Tesseract language data contains a reparse point: {sourceDataRoot}");
        var destinationDataRoot = Path.Combine(destinationRoot, "tessdata");
        foreach (var sourceFile in Directory.EnumerateFiles(sourceDataRoot, "*.traineddata", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsTesseractLanguageFileUsable(sourceFile)) continue;
            var destinationFile = Path.Combine(destinationDataRoot, Path.GetFileName(sourceFile));
            if (IsTesseractLanguageFileUsable(destinationFile) && !preferSource) continue;
            CopyFileAtomically(sourceFile, destinationFile);
        }
    }

    private static bool IsTesseractLanguageDataPath(string relativePath) =>
        relativePath.StartsWith("tessdata/", StringComparison.OrdinalIgnoreCase) &&
        !relativePath["tessdata/".Length..].Contains('/') &&
        relativePath.EndsWith(".traineddata", StringComparison.OrdinalIgnoreCase);

    private static bool IsTesseractLanguageFileUsable(string path)
    {
        try
        {
            return File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 &&
                   new FileInfo(path).Length >= 1024;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void CopyFileAtomically(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + $".{Guid.NewGuid():N}.sync";
        try
        {
            File.Copy(source, temporary, overwrite: false);
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private void PreserveUnknownTargetFiles(string targetRoot, string stagingRoot, CancellationToken cancellationToken = default)
    {
        var knownFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (TryReadOwnershipInventory(targetRoot, out var inventoryFiles, out _))
            knownFiles.UnionWith(inventoryFiles);
        else if (TryReadPersistedLastKnownGoodFileList(targetRoot, out inventoryFiles))
            knownFiles.UnionWith(inventoryFiles);
        else if (TryReadComponentIdentity(targetRoot, out var legacyManifest) && legacyManifest?.Integrity?.Files is { Count: > 0 } integrityFiles)
            knownFiles.UnionWith(integrityFiles.Where(file => file is not null).Select(file => file.Path));

        var ownershipFile = SmartBpModuleConstants.OwnershipManifestFileName;
        foreach (var entry in Directory.EnumerateFileSystemEntries(targetRoot, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"SmartBP target changed and now contains a reparse point: {entry}");
            if ((attributes & FileAttributes.Directory) != 0)
                continue;

            var relative = Path.GetRelativePath(targetRoot, entry).Replace('\\', '/');
            if (knownFiles.Contains(relative) || string.Equals(relative, ownershipFile, StringComparison.OrdinalIgnoreCase) || IsManagedAssetPath(relative))
                continue;
            if (string.Equals(relative, "component.json", StringComparison.OrdinalIgnoreCase))
                continue;

            var destination = Path.Combine(stagingRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(destination) || Directory.Exists(destination))
                throw new IOException($"An unknown user file conflicts with a published SmartBP file and was preserved: {relative}");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(entry, destination, overwrite: false);
        }
    }

    private bool TryReadPersistedLastKnownGoodFileList(string moduleRoot, out HashSet<string> ownedFiles)
    {
        ownedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var state = ReadState();
            var lastKnownGood = state?.LastKnownGoodInstallation;
            if (state is null || !state.LastLoadedSuccessfully || string.IsNullOrWhiteSpace(state.ModuleRoot) ||
                !string.Equals(NormalizePath(state.ModuleRoot), NormalizePath(moduleRoot), StringComparison.OrdinalIgnoreCase))
                return false;
            var inventoryPath = Path.Combine(moduleRoot, SmartBpModuleConstants.OwnershipManifestFileName);
            if (!File.Exists(inventoryPath) || new FileInfo(inventoryPath).Length is <= 0 or > 2 * 1024 * 1024)
                return false;
            var lines = File.ReadAllLines(inventoryPath);
            if (lines.Length < 9 ||
                lines[0] != $"SmartBpModuleOwnership={SmartBpModuleConstants.OwnershipManifestVersion}" ||
                lines[1] != $"ComponentId={SmartBpModuleConstants.ComponentId}" ||
                !lines[2].StartsWith("ModuleVersion=", StringComparison.Ordinal) ||
                !Version.TryParse(lines[2][14..], out _) ||
                !lines[3].StartsWith("RuntimeAbiVersion=", StringComparison.Ordinal) ||
                !int.TryParse(lines[3][18..], out var abi) || abi <= 0 ||
                lines[4] != $"EntryAssembly={SmartBpModuleConstants.EntryAssemblyName}" ||
                lines[5] != "EntryType=neo_bpsys_wpf.SmartBp.Module.SmartBpModuleEntryPoint" ||
                lines[6] != "Files:" ||
                !string.Equals(state.ModuleVersion, lines[2][14..], StringComparison.Ordinal) ||
                state.RuntimeAbiVersion != abi ||
                !string.Equals(state.Rid, SmartBpModuleConstants.Rid, StringComparison.OrdinalIgnoreCase) ||
                (lastKnownGood is not null &&
                 (!string.Equals(lastKnownGood.ModuleRoot, state.ModuleRoot, StringComparison.OrdinalIgnoreCase) ||
                  !string.Equals(lastKnownGood.ModuleVersion, state.ModuleVersion, StringComparison.Ordinal) ||
                  lastKnownGood.RuntimeAbiVersion != state.RuntimeAbiVersion ||
                  !string.Equals(lastKnownGood.Rid, state.Rid, StringComparison.OrdinalIgnoreCase) ||
                  ((lastKnownGood.OwnedFiles?.Count ?? 0) > 0 && string.IsNullOrWhiteSpace(lastKnownGood.ContentFingerprint)))))
                return false;

            var trustedPaths = (lastKnownGood?.OwnedFiles?.Count ?? 0) > 0
                ? lastKnownGood!.OwnedFiles
                : lines.Skip(7);
            foreach (var path in trustedPaths)
            {
                if (!IsSafeModuleRelativePath(path) || !ownedFiles.Add(path))
                {
                    ownedFiles.Clear();
                    return false;
                }
            }
            if (!ownedFiles.Contains("component.json") || !ownedFiles.Contains(SmartBpModuleConstants.EntryAssemblyName) ||
                !File.Exists(Path.Combine(moduleRoot, SmartBpModuleConstants.EntryAssemblyName)) ||
                !File.Exists(Path.Combine(moduleRoot, "Sdcb.PaddleOCR.dll")))
            {
                ownedFiles.Clear();
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ownedFiles.Clear();
            return false;
        }
    }

    private static List<string> ReadPublishedModuleFileList(string moduleRoot)
    {
        return TryReadComponentIdentity(moduleRoot, out var manifest) && manifest is not null
            ? GetPublishedModuleFileList(manifest)
            : [];
    }

    private static List<string> GetPublishedModuleFileList(SmartBpModuleManifest? manifest) =>
        (manifest?.Integrity?.Files?
            .Where(file => file is not null && !string.IsNullOrWhiteSpace(file.Path))
            .Select(file => file.Path.Replace('\\', '/')) ?? [])
            .Append("component.json")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static void EnsureTransactionalTargetFilesUnlocked(string targetRoot)
    {
        foreach (var relativePath in new[] { "component.json", SmartBpModuleConstants.OwnershipManifestFileName, SmartBpModuleConstants.EntryAssemblyName })
        {
            var path = Path.Combine(targetRoot, relativePath);
            if (!File.Exists(path))
                continue;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
            {
                throw new SmartBpModuleFileLockedException($"A SmartBP module file is in use and requires a restart before replacement: {relativePath}", ex);
            }
        }
    }

    private sealed class SmartBpModuleFileLockedException : IOException
    {
        public SmartBpModuleFileLockedException(string message, Exception innerException) : base(message, innerException)
        {
            HResult = unchecked((int)0x80070020);
        }
    }
}
