# DBackup — Desktop MySQL Backup Manager

Aplikasi desktop .NET 10 + Avalonia 12 (MVVM) untuk mendaftarkan profil backup MySQL/MariaDB, memilih tabel, menjalankan backup manual, dan menjalankan backup terjadwal selama aplikasi aktif. Implementasi mengacu pada `TDD.md`.

Target platform: **Linux x64** dan **Windows x64**.

## Fitur MVP

- CRUD profil backup (tambah, ubah, hapus, aktif/nonaktif), nama profil unik case-insensitive.
- Password opsional: database tanpa password dapat didaftarkan dengan mengosongkan field password. Saat mengedit profil ber-password, tersedia opsi *Hapus password tersimpan (database tanpa password)*.
- Satu koneksi database dapat memiliki beberapa profil dengan pilihan tabel, output, dan jadwal berbeda.
- Tes koneksi dan enumerasi **base table** via MySqlConnector; tabel yang hilang dari server ditandai *tidak tersedia* dan harus dihapus dari pilihan sebelum menyimpan.
- Pilihan tabel: pilih semua, kosongkan, pilih subset, hapus yang tidak tersedia.
- Backup manual dengan progress (fase, ukuran file, durasi) dan pembatalan eksplisit.
- Satu backup aktif per profil (in-memory lock + unique partial index SQLite) dan batas paralel global (default 2, dapat diubah 1–10).
- Output satu file `.sql` per eksekusi, ditulis ke `.sql.dbup.partial` lalu di-rename atomik; nama file unik dan tidak menimpa file yang ada.
- Opsi kompresi gzip per profil: bila aktif, file dump dikompres menjadi `.sql.gz` pada fase finalisasi sebelum di-rename atomik.
- Riwayat per profil dengan paging 100 record, buka folder output, dan salin pesan error aman.
- Jadwal harian/mingguan dengan zona waktu IANA, misfire policy *skip* (DoNothing), next run ditampilkan; jadwal dibangun ulang dari profil saat startup.
- Pemulihan startup: run `Queued`/`Running` dari sesi lama ditandai `Failed / APP_INTERRUPTED`, file partial milik aplikasi dibersihkan.
- Password (bila diisi) hanya di OS secret store:
  - Windows: Credential Manager (`advapi32.dll`).
  - Linux: Secret Service melalui `secret-tool` (libsecret).
  - Tidak ada fallback plaintext; error eksplisit bila backend tidak tersedia. Profil tanpa password tidak mengakses secret store sama sekali (ditandai kolom `HasPassword` di SQLite, bukan password).
- Redaksi log: password, username, host, connection string, dan URL berkredensial disamarkan sebelum masuk log; stderr mentah `mysqldump` tidak pernah disimpan ke database.

## Batasan yang diketahui (sesuai TDD MVP)

- Tidak ada fitur restore, backup incremental, cloud upload, enkripsi file, atau retensi otomatis.
- Scheduler hanya berjalan selama aplikasi terbuka; eksekusi terlewat saat aplikasi/perangkat mati dilewati.
- `--single-transaction` memberi snapshot konsisten untuk tabel transaksional (InnoDB). Tabel non-transaksional (mis. MyISAM) dapat berubah selama dump.
- File dump SQL tidak dienkripsi, termasuk saat opsi kompresi gzip aktif; batasi izin folder output (DBackup membuat direktori baru dengan mode `0700` dan file final `0600` di POSIX). File `.sql.gz` perlu didekompresi dengan `gunzip` sebelum restore.
- Menghapus profil menghapus riwayat backup-nya (`ON DELETE CASCADE`).
- MVP hanya mendukung dump base table (structur + data) dan trigger yang otomatis disertakan `mysqldump`; view/routine/event/user/grant tidak termasuk.

## Struktur solusi

```text
Directory.Build.props / Directory.Packages.props
DBackup.sln
src/
  BackupManager.Domain/          # Entity, validasi, pola nama file, state machine
  BackupManager.Application/     # Use case, kontrak, orchestrator backup
  BackupManager.Infrastructure/  # SQLite, MySqlConnector, runner mysqldump, secret store, Quartz, hosting
  BackupManager.Presentation/    # ViewModels (CommunityToolkit.Mvvm) + Views Avalonia
  BackupManager.App/             # Entry point Avalonia, DI/host, Serilog, layanan platform
tests/
  BackupManager.UnitTests/       # 67 test (unit + integrasi SQLite/Quartz/secret store + smoke MySQL opsional)
tools/
  linux-x64/  (mysqldump, LICENSE, NOTICE.md)
  win-x64/    (mysqldump.exe, libcrypto-3-x64.dll, libssl-3-x64.dll, LICENSE, NOTICE.md)
scripts/
  fetch-tools.sh                 # Unduh ulang + verifikasi SHA-256 binary mysqldump resmi
```

## Prasyarat

