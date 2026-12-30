using System.Text;
using BackupManager.Application;
using BackupManager.Domain;
using Microsoft.Extensions.Logging;

namespace BackupManager.Infrastructure.Dumps;

public static class DumpArgumentBuilder
{
    public static List<string> Build(DumpExecutionRequest request, string optionFilePath)
    {
        ArgumentNullException.ThrowIfNull(request);
        var isMariaDb = IsMariaDb(request.ToolFlavor);
        var args = new List<string>
        {
            $"--defaults-extra-file={optionFilePath}",
            "--protocol=TCP",
            $"--host={request.Host}",
            $"--port={request.Port}",
            $"--user={request.Username}",
            "--single-transaction",
            "--skip-lock-tables",
            "--hex-blob",
            "--default-character-set=utf8mb4",
            "--triggers",
            "--skip-routines",
            "--skip-events",
            "--no-tablespaces"
        };

        if (!isMariaDb)
        {
            args.Add("--column-statistics=0");
            args.Add("--set-gtid-purged=OFF");
        }

        var caPath = request.TlsCaPath?.Trim();
        var hasCa = !string.IsNullOrEmpty(caPath);
        if (isMariaDb)
        {
            switch (request.TlsMode)
            {
                case TlsMode.Disabled:
                    args.Add("--skip-ssl");
                    break;
                case TlsMode.Required:
                    args.Add("--ssl");
                    args.Add("--ssl-verify-server-cert");
                    break;
            }

            if (hasCa)
            {
                args.Add($"--ssl-ca={caPath}");
            }
        }
        else
        {
            var sslMode = request.TlsMode switch
            {
                TlsMode.Disabled => "DISABLED",
                TlsMode.Preferred => "PREFERRED",
                _ => hasCa ? "VERIFY_CA" : "REQUIRED"
            };
            args.Add($"--ssl-mode={sslMode}");
            if (hasCa)
            {
                args.Add($"--ssl-ca={caPath}");
            }
        }

        args.Add($"--result-file={request.PartialOutputPath}");
        args.Add("--");
        args.Add(request.DatabaseName);
        foreach (var table in request.Tables)
        {
            args.Add(table);
        }

        return args;
    }

    public static string BuildOptionFileContent(string password)
    {
        return "[client]\npassword=\"" + EscapeOptionValue(password) + "\"\n";
    }

    public static string EscapeOptionValue(string value)
    {
        var sb = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }

        return sb.ToString();
    }

    public static bool IsMariaDb(string? flavor)
        => !string.IsNullOrEmpty(flavor) && flavor.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);
}

public sealed class DumpProcessRunner : IDumpRunner
{
    private const int MaxCapturedChars = 8192;
    private const int WindowsDllNotFoundExitCode = unchecked((int)0xC0000135);

    private readonly ILogger<DumpProcessRunner> _logger;

    public DumpProcessRunner(ILogger<DumpProcessRunner> logger)
    {
        _logger = logger;
    }

