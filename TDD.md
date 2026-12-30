# Technical Design Document: Desktop MySQL Backup Manager

**Status:** Draft for implementation  
**Target:** Windows, macOS, and Linux desktop  
**Primary language:** Bahasa Indonesia  
**Last updated:** 29 December 2026

## 1. Tujuan

Dokumen ini menetapkan rancangan aplikasi desktop .NET untuk mendaftarkan profil backup MySQL, memilih tabel yang akan disertakan, menjalankan backup manual, dan menjalankan backup terjadwal. Satu koneksi database boleh memiliki beberapa profil backup dengan pilihan tabel, tujuan, dan jadwal yang berbeda. Setiap profil memiliki identitas dan riwayat sendiri.

MVP menghasilkan file dump SQL untuk tabel yang dipilih, mendukung koneksi MySQL dan server kompatibel MySQL, dan menjalankan scheduler selama aplikasi aktif. Backup ketika aplikasi ditutup atau komputer mati berada di luar MVP.

## 2. Keputusan desain utama

| Area | Keputusan |
|---|---|
| UI desktop | Avalonia UI 12, .NET 10 LTS, pola MVVM |
| Akses MySQL | MySqlConnector untuk tes koneksi dan enumerasi tabel; `mysqldump` untuk menghasilkan dump |
| Konfigurasi dan riwayat | SQLite lokal, diakses melalui Microsoft.Data.Sqlite |
| Scheduler | Quartz.NET in-process |
| Output | Satu file `.sql` per eksekusi pada MVP; kompresi opsional untuk iterasi berikutnya |
| Profil | Entitas `BackupProfile` dengan ID unik; profil tidak dikelompokkan berdasarkan koneksi |
| Secret | Windows Credential Manager / macOS Keychain / Linux Secret Service melalui abstraksi secret store; jangan simpan password dalam SQLite atau log |
| Operasi backup | Async dari UI, satu proses per profil pada satu waktu; cancellation dan progress didukung |

