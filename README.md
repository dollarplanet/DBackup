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
- Auto push file backup final ke Web API cloud: aktif/nonaktif per profil, sedangkan URL, nama instance, dan API key dipakai bersama dari pengaturan global. Status upload, retry otomatis, dan retry manual tampil di riwayat profil.
- Riwayat per profil dengan paging 100 record, buka folder output, dan salin pesan error aman.
- Jadwal harian/mingguan dengan zona waktu IANA, misfire policy *skip* (DoNothing), next run ditampilkan; jadwal dibangun ulang dari profil saat startup.
- Mode Tray (khusus Windows): aplikasi dapat berjalan di system tray tanpa menampilkan jendela saat dimulai; menutup jendela akan menyembunyikannya ke tray dan keluar dilakukan lewat menu tray **Keluar**. Tersedia opsi autostart saat login yang hanya muncul saat Mode Tray aktif. Di Linux, aplikasi selalu dimulai dengan jendela normal.
- Single instance: menjalankan DBackup kembali saat aplikasi sudah berjalan akan memunculkan jendela instance yang ada.
- Pemulihan startup: run `Queued`/`Running` dari sesi lama ditandai `Failed / APP_INTERRUPTED`, file partial milik aplikasi dibersihkan.
- Password (bila diisi) hanya di OS secret store:
  - Windows: Credential Manager (`advapi32.dll`).
  - Linux: Secret Service melalui `secret-tool` (libsecret).
  - Tidak ada fallback plaintext; error eksplisit bila backend tidak tersedia. Profil tanpa password tidak mengakses secret store sama sekali (ditandai kolom `HasPassword` di SQLite, bukan password).
- Redaksi log: password, username, host, connection string, dan URL berkredensial disamarkan sebelum masuk log; stderr mentah `mysqldump` tidak pernah disimpan ke database.

## Batasan yang diketahui (sesuai TDD MVP)

- Tidak ada fitur restore, backup incremental, enkripsi file, atau retensi otomatis.
- Web API auto push hanya menerima dan menyimpan file; belum ada endpoint daftar, unduh, hapus, atau retensi. File di server tidak dienkripsi oleh fitur ini.
- Antrean upload dilanjutkan saat aplikasi desktop dijalankan kembali. Jika file backup sudah dihapus/dipindahkan sebelum upload selesai, upload ditandai gagal.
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
  BackupManager.Contracts/       # Kontrak upload bersama desktop dan Web API
  BackupManager.Domain/          # Entity, validasi, pola nama file, state machine
  BackupManager.Application/     # Use case, kontrak, orchestrator backup, antrean upload
  BackupManager.Infrastructure/  # SQLite, MySqlConnector, runner mysqldump, HTTP upload, secret store, Quartz, hosting
  BackupManager.Presentation/    # ViewModels (CommunityToolkit.Mvvm) + Views Avalonia
  BackupManager.App/             # Entry point Avalonia, DI/host, Serilog, layanan platform
  BackupManager.WebApi/          # ASP.NET Core Web API penerima file backup
tests/
  BackupManager.UnitTests/       # Test unit + integrasi SQLite/Quartz/secret store/upload + smoke MySQL opsional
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

Menjalankan Web API auto push secara lokal:

```bash
cp src/BackupManager.WebApi/.env.example src/BackupManager.WebApi/.env
# isi minimal VIOVERA_KEY dan STORAGE_ROOT di .env
dotnet run --project src/BackupManager.WebApi --urls http://127.0.0.1:5080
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
- **Web API Auto Push (Global)**: URL dasar Web API, nama instance DBackup, dan API key. Pengaturan ini dipakai bersama oleh semua profil. API key disimpan di OS secret store dengan referensi tetap, bukan di SQLite. Field API key hanya tampil saat belum ada key atau setelah tombol **Ganti API Key** ditekan; tombol **Hapus API Key** menghapus key lewat konfirmasi inline.
- Formulir profil memiliki saklar **Aktifkan auto upload untuk profil ini**. Saklar ini menentukan apakah backup sukses dari profil tersebut masuk antrean upload.
- **Mode Tray (khusus Windows)**: saat aktif, DBackup dimulai ke system tray tanpa menampilkan jendela, tetap menjalankan scheduler di latar belakang, dan menutup jendela akan menyembunyikannya ke tray. Keluar aplikasi hanya lewat menu tray **Keluar**. Opsi ini tidak ditampilkan di Linux.
- **Mulai otomatis saat login (khusus Windows)**: hanya tampil dan hanya dapat aktif saat Mode Tray aktif. Saat Mode Tray dimatikan, opsi ini otomatis nonaktif dan entri autostart dihapus saat pengaturan disimpan. Entri autostart ditulis ke `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` bernama `DBackup`.
  - Di Linux, Mode Tray dan autostart tidak tersedia; aplikasi selalu dimulai dengan jendela normal. Entri autostart Linux lama (`~/.config/autostart/dbackup.desktop`) dihapus otomatis saat startup.

## Auto Push ke Web API

Project `BackupManager.WebApi` menerima file backup final dari desktop. Konfigurasi server ada di `src/BackupManager.WebApi/.env` (lihat `.env.example`):

```env
VIOVERA_KEY=ganti-dengan-api-key-acak-panjang
ACME_KEY=ganti-dengan-api-key-lain
STORAGE_ROOT=/var/lib/dbackup/uploads
MAX_UPLOAD_MB=2048
```

- Setiap variabel `.env` yang berakhiran `_KEY` dan bernilai tidak kosong menjadi credential satu instance. Bagian sebelum `_KEY` adalah nama instance, misalnya `VIOVERA_KEY` untuk instance `VIOVERA`.
- Nama instance di pengaturan desktop harus sama dengan prefix tersebut. Perbandingan tidak membedakan huruf besar/kecil dan desktop menormalkannya ke huruf besar.
- `STORAGE_ROOT` wajib diisi. `MAX_UPLOAD_MB` opsional dengan default 2048. Environment variable proses dapat menimpa `STORAGE_ROOT` dan `MAX_UPLOAD_MB`; API key instance dibaca dari file `.env`.
- File `.env` dibaca saat startup. Perubahan key/config berlaku setelah Web API direstart. Gunakan `DBACKUP_ENV_FILE` untuk menunjuk file `.env` di lokasi lain.

Endpoint upload:

```text
POST /api/v1/backups
X-Api-Key: <api key instance>
X-Instance-Name: VIOVERA
Content-Type: multipart/form-data
```

Body berisi bagian `metadata` (JSON: ID backup, ID/nama profil, nama file, waktu backup, ukuran, SHA-256) dan bagian `file`. Respons `201` untuk file baru, `200` untuk retry backup yang sama, `400` untuk metadata/checksum tidak valid, `401` untuk autentikasi gagal, `409` untuk ID backup sama dengan isi berbeda, dan `413` untuk file melebihi batas. `GET /health` tersedia untuk health check tanpa data sensitif.

Penyimpanan:

```text
{STORAGE_ROOT}/{instance}/{nama-file}
```

- File ditulis ke temporary file sambil dihitung SHA-256, diverifikasi, lalu dipindahkan atomik. Nama file dari client tidak pernah dipakai langsung sebagai path.
- File lama tidak pernah ditimpa. Jika nama sudah dipakai backup lain, file disimpan dengan akhiran 8 karakter pertama ID run sebelum ekstensi, misalnya `billing-a1b2c3d4.sql`.
- Metadata idempotensi disimpan di `{STORAGE_ROOT}/uploads.db`; temporary file berada di `{STORAGE_ROOT}/.tmp`.
- Web API hanya menerima dan menyimpan file. Tidak ada endpoint daftar, unduh, hapus, atau retensi otomatis. File di server tidak dienkripsi oleh fitur ini.

Perilaku desktop:

- Setiap profil memiliki saklar auto upload sendiri. Backup yang sukses hanya masuk antrean jika saklar profil tersebut aktif; URL, nama instance, dan API key tetap memakai konfigurasi global di Pengaturan.
- Mengaktifkan auto upload pada profil mensyaratkan URL Web API, nama instance, dan API key global sudah lengkap. Backup tetap sukses walaupun upload gagal.
- Antrean disimpan di SQLite dan dilanjutkan saat aplikasi dijalankan kembali. Job yang terputus saat aplikasi mati dikembalikan ke status menunggu.
- Gangguan jaringan, timeout, dan respons server sementara di-retry dengan backoff hingga 5 percobaan. Kegagalan autentikasi atau penolakan permanen tidak di-retry otomatis.
- Riwayat backup menampilkan status upload dan tombol **Coba Upload Lagi** untuk upload yang gagal.
- Client mengirim API key hanya lewat header, tidak mengikuti redirect HTTP, dan memakai timeout satu jam per percobaan upload.
- URL non-loopback wajib HTTPS. Untuk produksi, jalankan Web API di balik reverse proxy TLS (misalnya Nginx/Caddy) dan jangan buka port HTTP mentah ke publik.
- API key server tidak ditulis ke log. Respons autentikasi gagal bersifat generik dan perbandingan key dilakukan secara constant-time.

## Publishing

```bash
# Linux x64 (self-contained)
dotnet publish src/BackupManager.App -c Release -r linux-x64 --self-contained true -o publish/linux-x64

