namespace BackupManager.Domain;

public static class ProfileValidator
{
    public static List<string> Validate(BackupProfile profile, bool isNew, bool hasNewPassword, bool hasStoredSecret)
    {
        var errors = new List<string>();
        ArgumentNullException.ThrowIfNull(profile);

        if (string.IsNullOrWhiteSpace(profile.Name))
        {
            errors.Add("Nama profil wajib diisi.");
        }
        else if (profile.Name.Trim().Length > 100)
        {
            errors.Add("Nama profil maksimal 100 karakter.");
        }

        if (string.IsNullOrWhiteSpace(profile.Host))
        {
            errors.Add("Host wajib diisi.");
        }
        else if (profile.Host.Trim().Any(char.IsWhiteSpace))
        {
            errors.Add("Host tidak boleh mengandung spasi.");
        }

        if (profile.Port is < 1 or > 65535)
        {
            errors.Add("Port harus di antara 1 dan 65535.");
        }

        if (string.IsNullOrWhiteSpace(profile.DatabaseName))
        {
            errors.Add("Nama database wajib diisi.");
        }
        else if (ContainsControlOrSeparator(profile.DatabaseName))
        {
            errors.Add("Nama database mengandung karakter yang tidak valid.");
        }

        if (string.IsNullOrWhiteSpace(profile.Username))
        {
            errors.Add("Username wajib diisi.");
        }

        if (profile.TlsMode == TlsMode.Required && profile.TlsCaPath is not null)
        {
            // CA path opsional; validasi keberadaan file dilakukan saat koneksi.
        }

        if (string.IsNullOrWhiteSpace(profile.OutputDirectory))
        {
            errors.Add("Direktori output wajib diisi.");
        }
        else if (!Path.IsPathFullyQualified(profile.OutputDirectory))
        {
            errors.Add("Direktori output harus berupa path absolut.");
        }

        FileNamePattern.Validate(profile.FileNamePattern, out var patternError);
        if (patternError is not null)
        {
            errors.Add(patternError);
        }

        foreach (var table in profile.SelectedTables)
        {
            if (string.IsNullOrWhiteSpace(table) || ContainsControlOrSeparator(table))
            {
                errors.Add("Pilihan tabel mengandung nama yang tidak valid.");
                break;
            }
        }

        if (profile.ScheduleEnabled)
        {
            if (profile.ScheduleTime is null)
            {
                errors.Add("Waktu jadwal wajib diisi.");
            }

            if (profile.ScheduleKind == ScheduleKind.Weekly && profile.ScheduleDays.Count == 0)
            {
                errors.Add("Pilih minimal satu hari untuk jadwal mingguan.");
            }

            if (string.IsNullOrWhiteSpace(profile.TimeZoneId) || !IsValidTimeZone(profile.TimeZoneId))
            {
                errors.Add("Zona waktu jadwal tidak valid.");
            }
        }

        if ((profile.IsEnabled || profile.ScheduleEnabled) && profile.SelectedTables.Count == 0)
        {
            errors.Add("Pilih minimal satu tabel sebelum mengaktifkan profil atau jadwal.");
        }

        if (isNew && !hasNewPassword)
        {
            errors.Add("Password wajib diisi untuk profil baru.");
        }
        else if (!isNew && !hasNewPassword && !hasStoredSecret)
        {
            errors.Add("Password tersimpan tidak ditemukan. Masukkan kembali password untuk melanjutkan.");
        }

        return errors;
    }

    public static bool IsValidTimeZone(string timeZoneId)
    {
        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
            return true;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return false;
        }
    }

    private static bool ContainsControlOrSeparator(string value)
        => value.Any(c => char.IsControl(c) || c == '\0');
}