.NET 10 berstatus LTS dengan dukungan hingga November 2028 menurut [kebijakan dukungan resmi .NET](https://dotnet.microsoft.com/en-us/platform/support/policy). Avalonia 12 mendukung .NET 8+ dan merekomendasikan .NET 10 ([dokumentasi migrasi Avalonia 12](https://docs.avaloniaui.net/docs/avalonia12-breaking-changes)).

## 3. Ruang lingkup

### Termasuk MVP

- Membuat, mengubah, menghapus, mengaktifkan, dan menonaktifkan profil backup.
- Menyimpan koneksi server, database, user, port, TLS, tabel terpilih, direktori output, pola nama file, dan jadwal.
- Menguji koneksi dan memuat daftar **base table** dari database.
- Pilih semua / kosongkan semua / pilih tabel tertentu.
- Backup manual dari tombol pada baris profil atau halaman detail.
- Backup terjadwal pada interval harian/mingguan, waktu lokal, dan zona waktu sistem.
- Menampilkan status, progress, waktu mulai/selesai, ukuran file, durasi, dan error yang aman untuk ditampilkan.
- Mencegah dua backup aktif untuk profil yang sama; profil lain boleh berjalan paralel dengan batas global konfigurabel (default 2).
- Membuka direktori output dan membuka detail riwayat.

### Tidak termasuk MVP

- Restore wizard atau validasi restore otomatis.
- Backup penuh server, semua database, binary log, point-in-time recovery, atau backup incremental.
- Dump view, stored procedure, function, event, atau user/grant. MVP hanya mencakup base table yang dipilih, struktur dan datanya; triggers yang otomatis disertakan `mysqldump` untuk tabel tersebut perlu diverifikasi pada versi client yang dipaketkan.
- Cloud upload, sinkronisasi antar perangkat, enkripsi file backup, retensi otomatis, notifikasi email/chat.
- Scheduler yang berjalan sebagai service ketika UI ditutup.

## 4. Arsitektur

```mermaid
flowchart LR
  UI[Avalonia Views] --> VM[ViewModels / MVVM]
  VM --> App[Application Services]
  App --> Repo[SQLite Repositories]
  App --> MySQL[MySqlConnector]
  App --> Backup[Backup Orchestrator]
  Backup --> Dump[mysqldump process]
  App --> Scheduler[Quartz.NET]
  Scheduler --> App
  App --> Secrets[Secret Store abstraction]
  App --> Logs[Structured logging]
```

### Lapisan dan tanggung jawab

1. **Presentation** — Avalonia Views dan ViewModels. Menampilkan profil, form koneksi, pemilih tabel, riwayat, status, serta menerima command pengguna. Tidak menjalankan SQL atau proses eksternal langsung.
2. **Application** — use case: `TestConnection`, `LoadTables`, `SaveProfile`, `RunBackup`, `CancelBackup`, `RescheduleProfile`, dan `GetHistory`. Mengatur validasi dan transaksi antar komponen.
3. **Domain** — entitas dan aturan: profil, pilihan tabel, jadwal, job run, aturan nama file, dan state transisi backup.
4. **Infrastructure** — SQLite repository, MySqlConnector adapter, `mysqldump` process runner, secret store per OS, Quartz adapter, filesystem, dan logging.

Daftarkan dependency melalui `Microsoft.Extensions.DependencyInjection` dan jalankan aplikasi dengan `Microsoft.Extensions.Hosting`. Gunakan `CancellationToken` pada I/O, scheduler dan proses backup.

## 5. Dependency dan perangkat eksternal

### NuGet utama

| Package | Kegunaan |
|---|---|
| `Avalonia` | Framework UI |
| `Avalonia.Desktop` | Host desktop |
| `Avalonia.Themes.Fluent` | Tema kontrol |
| `CommunityToolkit.Mvvm` | Observable ViewModel dan commands |
| `MySqlConnector` | Koneksi MySQL async dan metadata tabel |
| `Microsoft.Data.Sqlite` | Database konfigurasi lokal |
| `Quartz` | Trigger dan job scheduler; versi 4 menargetkan .NET 10 menurut [repositori Quartz.NET](https://github.com/quartznet/quartznet) |
| `Microsoft.Extensions.Hosting` | Lifecycle dan hosted services |
| `Microsoft.Extensions.DependencyInjection` | Registrasi service |
| `Serilog`, `Serilog.Extensions.Hosting`, `Serilog.Sinks.File` | Log terstruktur dan file log yang dirotasi |
| `Microsoft.Extensions.Options.ConfigurationExtensions` | Binding konfigurasi aplikasi, bila diperlukan |

Gunakan versi stabil kompatibel yang dikunci saat implementasi. Hindari menambahkan EF Core atau ORM di MVP: skema SQLite kecil dan `Microsoft.Data.Sqlite` cukup.

### Prasyarat runtime

Aplikasi harus menemukan `mysqldump` yang sesuai dengan platform dan server. Pilihan distribusi:

- **Default yang disarankan:** paketkan binary client yang redistribusinya diizinkan, per platform dan arsitektur; dokumentasikan lisensi, versi, serta sumbernya.
- **Fallback:** izinkan pengguna memilih executable `mysqldump` yang terpasang, lalu lakukan `--version` check.

Jangan mengunduh executable diam-diam saat runtime. Validasi versi tool, OS, arsitektur, dan kompatibilitas server sebelum backup. Bundling harus melalui pemeriksaan lisensi sebelum rilis produk.

## 6. Model domain dan data SQLite

Semua ID merupakan UUID yang disimpan sebagai teks lowercase. Waktu disimpan UTC ISO-8601; jadwal menyimpan zona waktu IANA/OS yang dipakai untuk interpretasi waktu lokal.

### `BackupProfile`

- `Id` UUID primary key
- `Name` wajib, unik secara case-insensitive untuk kemudahan UX (boleh dua profil dengan nama berbeda pada koneksi yang sama)
- `Host`, `Port`, `DatabaseName`, `Username`
- `SecretRef` referensi opaque ke secret store, bukan password
- `TlsMode` dan properti TLS minimum yang dibutuhkan
- `SelectedTablesJson` daftar nama tabel persis dari server; tidak mengandung SQL bebas
- `OutputDirectory`, `FileNamePattern`
- `ScheduleEnabled`, `ScheduleKind`, `ScheduleExpression` / interval, `TimeZoneId`
- `IsEnabled`, `CreatedAtUtc`, `UpdatedAtUtc`, `LastRunAtUtc`

### `BackupRun`

- `Id` UUID primary key
- `ProfileId` foreign key
- `TriggerType`: `Manual` atau `Scheduled`
- `Status`: `Queued`, `Running`, `Succeeded`, `Failed`, `Cancelled`
- `StartedAtUtc`, `FinishedAtUtc`, `DurationMs`, `OutputPath`, `OutputBytes`
- `ErrorCode`, `SafeErrorMessage`, `ToolVersion`
- `TablesSnapshotJson` snapshot tabel saat eksekusi supaya riwayat tetap menjelaskan isi backup lama walaupun profil berubah

Jangan menyimpan stderr mentah dari client pada record standar; stderr bisa mengandung informasi koneksi atau query. Simpan error terfilter, dan log diagnostik terpisah dengan redaksi.

### Constraint / index

- `BackupRun.ProfileId` foreign key `ON DELETE CASCADE` atau kebijakan retain history yang dipilih product owner; default MVP cascade saat profil dihapus.
- Index `(ProfileId, StartedAtUtc DESC)` dan `(Status, StartedAtUtc)`.
- Hanya satu run status `Queued` atau `Running` per `ProfileId` dijaga juga oleh in-memory lock/semaphore. Persistensi run mendukung recovery jika aplikasi crash.

## 7. Alur pengguna

### Tambah atau ubah profil

1. Pengguna mengisi nama profil, host/port, database, username, password, TLS, dan output.
2. Aplikasi menyimpan password melalui secret store; SQLite menyimpan `SecretRef`.
3. `TestConnection` membuka koneksi dengan timeout, memeriksa akses ke database, lalu mengambil base table dari `information_schema.tables` (`TABLE_TYPE = 'BASE TABLE'`).
4. Tabel ditampilkan dengan checkbox. Jika profil diedit dan tabel hilang dari database, tandai sebagai unavailable dan minta pengguna memilih ulang sebelum backup.
5. Simpan profil. Setidaknya satu tabel harus dipilih untuk mengaktifkan backup.

### Backup manual

1. Pengguna menekan **Backup sekarang** pada profil.
2. Validasi profil aktif, secret tersedia, output dapat ditulis, minimal satu tabel dipilih, dan executable client tersedia.
3. Buat `BackupRun` berstatus `Queued`, kemudian jalankan use case.
4. Tulis hasil ke file sementara `.partial` pada direktori output yang sama.
5. Jika exit code 0 dan file non-empty, rename atomik menjadi nama final dan ubah run menjadi `Succeeded`. Jika gagal/cancel, hapus file partial dan simpan status yang sesuai.
6. Refresh UI dan tampilkan lokasi file serta ringkasan.

### Backup terjadwal

1. Saat startup, baca profil aktif dengan jadwal aktif dan daftarkan ulang Quartz job/trigger. Identitas job berisi `ProfileId`.
2. Perubahan jadwal mengganti trigger yang cocok. Hapus profil men-delete job dan trigger-nya.
3. Job memanggil use case yang sama dengan backup manual; jangan implementasikan jalur backup kedua.
4. Saat app ditutup dengan graceful shutdown, Quartz berhenti setelah job aktif diberi kesempatan menyelesaikan sesuai timeout konfigurasi. Jika proses dihentikan paksa, run `Running` saat startup ditandai `Failed` dengan `APP_INTERRUPTED`; file `.partial` dibersihkan.
5. UI menunjukkan scheduler aktif, waktu backup berikutnya, dan peringatan bahwa jadwal hanya aktif selama aplikasi berjalan.

## 8. Kontrak backup process

### Pemanggilan

Gunakan `ProcessStartInfo` dengan `UseShellExecute = false`, `ArgumentList` (jangan bangun satu command string), working directory aman, dan capture stdout/stderr. Jangan pernah menulis password ke argument command-line. Buat file option sementara menggunakan `--defaults-extra-file` dan permission terbatas (POSIX 0600; Windows ACL hanya current user). Hapus file option di `finally` setelah child process berakhir.

Contoh konseptual argumen (nama opsi harus diverifikasi terhadap binary yang dipaketkan):

```text
mysqldump
  --defaults-extra-file=<temp-secret-options>
  --host=<host>
  --port=<port>
  --user=<username>
  --single-transaction
  --skip-lock-tables
  --hex-blob
  --default-character-set=utf8mb4
  --result-file=<unique-output.partial>
  <database>
  <selected-table-1>
  <selected-table-2>
```

Validasi nama database dan tabel sebagai identifier hasil metadata, tetapi tetap gunakan `ArgumentList` untuk mencegah shell injection. Output file harus dibuat dengan nama unik berbasis timestamp UTC dan suffix ID pendek, contohnya `billing_20261229T103000Z_a13f.sql`.

### Konsistensi dan error

- `--single-transaction` memberi snapshot konsisten untuk tabel transaksional seperti InnoDB. Tabel non-transaksional dapat berubah selama dump; UI/help harus menyatakan batas ini.
- Pilihan tabel kosong merupakan error validasi, jangan jatuh kembali ke dump seluruh database.
- Timeout koneksi dan proses dapat dikonfigurasi; default yang diusulkan: koneksi 15 detik, job tanpa batas total dengan cancel eksplisit, idle timeout opsional.
- Batasi capture stderr/stdout; sanitize host/user/password; tampilkan exit code dan pesan terfilter.
- Jangan menulis file final jika proses exit non-zero. Jika file final sudah ada, jangan overwrite; generate nama baru atau minta pilihan pengguna.
- Untuk batas parallelism global default 2. Berikan status queue secara eksplisit dan semaphore per profil.

## 9. Scheduler

Pakai Quartz.NET in-process, menggunakan persistent storage SQLite hanya bila perlu mempertahankan state trigger; rancangan MVP lebih sederhana bila job/trigger dibangun kembali dari profil saat startup. Backup history tetap berada di tabel aplikasi. Gunakan misfire policy yang tidak mengeksekusi rentetan backup terlewat saat app kembali hidup: jalankan paling banyak satu kali setelah startup atau tunggu jadwal berikutnya; keputusan MVP: **skip missed runs dan lanjut ke trigger berikutnya**.

Jadwal MVP menyediakan harian dan mingguan pada jam lokal. Simpan `TimeZoneId`; hitung trigger dengan zona waktu yang dipilih dan tangani daylight-saving time melalui aturan Quartz. Validasi jadwal di form dan tampilkan next fire time.

## 10. Keamanan

- Hak akses MySQL minimum: login dan `SELECT` pada tabel terpilih; metadata akses yang diperlukan untuk enumerasi tabel. Jangan meminta admin/root.
- Password di OS secret store; jangan di SQLite, konfigurasi plain-text, exception, telemetry, atau process arguments.
- Secret-store adapter harus eksplisit mengembalikan error actionable bila sistem tidak memiliki backend secret yang tersedia. Jangan diam-diam turun ke penyimpanan plaintext.
- TLS: opsi `Preferred`/`Required`/`Disabled` jelas. Default `Required` bila server punya sertifikat valid; sediakan CA/custom certificate path sebagai opsi. Jangan bypass validasi sertifikat otomatis.
- Batasi permission direktori output sesuai user OS. File backup memuat data sensitif; tampilkan path, jangan upload ke mana pun.
- Redaksi password, connection string, token dan isi SQL dari log. Log rotasi, retention terbatas.
- Jangan menampilkan raw SQL exception sebagai notifikasi umum. Detail aman dapat disalin untuk dukungan.

## 11. UI yang dibutuhkan

### Dashboard

Kolom: nama profil, server/database, jumlah tabel, schedule/status, backup terakhir, status terakhir, aksi **Backup sekarang**, **Edit**, **Riwayat**. Tombol tambah profil terlihat jelas.

### Form profil

Bagian koneksi, tombol **Test koneksi**, tabel pilih, direktori output, nama file, jadwal, dan opsi TLS. Tampilkan hasil koneksi dan daftar tabel beserta state unavailable jika konfigurasi lama tidak cocok.

### Riwayat profil

Daftar waktu, trigger, status, durasi, ukuran, jumlah tabel, output. Aksi buka folder dan copy error aman. Batasi daftar awal ke 100 record dengan paging atau lazy loading.

### Status aplikasi

Indikator scheduler berjalan, jumlah job aktif/queued, dan kemampuan menutup aplikasi. Jika job aktif, konfirmasi penutupan hanya jika tindakan dapat memutus backup; pilihan default adalah tunggu job atau batalkan secara eksplisit.

## 12. Validasi dan state machine

```mermaid
stateDiagram-v2
  [*] --> Queued
  Queued --> Running
  Queued --> Cancelled
  Running --> Succeeded
  Running --> Failed
  Running --> Cancelled
  Succeeded --> [*]
  Failed --> [*]
  Cancelled --> [*]
```

Syarat mulai: profile enabled, `SecretRef` resolves, setidaknya satu tabel terpilih, database/table masih tersedia, output writable, executable valid, serta belum ada run aktif untuk profile. Gagal validasi tidak memulai proses dan memberi pesan spesifik.

## 13. Observability dan pemulihan

Log event terstruktur: startup/shutdown, scheduler registration, run queued/started/finished, exit code, durasi, bytes, cleanup, dan kegagalan secret store. Sertakan `ProfileId` dan `RunId`, bukan password atau connection string.

Pada startup:

- Jalankan migrasi SQLite versi aplikasi.
- Tandai run `Queued`/`Running` dari sesi lama sebagai `Failed / APP_INTERRUPTED`.
- Hapus file `.partial` milik aplikasi yang lebih lama dari batas aman (misalnya 24 jam); jangan sentuh file yang tidak dikenali.
- Daftarkan ulang schedule aktif dan tampilkan waktu trigger berikutnya.

## 14. Struktur solusi yang diusulkan

```text
src/
  BackupManager.App/                 # Avalonia startup, DI, resources
  BackupManager.Presentation/        # Views, ViewModels, converters
  BackupManager.Application/         # Use cases, interfaces, DTOs
  BackupManager.Domain/              # Entities, validation, state rules
  BackupManager.Infrastructure/      # SQLite, MySQL, dump process, secrets, Quartz, logging
```

Untuk MVP kecil, proyek dapat digabung menjadi tiga: `App`, `Core` (Domain + Application), `Infrastructure`. Jaga interface boundary walaupun proyek belum dipisah. Konfigurasi package version terpusat melalui `Directory.Packages.props`.

## 15. Kriteria penerimaan MVP

1. Pengguna dapat menyimpan dua profil dengan koneksi host/database/user yang sama namun pilihan tabel berbeda, dan keduanya tampil sebagai item terpisah.
2. Test connection berhasil/gagal memberi hasil yang dapat ditindaklanjuti tanpa menampilkan password.
3. Pengguna dapat memilih subset tabel; file hasil hanya mencakup tabel yang dipilih.
4. Backup manual membuat satu file SQL valid, menulis riwayat sukses, dan tidak mengunci UI.
5. Backup gagal tidak meninggalkan file final parsial; detail kegagalan aman tersedia dalam riwayat.
6. Jadwal harian/mingguan berjalan saat aplikasi aktif, dapat diubah/dinonaktifkan, dan next run tampil benar.
7. Aplikasi mencegah backup bersamaan untuk profil yang sama serta menerapkan batas parallelism global.
8. Restart aplikasi memulihkan scheduler dari profil, mengubah run terputus menjadi gagal, dan membersihkan file partial milik aplikasi.
9. Password tidak ada di database SQLite, command line process, dan log aplikasi.
10. Build desktop dapat dijalankan pada OS target yang disepakati serta memiliki validasi `mysqldump` dan pesan bila tool tidak tersedia.

## 16. Rencana implementasi bertahap untuk AI agent

1. **Foundation:** solution, DI, tema UI, logging, SQLite schema/migration, secret-store interface dan status screen.
2. **Profil dan koneksi:** CRUD profil, penyimpanan secret per OS, tes koneksi, enumerasi dan pilihan tabel.
3. **Manual backup:** process runner, output atomic, cancellation, history, error redaction.
4. **Scheduler:** Quartz, rehydrate schedule saat startup, edit/disable schedule, status next run.
5. **Hardening:** interrupted-run cleanup, permission output/temp secret, parallelism, packaging platform, manual smoke check.

Selesaikan setiap tahap dengan build dan pemeriksaan manual yang sesuai. Jangan menambahkan fitur restore, cloud, atau retensi sampai jalur backup MVP stabil.

## 17. Risiko dan keputusan yang perlu dikonfirmasi sebelum rilis

- **Redistribusi `mysqldump`:** pilih versi dan pastikan lisensi/ketentuan distribusi memenuhi kebutuhan produk.
- **Cakupan server:** tentukan versi MySQL/MariaDB yang didukung dan verifikasi opsi tool terhadap masing-masing versi.
- **Jadwal saat app tutup:** MVP scheduler in-process tidak akan berjalan jika aplikasi keluar atau perangkat tidur/mati. Untuk kebutuhan always-on, rancang worker/service terpisah setelah OS target diketahui.
- **Retensi riwayat:** default skema menghapus riwayat saat profil dihapus; ubah menjadi soft-delete bila riwayat wajib dipertahankan.
- **Enkripsi file backup:** output SQL tidak terenkripsi; jika dibutuhkan, tambahkan enkripsi file dengan manajemen key OS sebelum rilis.

## 18. Referensi teknis

- [Kebijakan dukungan Microsoft .NET](https://dotnet.microsoft.com/en-us/platform/support/policy)
- [Avalonia 12: perubahan dan target .NET](https://docs.avaloniaui.net/docs/avalonia12-breaking-changes)
- [MySqlConnector: driver ADO.NET dan async I/O](https://mysqlconnector.net/)
- [Quartz.NET: scheduler dan kompatibilitas versi](https://github.com/quartznet/quartznet)