# Windows x64 (self-contained)
dotnet publish src/BackupManager.App -c Release -r win-x64 --self-contained true -o publish/win-x64

# Web API (self-contained Linux x64)
dotnet publish src/BackupManager.WebApi -c Release -r linux-x64 --self-contained true -o publish/webapi
```

Folder `tools/linux-x64` dan `tools/win-x64` ikut disalin ke hasil publish desktop. Untuk Web API, salin `.env` ke folder kerja proses atau arahkan `DBACKUP_ENV_FILE` ke file tersebut.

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

- Password dan API key upload tidak ditulis ke SQLite, argumen command line, maupun log. API key upload hanya disimpan di OS secret store. `mysqldump` menerima password melalui `--defaults-extra-file` sementara (POSIX `0600`; Windows ACL current-user via `icacls`) yang dihapus di blok `finally`.
- File backup yang diunggah tidak dienkripsi end-to-end oleh fitur ini; API key dan isi backup dilindungi oleh TLS saat transit. Batasi izin `STORAGE_ROOT` di server dan lindungi file backup sesuai kebijakan data Anda.
- Argumen proses dibangun dengan `ArgumentList`, tanpa shell; nama database/tabel berasal dari metadata server dan dipisahkan dengan `--`.
- Opsi dump: `--single-transaction`, `--skip-lock-tables`, `--hex-blob`, `--default-character-set=utf8mb4`, `--triggers`, `--skip-routines`, `--skip-events`, `--no-tablespaces`, `--protocol=TCP`; khusus klien MySQL ditambah `--column-statistics=0` dan `--set-gtid-purged=OFF`.
- Mode TLS: `Required` (default; memakai `VERIFY_CA` bila CA path diisi), `Preferred`, `Disabled`. Opsi TLS disesuaikan untuk klien MySQL (`--ssl-mode`) dan MariaDB (`--ssl`, `--ssl-verify-server-cert`, `--skip-ssl`).
- Menutup jendela saat Mode Tray nonaktif (termasuk seluruh platform Linux) dan ada backup aktif memunculkan dialog: **Tunggu selesai**, **Batalkan backup lalu keluar**, atau **Kembali**. Saat Mode Tray aktif di Windows, menutup jendela menyembunyikannya ke tray; memilih **Keluar** dari menu tray saat ada backup aktif menampilkan jendela dan dialog yang sama.