    public async Task<DumpProcessResult> RunAsync(DumpExecutionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var optionDirectory = Path.Combine(Path.GetTempPath(), "dbackup");
        Directory.CreateDirectory(optionDirectory);
        var optionFile = Path.Combine(optionDirectory, $"client-{Guid.NewGuid():N}.cnf");

        try
        {
            var optionContent = DumpArgumentBuilder.BuildOptionFileContent(request.Password);
            var optionBytes = new UTF8Encoding(false).GetBytes(optionContent);
            if (!OperatingSystem.IsWindows())
            {
                var fileOptions = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                };
                await using var stream = new FileStream(optionFile, fileOptions);
                await stream.WriteAsync(optionBytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await File.WriteAllBytesAsync(optionFile, optionBytes, ct).ConfigureAwait(false);
                RestrictOptionFilePermissions(optionFile);
            }

            var arguments = DumpArgumentBuilder.Build(request, optionFile);
            var startInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = request.ToolPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetTempPath()
            };
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            System.Diagnostics.Process? process = null;
            try
            {
                process = new System.Diagnostics.Process { StartInfo = startInfo };
                if (!process.Start())
                {
                    return new DumpProcessResult(-1, false, false, stopwatch.ElapsedMilliseconds);
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                _logger.LogWarning("mysqldump gagal dijalankan: {ExceptionType}", ex.GetType().Name);
                var dependencyMissing = OperatingSystem.IsWindows();
                return new DumpProcessResult(-1, false, dependencyMissing, stopwatch.ElapsedMilliseconds);
            }

            using (process)
            {
                var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaxCapturedChars);
                var stderrTask = ReadBoundedAsync(process.StandardError, MaxCapturedChars);
                var cancelled = false;

                try
                {
                    await process.WaitForExitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    TryKillProcessTree(process);
                    try
                    {
                        await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                        _logger.LogWarning("Proses mysqldump tidak berhenti dalam batas waktu setelah pembatalan.");
                    }
                }

                string stdout;
                string stderr;
                try
                {
                    stdout = await stdoutTask.ConfigureAwait(false);
                    stderr = await stderrTask.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
                {
                    stdout = string.Empty;
                    stderr = string.Empty;
                }

                var exitCode = -1;
                try
                {
                    exitCode = process.HasExited ? process.ExitCode : -1;
                }
                catch (InvalidOperationException)
                {
                }

                stopwatch.Stop();
                var redacted = LogRedactor.Sanitize(stderr, [request.Password, request.Username, request.Host]);
                var dependencyMissing = !cancelled && OperatingSystem.IsWindows() && exitCode == WindowsDllNotFoundExitCode;

                if (!cancelled)
                {
                    if (exitCode != 0)
                    {
                        _logger.LogWarning(
                            "mysqldump selesai dengan kesalahan. ExitCode={ExitCode} DurationMs={DurationMs} StdErr={RedactedStdErr}",
                            exitCode, stopwatch.ElapsedMilliseconds, redacted);
                    }
                    else if (!string.IsNullOrEmpty(redacted))
                    {
                        _logger.LogDebug(
                            "mysqldump selesai dengan peringatan. DurationMs={DurationMs} StdErr={RedactedStdErr}",
                            stopwatch.ElapsedMilliseconds, redacted);
                    }
                    else if (!string.IsNullOrEmpty(stdout))
                    {
                        _logger.LogDebug("mysqldump menulis {CharCount} karakter ke stdout.", stdout.Length);
                    }
                }
                else
                {
                    _logger.LogInformation("Proses mysqldump dibatalkan setelah {DurationMs} ms.", stopwatch.ElapsedMilliseconds);
                }

                return new DumpProcessResult(exitCode, cancelled, dependencyMissing, stopwatch.ElapsedMilliseconds);
            }
        }
        finally
        {
            try
            {
                if (File.Exists(optionFile))
                {
                    File.Delete(optionFile);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Gagal menghapus file opsi sementara: {ExceptionType}", ex.GetType().Name);
            }
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars)
    {
        var buffer = new char[1024];
        var builder = new StringBuilder();
        var truncated = false;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            var remaining = maxChars - builder.Length;
            if (remaining > 0)
            {
                var take = Math.Min(read, remaining);
                builder.Append(buffer, 0, take);
                if (take < read)
                {
                    truncated = true;
                }
            }
            else
            {
                truncated = true;
            }
        }

        if (truncated)
        {
            builder.Append("…[dipotong]");
        }

        return builder.ToString();
    }

    private static void TryKillProcessTree(System.Diagnostics.Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private void RestrictOptionFilePermissions(string path)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            var user = string.IsNullOrEmpty(Environment.UserDomainName)
                ? Environment.UserName
                : $"{Environment.UserDomainName}\\{Environment.UserName}";
            var startInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "icacls",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add(path);
            startInfo.ArgumentList.Add("/inheritance:r");
            startInfo.ArgumentList.Add("/grant:r");
            startInfo.ArgumentList.Add($"{user}:(F)");
            using var process = System.Diagnostics.Process.Start(startInfo);
            if (process is null)
            {
                _logger.LogWarning("Gagal membatasi ACL file opsi sementara: proses icacls tidak dapat dijalankan.");
                return;
            }

            process.WaitForExit(5000);
            if (!process.HasExited)
            {
                TryKillProcessTree(process);
                _logger.LogWarning("Gagal membatasi ACL file opsi sementara: icacls melebihi batas waktu.");
            }
            else if (process.ExitCode != 0)
            {
                _logger.LogWarning("Gagal membatasi ACL file opsi sementara: icacls keluar dengan kode {ExitCode}.", process.ExitCode);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _logger.LogWarning("Gagal membatasi izin file opsi sementara: {ExceptionType}", ex.GetType().Name);
        }
    }
}

public sealed class DumpToolService : IDumpToolService
{
    private const int WindowsDllNotFoundExitCode = unchecked((int)0xC0000135);

    private readonly IAppSettingsService _settings;
    private readonly ILogger<DumpToolService> _logger;
    private readonly string? _bundledBaseDirectory;

    public DumpToolService(IAppSettingsService settings, ILogger<DumpToolService> logger)
        : this(settings, logger, null)
    {
    }

    public DumpToolService(IAppSettingsService settings, ILogger<DumpToolService> logger, string? bundledBaseDirectory)
    {
        _settings = settings;
        _logger = logger;
        _bundledBaseDirectory = bundledBaseDirectory;
    }

