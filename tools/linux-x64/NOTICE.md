# mysqldump — Linux x64

- Produk: MySQL Community Client 8.4.13.1 LTS (MySQL Community Server - GPL)
- Berkas asal: `mysql-community-client-8.4.13.1-1.el9.x86_64.rpm`
- Sumber resmi: https://repo.mysql.com/yum/mysql-8.4-community/el/9/x86_64/mysql-community-client-8.4.13.1-1.el9.x86_64.rpm
- SHA-256 RPM: `b9b7547afbe14e7efb6e45a979652789cf436f9932b768cc83007c05bbfb8d9c`
- Lisensi: GNU General Public License v2 (lihat `LICENSE` di folder ini)

Berkas yang diekstrak dari RPM (tanpa modifikasi):

| Berkas | SHA-256 |
|---|---|
| `mysqldump` | `e1b80622bf1484237aad72d9ec47a7ac85250dd2411d372abfcea2ed43d84c40` |
| `LICENSE` | `627ee2a5b4b508844c37b8617b77adb1747b47b7de10d66af6816021498d15cd` |

Catatan redistribusi:

- Binary ini berlisensi GPLv2. Redistribusi bersama DBackup harus menyertakan teks lisensi dan memenuhi kewajiban GPL (termasuk ketersediaan source code yang sesuai). Tinjau ulang sebelum rilis komersial.
- Source code MySQL tersedia di https://github.com/mysql/mysql-server dan https://dev.mysql.com/downloads/mysql/ (Source Code).
- `mysqldump` merupakan program terpisah yang dijalankan sebagai proses anak, bukan library yang ditautkan ke DBackup.
- Dependensi runtime Linux x64: library sistem `libssl.so.3`, `libcrypto.so.3`, `libstdc++.so.6`, `libz.so.1`, `libm.so.6`, `libgcc_s.so.1`, `libc.so.6`.
- Diverifikasi: `mysqldump Ver 8.4.13 for Linux on x86_64 (MySQL Community Server - GPL)`.

Untuk mengunduh ulang dan memverifikasi berkas: jalankan `scripts/fetch-tools.sh`.