- .NET SDK 10.0 atau lebih baru (dikembangkan dengan 10.0.404).
- **Linux**: `secret-tool` (paket `libsecret` / `libsecret-tools`) dan desktop keyring yang berjalan (GNOME Keyring/KWallet) agar password dapat disimpan. `xdg-open` untuk membuka folder output.
- **Windows**: Microsoft Visual C++ 2015–2022 Redistributable (x64) untuk `mysqldump.exe` (menyediakan `MSVCP140.dll`, `VCRUNTIME140.dll`, `VCRUNTIME140_1.dll`). Bila tidak ada, aplikasi melaporkan `TOOL_DEPENDENCY_MISSING`.
- Server MySQL/MariaDB dengan user yang memiliki hak `SELECT` pada tabel terpilih dan akses metadata `information_schema`.

## Build, run, test

```bash
dotnet restore DBackup.sln
dotnet build DBackup.sln
dotnet run --project src/BackupManager.App
dotnet test tests/BackupManager.UnitTests/BackupManager.UnitTests.csproj
```

`mysqldump` dibundel di `tools/linux-x64/` dan `tools/win-x64/` dan otomatis disalin ke folder output/publish (`tools/<rid>/`). Versi: MySQL Community Client/Server 8.4.13.1 (GPLv2) — lihat `NOTICE.md` dan `LICENSE` pada masing-masing folder.

Urutan pencarian executable runtime:
1. Path manual di halaman **Pengaturan & Status** (divalidasi `--version`, tidak fallback diam-diam bila tidak valid).
2. Tool bawaan `tools/<platform>/mysqldump[.exe]` di samping executable aplikasi.
3. `PATH` (`mysqldump`, dan `mariadb-dump` di Linux).

## Lokasi data

| Platform | Folder data |
|---|---|
| Linux | `$XDG_DATA_HOME/DBackup` atau `~/.local/share/DBackup` |
| Windows | `%LOCALAPPDATA%\DBackup` |

Isi: `dbackup.db` (SQLite, mode WAL) dan `logs/dbackup-YYYYMMDD.log` (Serilog, rotasi harian, retensi 7 hari, maks 10 MB per file).

## Pengaturan

Halaman **Pengaturan & Status**:
- Status Secret Store, scheduler, dan jumlah backup aktif/menunggu.
- Path manual `mysqldump` + tombol **Uji Tool**.
- Backup paralel global (1–10, default 2).
- Timeout koneksi (1–300 detik, default 15) — dipakai untuk preflight metadata MySqlConnector.
- Timeout shutdown (5–600 detik, default 60).
- Batas pembersihan file partial lama (1–720 jam, default 24).

## Publishing

```bash
# Linux x64 (self-contained)
dotnet publish src/BackupManager.App -c Release -r linux-x64 --self-contained true -o publish/linux-x64

# Windows x64 (self-contained)
dotnet publish src/BackupManager.App -c Release -r win-x64 --self-contained true -o publish/win-x64
```

Folder `tools/linux-x64` dan `tools/win-x64` ikut disalin ke hasil publish.

## Tes smoke MySQL opsional

Test `LiveMySqlSmokeTests` aktif bila environment variable berikut diisi; test menjalankan tes koneksi, enumerasi tabel, dump nyata dengan binary bawaan, verifikasi hanya tabel terpilih yang masuk file, dan memastikan password tidak ada di SQLite.

```bash
DBACKUP_SMOKE_HOST=127.0.0.1 \
DBACKUP_SMOKE_PORT=13306 \
DBACKUP_SMOKE_USER=backup \
DBACKUP_SMOKE_PASSWORD=backup_pass \
DBACKUP_SMOKE_DB=billing \
dotnet test tests/BackupManager.UnitTests/BackupManager.UnitTests.csproj
```

Contoh server uji cepat dengan Podman:

```bash
podman run -d --name dbackup-maria \
  -e MARIADB_ROOT_PASSWORD=rootpw -e MARIADB_DATABASE=billing \
  -e MARIADB_USER=backup -e MARIADB_PASSWORD=backup_pass \
  -p 127.0.0.1:13306:3306 docker.io/library/mariadb:11.4
```

## Keamanan & operasi

- Password tidak ditulis ke SQLite, argumen command line, maupun log. `mysqldump` menerima password melalui `--defaults-extra-file` sementara (POSIX `0600`; Windows ACL current-user via `icacls`) yang dihapus di blok `finally`.
- Argumen proses dibangun dengan `ArgumentList`, tanpa shell; nama database/tabel berasal dari metadata server dan dipisahkan dengan `--`.
- Opsi dump: `--single-transaction`, `--skip-lock-tables`, `--hex-blob`, `--default-character-set=utf8mb4`, `--triggers`, `--skip-routines`, `--skip-events`, `--no-tablespaces`, `--protocol=TCP`; khusus klien MySQL ditambah `--column-statistics=0` dan `--set-gtid-purged=OFF`.
- Mode TLS: `Required` (default; memakai `VERIFY_CA` bila CA path diisi), `Preferred`, `Disabled`. Opsi TLS disesuaikan untuk klien MySQL (`--ssl-mode`) dan MariaDB (`--ssl`, `--ssl-verify-server-cert`, `--skip-ssl`).
- Menutup jendela saat ada backup aktif memunculkan dialog: **Tunggu selesai**, **Batalkan backup lalu keluar**, atau **Kembali**.
