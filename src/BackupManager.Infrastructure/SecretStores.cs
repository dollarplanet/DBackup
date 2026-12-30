using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using BackupManager.Application;
using BackupManager.Domain;
using Microsoft.Extensions.Logging;

namespace BackupManager.Infrastructure.Secrets;

public sealed class UnavailableSecretStore : ISecretStore
{
    private const string Message = "Secret store sistem tidak tersedia pada platform ini. DBackup mendukung Linux (Secret Service) dan Windows (Credential Manager).";

    public Task<SecretStoreStatus> GetStatusAsync(CancellationToken ct)
        => Task.FromResult(new SecretStoreStatus(false, "Tidak tersedia", Message));

    public Task StoreAsync(string secretRef, string secret, CancellationToken ct)
        => throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable, Message);

    public Task<string?> RetrieveAsync(string secretRef, CancellationToken ct)
        => throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable, Message);

    public Task DeleteAsync(string secretRef, CancellationToken ct)
        => throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable, Message);
}

public sealed class LinuxSecretServiceStore : ISecretStore
{
    private const string ProviderName = "Linux Secret Service (secret-tool)";
    private const int TimeoutSeconds = 20;
    private const int MaxCapturedChars = 16384;

    private readonly ILogger<LinuxSecretServiceStore> _logger;

    public LinuxSecretServiceStore(ILogger<LinuxSecretServiceStore> logger)
    {
        _logger = logger;
    }

    public async Task<SecretStoreStatus> GetStatusAsync(CancellationToken ct)
    {
        if (FindSecretTool() is null)
        {
            return new SecretStoreStatus(false, ProviderName,
                "Alat 'secret-tool' (libsecret) tidak ditemukan. Pasang paket libsecret-tools agar password dapat disimpan di Secret Service.");
        }

        try
        {
            var result = await RunAsync(BuildLookupArgs($"dbackup-status-probe-{Guid.NewGuid():N}"), null, ct).ConfigureAwait(false);
            if (result.ExitCode == 0 || (result.ExitCode == 1 && string.IsNullOrWhiteSpace(result.StdErr)))
            {
                return new SecretStoreStatus(true, ProviderName, "Secret Service tersedia melalui secret-tool (libsecret).");
            }

            _logger.LogWarning("Pemeriksaan Secret Service gagal. ExitCode={ExitCode}", result.ExitCode);
            return new SecretStoreStatus(false, ProviderName,
                "Secret Service tidak dapat diakses. Pastikan desktop keyring (GNOME Keyring atau KWallet) berjalan dan tidak terkunci.");
        }
        catch (SecretStoreException ex)
        {
            return new SecretStoreStatus(false, ProviderName, ex.SafeMessage);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
    }

    public async Task StoreAsync(string secretRef, string secret, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(secretRef))
        {
            throw new ArgumentException("Referensi secret wajib diisi.", nameof(secretRef));
        }

        var args = new List<string>
        {
            "store",
            "--label=DBackup backup password",
            "application", "dbackup",
            "profile", secretRef
        };
        var result = await RunAsync(args, secret, ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            _logger.LogWarning("Gagal menyimpan secret ke Secret Service. ExitCode={ExitCode}", result.ExitCode);
            throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable,
                "Gagal menyimpan password ke Secret Service. Pastikan keyring desktop berjalan dan tidak terkunci, lalu coba lagi.");
        }
    }

    public async Task<string?> RetrieveAsync(string secretRef, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(secretRef))
        {
            throw new ArgumentException("Referensi secret wajib diisi.", nameof(secretRef));
        }

        var result = await RunAsync(BuildLookupArgs(secretRef), null, ct).ConfigureAwait(false);
        if (result.ExitCode == 0)
        {
            var value = result.StdOut;
            if (value.EndsWith("\r\n", StringComparison.Ordinal))
            {
                value = value[..^2];
            }
            else if (value.EndsWith('\n'))
            {
                value = value[..^1];
            }

            return value;
        }

        if (result.ExitCode == 1 && string.IsNullOrWhiteSpace(result.StdErr))
        {
            return null;
        }

        _logger.LogWarning("Gagal membaca secret dari Secret Service. ExitCode={ExitCode}", result.ExitCode);
        throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable,
            "Secret Service tidak dapat diakses untuk membaca password. Pastikan keyring desktop berjalan dan tidak terkunci.");
    }

    public async Task DeleteAsync(string secretRef, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(secretRef))
        {
            return;
        }

        var args = new List<string> { "clear", "application", "dbackup", "profile", secretRef };
        var result = await RunAsync(args, null, ct).ConfigureAwait(false);
        if (result.ExitCode is not (0 or 1))
        {
            _logger.LogWarning("Gagal menghapus secret dari Secret Service. ExitCode={ExitCode}", result.ExitCode);
            throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable,
                "Gagal menghapus password dari Secret Service.");
        }
    }

    private static List<string> BuildLookupArgs(string secretRef)
        => ["lookup", "application", "dbackup", "profile", secretRef];

    private async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(
        IReadOnlyList<string> args,
        string? stdin,
        CancellationToken ct)
    {
        var secretTool = FindSecretTool();
        if (secretTool is null)
        {
            throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable,
                "Alat 'secret-tool' (libsecret) tidak ditemukan. Pasang paket libsecret-tools agar password dapat disimpan di Secret Service.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = secretTool,
            UseShellExecute = false,
            RedirectStandardInput = stdin is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath()
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable,
                "Alat 'secret-tool' tidak dapat dijalankan. Pastikan libsecret-tools terpasang dengan benar.", ex);
        }

        if (process is null)
        {
            throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable, "Alat 'secret-tool' tidak dapat dijalankan.");
        }

        using (process)
        {
            var stdoutTask = ReadBoundedAsync(process.StandardOutput);
            var stderrTask = ReadBoundedAsync(process.StandardError);
            if (stdin is not null)
            {
                await process.StandardInput.WriteAsync(stdin.AsMemory(), ct).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
                process.StandardInput.Close();
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                TryKill(process);
                throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable,
                    "Secret Service tidak merespons dalam batas waktu. Pastikan keyring desktop berjalan dan tidak terkunci.");
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                throw;
            }

            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            return (process.ExitCode, stdout, stderr);
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader)
    {
        var buffer = new char[1024];
        var builder = new StringBuilder();
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (builder.Length < MaxCapturedChars)
            {
                builder.Append(buffer, 0, Math.Min(read, MaxCapturedChars - builder.Length));
            }
        }

        return builder.ToString();
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or Win32Exception)
        {
        }
    }

    private static string? FindSecretTool()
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
                var candidate = Path.Combine(directory.Trim('"'), "secret-tool");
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

