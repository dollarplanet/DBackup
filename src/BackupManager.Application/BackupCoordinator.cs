using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using BackupManager.Domain;
using Microsoft.Extensions.Logging;

namespace BackupManager.Application;

public sealed class BackupCoordinator : IBackupCoordinator, IDisposable
{
    private readonly IProfileRepository _profiles;
    private readonly IRunRepository _runs;
    private readonly ISecretStore _secrets;
    private readonly IMySqlMetadataService _metadata;
    private readonly IDumpToolService _tools;
    private readonly IDumpRunner _runner;
    private readonly IAppSettingsService _settings;
    private readonly IBackupUploadQueue? _uploads;
    private readonly ILogger<BackupCoordinator> _logger;
    private readonly TimeProvider _time;
    private readonly ParallelSlotLimiter _limiter;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, ActiveRun> _active = new();

    public BackupCoordinator(
        IProfileRepository profiles,
        IRunRepository runs,
        ISecretStore secrets,
        IMySqlMetadataService metadata,
        IDumpToolService tools,
        IDumpRunner runner,
        IAppSettingsService settings,
        ILogger<BackupCoordinator> logger,
        TimeProvider? timeProvider = null,
        IBackupUploadQueue? uploads = null)
    {
        _profiles = profiles;
        _runs = runs;
        _secrets = secrets;
        _metadata = metadata;
        _tools = tools;
        _runner = runner;
        _settings = settings;
        _uploads = uploads;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
        _limiter = new ParallelSlotLimiter(2);
    }

    public event EventHandler<BackupProgress>? ProgressChanged;

    public bool HasActiveRuns
    {
        get { lock (_gate) { return _active.Count > 0; } }
    }

    public int ActiveCount
    {
        get { lock (_gate) { return _active.Count; } }
    }

    public IReadOnlyList<ActiveBackupInfo> GetActive()
    {
        lock (_gate)
        {
            return _active.Values
                .Select(a => new ActiveBackupInfo(a.RunId, a.ProfileId, a.Phase, Interlocked.Read(ref a.BytesWritten), a.StartedAtUtc))
                .ToList();
        }
    }

