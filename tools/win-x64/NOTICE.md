# mysqldump — Windows x64

- Produk: MySQL Community Server 8.4.13.1 LTS (MySQL Community Server - GPL)
- Berkas asal: `mysql-8.4.13.1-winx64.zip`
- Sumber resmi: https://cdn.mysql.com/Downloads/MySQL-8.4/mysql-8.4.13.1-winx64.zip
- SHA-256 ZIP: `b96b13299bd0e74deaf543ae77d7aea5dac57bfae24ae30902d8899912a43382`
- Lisensi: GNU General Public License v2 (lihat `LICENSE` di folder ini)

Berkas yang diekstrak dari ZIP (tanpa modifikasi):

| Berkas | SHA-256 |
|---|---|
| `mysqldump.exe` | `8acee1e7820ff557635f5f8de3bd4aea40dcf33632603359d97ed425e9e70563` |
| `libcrypto-3-x64.dll` | `e8385017dea5405154c52469fa081b278dd8001f557732bc22156223cc37cdb4` |
| `libssl-3-x64.dll` | `d9a59220982ea181fa154a80c89a5a22c3ff0a8bb21a145425d5457b8319bf8b` |
| `LICENSE` | `627ee2a5b4b508844c37b8617b77adb1747b47b7de10d66af6816021498d15cd` |

Prasyarat runtime Windows:

- `mysqldump.exe` membutuhkan Microsoft Visual C++ 2015–2022 Redistributable (x64): `MSVCP140.dll`, `VCRUNTIME140.dll`, `VCRUNTIME140_1.dll`.
- Bila runtime tersebut belum terpasang, DBackup menampilkan pesan aman dan kode error `TOOL_DEPENDENCY_MISSING`.
- Dependensi sistem lain: `Secur32.dll`, `KERNEL32.dll`, `ADVAPI32.dll`, `WS2_32.dll`, dan Windows C Runtime (bagian dari Windows 10/11).

Catatan redistribusi:

- Binary ini berlisensi GPLv2. Redistribusi bersama DBackup harus menyertakan teks lisensi dan memenuhi kewajiban GPL (termasuk ketersediaan source code yang sesuai). Tinjau ulang sebelum rilis komersial.
- Source code MySQL tersedia di https://github.com/mysql/mysql-server dan https://dev.mysql.com/downloads/mysql/ (Source Code).
- `mysqldump.exe` dijalankan sebagai proses anak terpisah, bukan library yang ditautkan ke DBackup.
- Diverifikasi melalui Wine: `mysqldump Ver 8.4.13 for Win64 on x86_64 (MySQL Community Server - GPL)`.

Untuk mengunduh ulang dan memverifikasi berkas: jalankan `scripts/fetch-tools.sh`.