    public string GetBundledToolsDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_bundledBaseDirectory))
        {
            return _bundledBaseDirectory;
        }

        return Path.Combine(AppContext.BaseDirectory, "tools", GetPlatformFolder());
    }

    public async Task<DumpToolInfo> ResolveAsync(CancellationToken ct)
    {
        var settings = await _settings.GetAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(settings.DumpToolPath))
        {
            return await ValidatePathAsync(settings.DumpToolPath, ct).ConfigureAwait(false);
        }

        var platformError = ValidatePlatform();
        if (platformError is not null)
        {
            return new DumpToolInfo(false, null, null, "Unknown", ErrorCodes.ToolInvalid, platformError);
        }

        var exeName = GetExecutableName();
        var bundled = Path.Combine(GetBundledToolsDirectory(), exeName);
        if (File.Exists(bundled))
        {
            return await ValidatePathAsync(bundled, ct).ConfigureAwait(false);
        }

        foreach (var candidateName in GetPathCandidates())
        {
            var candidate = FindOnPath(candidateName);
            if (candidate is not null)
            {
                return await ValidatePathAsync(candidate, ct).ConfigureAwait(false);
            }
        }

        return new DumpToolInfo(
            false,
            null,
            null,
            "Unknown",
            ErrorCodes.ToolNotFound,
            "mysqldump tidak ditemukan. Pilih path executable mysqldump di halaman Pengaturan atau pastikan tool tersedia di PATH.");
    }

    public async Task<DumpToolInfo> ValidatePathAsync(string path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new DumpToolInfo(false, null, null, "Unknown", ErrorCodes.ToolNotFound, "Path executable mysqldump belum diisi.");
        }

        path = path.Trim();
        if (!File.Exists(path))
        {
            return new DumpToolInfo(false, path, null, "Unknown", ErrorCodes.ToolNotFound,
                $"Executable mysqldump tidak ditemukan di path: {path}");
        }

        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath()
        };
        startInfo.ArgumentList.Add("--version");

        try
        {
            using var process = new System.Diagnostics.Process { StartInfo = startInfo };
            if (!process.Start())
            {
                return Invalid(path, "mysqldump tidak dapat dijalankan.");
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return Invalid(path, "Validasi mysqldump melebihi batas waktu 10 detik.");
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            var output = string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
            if (OperatingSystem.IsWindows() && process.ExitCode == WindowsDllNotFoundExitCode)
            {
                return new DumpToolInfo(false, path, null, "Unknown", ErrorCodes.ToolDependencyMissing,
                    "mysqldump tidak dapat dijalankan karena Microsoft Visual C++ Redistributable (x64) belum terpasang.");
            }

            if (process.ExitCode != 0)
            {
                return Invalid(path, "File yang dipilih bukan mysqldump yang valid atau gagal dijalankan.");
            }

            var firstLine = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
            var match = System.Text.RegularExpressions.Regex.Match(firstLine, @"\bVer\s+([0-9]+(?:\.[0-9]+)+[^\s]*)");
            if (!match.Success)
            {
                return Invalid(path, "Keluaran --version tidak dikenali sebagai mysqldump.");
            }

            var version = match.Groups[1].Value;
            var flavor = firstLine.Contains("MariaDB", StringComparison.OrdinalIgnoreCase)
                ? "MariaDB"
                : firstLine.Contains("MySQL", StringComparison.OrdinalIgnoreCase) ? "MySQL" : "Unknown";
            var message = $"{flavor} mysqldump {version} siap digunakan.";
            return new DumpToolInfo(true, path, version, flavor, null, message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            _logger.LogWarning("Gagal menjalankan mysqldump untuk validasi: {ExceptionType}", ex.GetType().Name);
            return Invalid(path, "File yang dipilih tidak dapat dijalankan sebagai program.");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Validasi mysqldump gagal: {ExceptionType}", ex.GetType().Name);
            return Invalid(path, "Validasi executable mysqldump gagal.");
        }
    }

    private static DumpToolInfo Invalid(string path, string message)
        => new(false, path, null, "Unknown", ErrorCodes.ToolInvalid, message);

    private static string GetPlatformFolder()
        => OperatingSystem.IsWindows() ? "win-x64" : "linux-x64";

    private static string? ValidatePlatform()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            return "Platform ini tidak didukung. DBackup hanya mendukung Linux x64 dan Windows x64.";
        }

        if (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64)
        {
            return "Arsitektur proses belum didukung. DBackup hanya mendukung x64.";
        }

        return null;
    }

    private static string GetExecutableName() => OperatingSystem.IsWindows() ? "mysqldump.exe" : "mysqldump";

    private static IEnumerable<string> GetPathCandidates()
    {
        if (OperatingSystem.IsWindows())
        {
            yield return "mysqldump.exe";
        }
        else
        {
            yield return "mysqldump";
            yield return "mariadb-dump";
        }
    }

    private static string? FindOnPath(string executableName)
    {
        var pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVariable))
        {
            return null;
        }

        foreach (var directory in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim('"'), executableName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (ArgumentException)
            {
            }
        }

        return null;
    }
}