    public async Task<BackupRun> RunAsync(Guid profileId, TriggerType trigger, CancellationToken ct = default)
    {
        var profile = await _profiles.GetByIdAsync(profileId, ct).ConfigureAwait(false)
            ?? throw new BackupOperationException(ErrorCodes.ProfileNotFound, "Profil backup tidak ditemukan.");

        var active = RegisterActive(profileId, ct);
        var runId = active.RunId;
        var token = active.Cts.Token;
        BackupRun? run = null;
        var slotAcquired = false;
        var partialPath = (string?)null;
        var compressedTempPath = (string?)null;

        try
        {
            var settings = await _settings.GetAsync(token).ConfigureAwait(false);
            _limiter.SetLimit(settings.GlobalParallelism);

            ValidateBeforeRun(profile);

            var password = await RetrievePasswordAsync(profile, token).ConfigureAwait(false);
            EnsureOutputDirectoryWritable(profile.OutputDirectory);

            var tool = await _tools.ResolveAsync(token).ConfigureAwait(false);
            if (!tool.Available || string.IsNullOrWhiteSpace(tool.Path))
            {
                throw new BackupOperationException(tool.ErrorCode ?? ErrorCodes.ToolNotFound, tool.Message);
            }

            var connectionRequest = BuildConnectionRequest(profile, password, settings.ConnectTimeoutSeconds);
            IReadOnlyList<string> missingTables;
            try
            {
                missingTables = await _metadata.FindMissingTablesAsync(connectionRequest, profile.SelectedTables, token).ConfigureAwait(false);
            }
            catch (ConnectionOperationException ex)
            {
                throw new BackupOperationException(ex.ErrorCode, ex.SafeMessage, ex);
            }

            if (missingTables.Count > 0)
            {
                throw new BackupOperationException(
                    ErrorCodes.TableUnavailable,
                    $"Tabel berikut tidak lagi tersedia di database: {string.Join(", ", missingTables)}. Muat ulang daftar tabel lalu perbarui pilihan profil.");
            }

            token.ThrowIfCancellationRequested();

            var createdUtc = _time.GetUtcNow().UtcDateTime;
            var tables = profile.SelectedTables.ToList();
            run = new BackupRun
            {
                Id = runId,
                ProfileId = profile.Id,
                TriggerType = trigger,
                Status = RunStatus.Queued,
                CreatedAtUtc = createdUtc,
                TablesSnapshotJson = JsonSerializer.Serialize(tables),
                ToolVersion = tool.Version
            };

            await _runs.AddAsync(run, CancellationToken.None).ConfigureAwait(false);
            active.Phase = BackupPhase.Queued;
            Publish(run, active, BackupPhase.Queued, "Backup masuk antrean.");

            active.Phase = BackupPhase.WaitingForSlot;
            Publish(run, active, BackupPhase.WaitingForSlot, "Menunggu slot backup tersedia.");

            try
            {
                await _limiter.AcquireAsync(token).ConfigureAwait(false);
                slotAcquired = true;
            }
            catch (OperationCanceledException)
            {
                return await FinishAsync(run, active, RunStatus.Cancelled, ErrorCodes.Cancelled, "Backup dibatalkan sebelum dimulai.", null, 0)
                    .ConfigureAwait(false);
            }

            var startedUtc = _time.GetUtcNow().UtcDateTime;
            RunStateMachine.Transition(run, RunStatus.Running);
            run.StartedAtUtc = startedUtc;
            active.StartedAtUtc = startedUtc;
            active.Phase = BackupPhase.Running;
            await _runs.UpdateAsync(run, CancellationToken.None).ConfigureAwait(false);
            await _profiles.UpdateLastRunAsync(profile.Id, startedUtc, CancellationToken.None).ConfigureAwait(false);
            Publish(run, active, BackupPhase.Running, "Backup sedang berjalan.");

            var finalPath = ResolveUniqueFinalPath(profile, startedUtc, runId);
            partialPath = finalPath + ".dbup.partial";

            run.OutputPath = finalPath;
            run.PartialPath = partialPath;
            await _runs.UpdateAsync(run, CancellationToken.None).ConfigureAwait(false);

            var request = new DumpExecutionRequest
            {
                ToolPath = tool.Path!,
                ToolFlavor = tool.Flavor,
                Host = profile.Host,
                Port = profile.Port,
                DatabaseName = profile.DatabaseName,
                Username = profile.Username,
                Password = password,
                TlsMode = profile.TlsMode,
                TlsCaPath = profile.TlsCaPath,
                Tables = tables,
                PartialOutputPath = partialPath,
                ConnectTimeoutSeconds = settings.ConnectTimeoutSeconds
            };

            DumpProcessResult result;
            using (var pollCts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var pollTask = PollPartialSizeAsync(partialPath, active, pollCts.Token);
                try
                {
                    result = await _runner.RunAsync(request, token).ConfigureAwait(false);
                }
                finally
                {
                    pollCts.Cancel();
                    try { await pollTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
                }
            }

            if (result.Cancelled || token.IsCancellationRequested)
            {
                TryDeleteFile(partialPath);
                return await FinishAsync(run, active, RunStatus.Cancelled, ErrorCodes.Cancelled, "Backup dibatalkan oleh pengguna.", null, 0)
                    .ConfigureAwait(false);
            }

            if (result.ExitCode != 0)
            {
                TryDeleteFile(partialPath);
                var code = result.DependencyMissing ? ErrorCodes.ToolDependencyMissing : ErrorCodes.DumpFailed;
                var message = result.DependencyMissing
                    ? "mysqldump tidak dapat dijalankan karena komponen runtime (Microsoft Visual C++ Redistributable x64) belum terpasang."
                    : $"mysqldump berhenti dengan kode keluar {result.ExitCode}. Detail teknis yang sudah disamarkan tersedia di log aplikasi.";
                return await FinishAsync(run, active, RunStatus.Failed, code, message, null, 0).ConfigureAwait(false);
            }

            active.Phase = BackupPhase.Finalizing;
            Publish(run, active, BackupPhase.Finalizing, "Menyelesaikan file backup.");

            var partialInfo = new FileInfo(partialPath);
            if (!partialInfo.Exists || partialInfo.Length == 0)
            {
                TryDeleteFile(partialPath);
                return await FinishAsync(run, active, RunStatus.Failed, ErrorCodes.DumpEmptyOutput,
                    "mysqldump selesai tanpa kesalahan tetapi tidak menghasilkan data. Periksa hak akses dan pilihan tabel.", null, 0)
                    .ConfigureAwait(false);
            }

            var finalizedPath = finalPath;
            if (File.Exists(finalizedPath))
            {
                finalizedPath = ResolveUniqueFinalPath(profile, startedUtc, runId);
            }

            if (profile.CompressOutput)
            {
                compressedTempPath = partialPath + ".gz";
                try
                {
                    await CompressFileAsync(partialPath, compressedTempPath, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    TryDeleteFile(partialPath);
                    TryDeleteFile(compressedTempPath);
                    return await FinishAsync(run, active, RunStatus.Cancelled, ErrorCodes.Cancelled, "Backup dibatalkan oleh pengguna.", null, 0)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogError(ex, "Gagal mengompres file backup untuk run {RunId}", run.Id);
                    TryDeleteFile(partialPath);
                    TryDeleteFile(compressedTempPath);
                    return await FinishAsync(run, active, RunStatus.Failed, ErrorCodes.CompressionFailed,
                        "File backup selesai ditulis tetapi gagal dikompres. Periksa ruang disk dan izin direktori output.", null, 0)
                        .ConfigureAwait(false);
                }

                TryDeleteFile(partialPath);
                try
                {
                    File.Move(compressedTempPath, finalizedPath, overwrite: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogError(ex, "Gagal memindahkan file backup terkompresi ke {FinalPath} untuk run {RunId}", finalizedPath, run.Id);
                    TryDeleteFile(compressedTempPath);
                    return await FinishAsync(run, active, RunStatus.Failed, ErrorCodes.OutputNotWritable,
                        "File backup selesai dikompres tetapi gagal dipindahkan ke nama final. Periksa ruang disk dan izin direktori output.", null, 0)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                try
                {
                    File.Move(partialPath, finalizedPath, overwrite: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogError(ex, "Gagal memindahkan file backup sementara ke {FinalPath} untuk run {RunId}", finalizedPath, run.Id);
                    TryDeleteFile(partialPath);
                    return await FinishAsync(run, active, RunStatus.Failed, ErrorCodes.OutputNotWritable,
                        "File backup selesai ditulis tetapi gagal dipindahkan ke nama final. Periksa ruang disk dan izin direktori output.", null, 0)
                        .ConfigureAwait(false);
                }
            }

            RestrictFilePermissions(finalizedPath);
            var bytes = new FileInfo(finalizedPath).Length;
            Interlocked.Exchange(ref active.BytesWritten, bytes);
            return await FinishAsync(run, active, RunStatus.Succeeded, null, null, finalizedPath, bytes).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (run is null)
        {
            _logger.LogInformation("Backup untuk profil {ProfileId} dibatalkan sebelum dimulai.", profileId);
            throw;
        }
        catch (BackupOperationException ex)
        {
            _logger.LogWarning("Validasi backup gagal untuk profil {ProfileId}: {ErrorCode} {Message}", profileId, ex.ErrorCode, ex.SafeMessage);
            throw;
        }
        catch (Exception ex) when (run is not null)
        {
            _logger.LogError(ex, "Backup gagal karena kesalahan tak terduga untuk run {RunId} profil {ProfileId}", run.Id, profileId);
            if (partialPath is not null)
            {
                TryDeleteFile(partialPath);
            }

            if (compressedTempPath is not null)
            {
                TryDeleteFile(compressedTempPath);
            }

            try
            {
                return await FinishAsync(run, active, RunStatus.Failed, ErrorCodes.Unknown,
                    "Terjadi kesalahan internal saat backup. Periksa log aplikasi untuk detail yang sudah disamarkan.", null, 0)
                    .ConfigureAwait(false);
            }
            catch (Exception finishEx)
            {
                _logger.LogError(finishEx, "Gagal memperbarui status akhir run {RunId}", run.Id);
                run.Status = RunStatus.Failed;
                run.ErrorCode = ErrorCodes.Unknown;
                run.SafeErrorMessage = "Terjadi kesalahan internal saat backup.";
                return run;
            }
        }
        finally
        {
            if (slotAcquired)
            {
                _limiter.Release();
            }

            UnregisterActive(profileId, active);
        }
    }

    public Task CancelAsync(Guid runId, CancellationToken ct = default)
    {
        ActiveRun? target = null;
        lock (_gate)
        {
            target = _active.Values.FirstOrDefault(a => a.RunId == runId);
        }

        if (target is not null)
        {
            try { target.Cts.Cancel(); } catch (ObjectDisposedException) { }
            _logger.LogInformation("Permintaan pembatalan untuk run {RunId} diterima.", runId);
        }

        return Task.CompletedTask;
    }

    public int CancelAll()
    {
        List<ActiveRun> targets;
        lock (_gate)
        {
            targets = _active.Values.ToList();
        }

        var count = 0;
        foreach (var target in targets)
        {
            try
            {
                target.Cts.Cancel();
                count++;
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (count > 0)
        {
            _logger.LogInformation("Pembatalan massal diminta untuk {Count} backup aktif.", count);
        }

        return count;
    }

    private ActiveRun RegisterActive(Guid profileId, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_active.ContainsKey(profileId))
            {
                throw new BackupOperationException(
                    ErrorCodes.BackupAlreadyRunning,
                    "Backup untuk profil ini sedang berjalan atau menunggu giliran.");
            }

            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var active = new ActiveRun(Guid.NewGuid(), profileId, cts);
            _active[profileId] = active;
            return active;
        }
    }

    private void UnregisterActive(Guid profileId, ActiveRun active)
    {
        lock (_gate)
        {
            if (_active.TryGetValue(profileId, out var current) && ReferenceEquals(current, active))
            {
                _active.Remove(profileId);
            }
        }

        active.Cts.Dispose();
    }

    private static void ValidateBeforeRun(BackupProfile profile)
    {
        if (!profile.IsEnabled)
        {
            throw new BackupOperationException(ErrorCodes.ProfileDisabled, "Profil nonaktif. Aktifkan profil terlebih dahulu sebelum menjalankan backup.");
        }

        if (profile.SelectedTables.Count == 0)
        {
            throw new BackupOperationException(ErrorCodes.NoTablesSelected, "Belum ada tabel yang dipilih untuk profil ini.");
        }
    }

    private async Task<string> RetrievePasswordAsync(BackupProfile profile, CancellationToken ct)
    {
        if (!profile.HasPassword)
        {
            return string.Empty;
        }

        string? password;
        try
        {
            password = await _secrets.RetrieveAsync(profile.SecretRef, ct).ConfigureAwait(false);
        }
        catch (SecretStoreException ex)
        {
            throw new BackupOperationException(ex.ErrorCode, ex.SafeMessage, ex);
        }

        if (string.IsNullOrEmpty(password))
        {
            throw new BackupOperationException(
                ErrorCodes.SecretMissing,
                "Password untuk profil ini tidak ditemukan di secret store. Edit profil lalu masukkan kembali password.");
        }

        return password;
    }

    private static ConnectionRequest BuildConnectionRequest(BackupProfile profile, string password, int timeoutSeconds)
        => new()
        {
            Host = profile.Host,
            Port = profile.Port,
            DatabaseName = profile.DatabaseName,
            Username = profile.Username,
            Password = password,
            TlsMode = profile.TlsMode,
            TlsCaPath = profile.TlsCaPath,
            ConnectTimeoutSeconds = timeoutSeconds
        };

    private void EnsureOutputDirectoryWritable(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
                if (!OperatingSystem.IsWindows())
                {
                    try
                    {
                        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                    {
                        _logger.LogWarning("Tidak dapat membatasi izin direktori output baru: {ExceptionType}", ex.GetType().Name);
                    }
                }
            }

            var probe = Path.Combine(directory, $".dbackup-write-test-{Guid.NewGuid():N}.tmp");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _logger.LogWarning(ex, "Direktori output tidak dapat ditulis.");
            throw new BackupOperationException(
                ErrorCodes.OutputNotWritable,
                $"Direktori output tidak dapat ditulis: {directory}. Periksa path dan izin akses.");
        }
    }

    private static string ResolveUniqueFinalPath(BackupProfile profile, DateTime timestampUtc, Guid runId)
    {
        var rendered = FileNamePattern.Render(profile.FileNamePattern, profile.Name, profile.DatabaseName, timestampUtc, runId);
        var candidate = Path.Combine(profile.OutputDirectory,
            FileNamePattern.ApplyCompression(rendered, profile.CompressOutput));

        if (!File.Exists(candidate))
        {
            return candidate;
        }

        var dir = profile.OutputDirectory;
        var name = rendered;
        var ext = string.Empty;
        if (rendered.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
        {
            name = rendered[..^4];
            ext = rendered[^4..];
        }

        for (var i = 2; i < 10_000; i++)
        {
            var next = Path.Combine(dir,
                FileNamePattern.ApplyCompression($"{name}-{i}{ext}", profile.CompressOutput));
            if (!File.Exists(next))
            {
                return next;
            }
        }

        throw new BackupOperationException(ErrorCodes.OutputExists, "Tidak dapat membuat nama file unik di direktori output.");
    }

    private async Task CompressFileAsync(string sourcePath, string destinationPath, CancellationToken ct)
    {
        var buffer = new byte[81920];
        var fileOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous,
            BufferSize = buffer.Length
        };
        if (!OperatingSystem.IsWindows())
        {
            fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, buffer.Length,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = new FileStream(destinationPath, fileOptions);
        await using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
            {
                await gzip.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }

            await gzip.FlushAsync(ct).ConfigureAwait(false);
        }

        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task PollPartialSizeAsync(string partialPath, ActiveRun active, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(400, ct).ConfigureAwait(false);
                long size = 0;
                try
                {
                    var info = new FileInfo(partialPath);
                    if (info.Exists)
                    {
                        size = info.Length;
                    }
                }
                catch (IOException)
                {
                }

                Interlocked.Exchange(ref active.BytesWritten, size);
                PublishProgressOnly(active);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void PublishProgressOnly(ActiveRun active)
    {
        var elapsed = _time.GetUtcNow().UtcDateTime - active.StartedAtUtc;
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        var progress = new BackupProgress(
            active.RunId,
            active.ProfileId,
            active.Phase,
            Interlocked.Read(ref active.BytesWritten),
            elapsed,
            OutputPath: null,
            Message: null);
        Raise(progress);
    }

    private async Task<BackupRun> FinishAsync(
        BackupRun run,
        ActiveRun active,
        RunStatus status,
        string? errorCode,
        string? safeMessage,
        string? outputPath,
        long bytes)
    {
        var finishedUtc = _time.GetUtcNow().UtcDateTime;
        var startReference = run.StartedAtUtc ?? run.CreatedAtUtc;
        run.FinishedAtUtc = finishedUtc;
        var duration = finishedUtc - startReference;
        run.DurationMs = (long)Math.Max(0, duration.TotalMilliseconds);
        run.OutputBytes = bytes;
        run.ErrorCode = errorCode;
        run.SafeErrorMessage = safeMessage;
        run.OutputPath = status == RunStatus.Succeeded ? outputPath : null;
        run.PartialPath = null;

        if (run.Status == RunStatus.Queued && status == RunStatus.Failed)
        {
            // State machine tidak mengizinkan Queued -> Failed; kegagalan sebelum proses dimulai dicatat sebagai dibatalkan.
            status = RunStatus.Cancelled;
        }

        if (RunStateMachine.CanTransition(run.Status, status))
        {
            run.Status = status;
        }
        else
        {
            run.Status = status;
        }

        try
        {
            await _runs.UpdateAsync(run, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal menyimpan status akhir run {RunId}", run.Id);
        }

        var phase = status switch
        {
            RunStatus.Succeeded => BackupPhase.Completed,
            RunStatus.Cancelled => BackupPhase.Cancelled,
            _ => BackupPhase.Failed
        };

        if (run.Status == RunStatus.Succeeded && outputPath is not null && _uploads is not null)
        {
            try
            {
                await _uploads.EnqueueForRunAsync(run, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Backup berhasil tetapi gagal masuk antrean upload. RunId={RunId}", run.Id);
            }
        }

        _logger.LogInformation(
            "Backup selesai. RunId={RunId} ProfileId={ProfileId} Status={Status} ErrorCode={ErrorCode} Bytes={Bytes} DurationMs={DurationMs}",
            run.Id, run.ProfileId, run.Status, run.ErrorCode, run.OutputBytes, run.DurationMs);

        Publish(run, active, phase, safeMessage);
        return run;
    }

    private void Publish(BackupRun run, ActiveRun active, BackupPhase phase, string? message)
    {
        active.Phase = phase;
        var startReference = run.StartedAtUtc ?? run.CreatedAtUtc;
        var elapsed = _time.GetUtcNow().UtcDateTime - startReference;
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        var progress = new BackupProgress(
            run.Id,
            run.ProfileId,
            phase,
            Interlocked.Read(ref active.BytesWritten),
            elapsed,
            run.OutputPath,
            run.ErrorCode,
            message);
        Raise(progress);
    }

    private void Raise(BackupProgress progress)
    {
        var handlers = ProgressChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (EventHandler<BackupProgress> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, progress);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Handler progress backup melempar exception.");
            }
        }
    }

    private void RestrictFilePermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            _logger.LogWarning("Tidak dapat membatasi izin file backup: {ExceptionType}", ex.GetType().Name);
        }
    }

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Gagal menghapus file sementara {Path}", path);
        }
    }

    public void Dispose()
    {
        CancelAll();
    }

    private sealed class ActiveRun
    {
        public ActiveRun(Guid runId, Guid profileId, CancellationTokenSource cts)
        {
            RunId = runId;
            ProfileId = profileId;
            Cts = cts;
            StartedAtUtc = DateTime.UtcNow;
            Phase = BackupPhase.Queued;
        }

        public Guid RunId { get; }
        public Guid ProfileId { get; }
        public CancellationTokenSource Cts { get; }
        public DateTime StartedAtUtc { get; set; }
        public BackupPhase Phase { get; set; }
        public long BytesWritten;
    }
}