public sealed class WindowsCredentialStore : ISecretStore
{
    private const string ProviderName = "Windows Credential Manager";
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    private const int MaxSecretBytes = 2560;

    private readonly ILogger<WindowsCredentialStore> _logger;

    public WindowsCredentialStore(ILogger<WindowsCredentialStore> logger)
    {
        _logger = logger;
    }

    public Task<SecretStoreStatus> GetStatusAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Task.FromResult(new SecretStoreStatus(false, ProviderName, "Windows Credential Manager hanya tersedia di Windows."));
        }

        try
        {
            if (CredReadW($"DBackup\\probe-{Guid.NewGuid():N}", CredTypeGeneric, 0, out var handle))
            {
                CredFree(handle);
                return Task.FromResult(new SecretStoreStatus(true, ProviderName, "Windows Credential Manager dapat diakses."));
            }

            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound)
            {
                return Task.FromResult(new SecretStoreStatus(true, ProviderName, "Windows Credential Manager dapat diakses."));
            }

            return Task.FromResult(new SecretStoreStatus(false, ProviderName,
                $"Windows Credential Manager tidak dapat diakses (kode {error}). Jalankan aplikasi sebagai pengguna Windows yang sama dengan pemilik kredensial."));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return Task.FromResult(new SecretStoreStatus(false, ProviderName, "Windows Credential Manager tidak tersedia pada sistem ini."));
        }
    }

    public Task StoreAsync(string secretRef, string secret, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable, "Windows Credential Manager hanya tersedia di Windows.");
        }

        var target = BuildTargetName(secretRef);
        var bytes = Encoding.UTF8.GetBytes(secret);
        if (bytes.Length > MaxSecretBytes)
        {
            throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable,
                "Password terlalu panjang untuk disimpan di Windows Credential Manager.");
        }

        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new NativeCredentialWrite
            {
                Flags = 0,
                Type = CredTypeGeneric,
                TargetName = target,
                Comment = "DBackup backup profile password",
                CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = blob,
                Persist = CredPersistLocalMachine,
                AttributeCount = 0,
                Attributes = IntPtr.Zero,
                TargetAlias = null,
                UserName = null
            };

            if (!CredWriteW(ref credential, 0))
            {
                var error = Marshal.GetLastWin32Error();
                _logger.LogWarning("CredWriteW gagal dengan kode {Error}.", error);
                throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable,
                    $"Gagal menyimpan password ke Windows Credential Manager (kode {error}).");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(blob);
        }

        return Task.CompletedTask;
    }

    public Task<string?> RetrieveAsync(string secretRef, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable, "Windows Credential Manager hanya tersedia di Windows.");
        }

        var target = BuildTargetName(secretRef);
        if (!CredReadW(target, CredTypeGeneric, 0, out var credentialPtr))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound)
            {
                return Task.FromResult<string?>(null);
            }

            _logger.LogWarning("CredReadW gagal dengan kode {Error}.", error);
            throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable,
                $"Gagal membaca password dari Windows Credential Manager (kode {error}).");
        }

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredentialRead>(credentialPtr);
            if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize == 0)
            {
                return Task.FromResult<string?>(string.Empty);
            }

            var bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            return Task.FromResult<string?>(Encoding.UTF8.GetString(bytes));
        }
        finally
        {
            CredFree(credentialPtr);
        }
    }

    public Task DeleteAsync(string secretRef, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable, "Windows Credential Manager hanya tersedia di Windows.");
        }

        if (!CredDeleteW(BuildTargetName(secretRef), CredTypeGeneric, 0))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != ErrorNotFound)
            {
                _logger.LogWarning("CredDeleteW gagal dengan kode {Error}.", error);
                throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable,
                    $"Gagal menghapus password dari Windows Credential Manager (kode {error}).");
            }
        }

        return Task.CompletedTask;
    }

    private static string BuildTargetName(string secretRef)
    {
        if (string.IsNullOrWhiteSpace(secretRef))
        {
            throw new ArgumentException("Referensi secret wajib diisi.", nameof(secretRef));
        }

        return $"DBackup\\{secretRef}";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredentialWrite
    {
        public uint Flags;
        public uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)] public string? UserName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredentialRead
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWriteW(ref NativeCredentialWrite credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredReadW(string targetName, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDeleteW(string targetName, uint type, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
