#!/usr/bin/env bash
# Mengunduh ulang binary mysqldump resmi untuk Linux x64 dan Windows x64,
# memverifikasi SHA-256, lalu mengekstrak hanya berkas yang dibutuhkan ke tools/.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

RPM_URL="https://repo.mysql.com/yum/mysql-8.4-community/el/9/x86_64/mysql-community-client-8.4.13.1-1.el9.x86_64.rpm"
RPM_SHA256="b9b7547afbe14e7efb6e45a979652789cf436f9932b768cc83007c05bbfb8d9c"
ZIP_URL="https://cdn.mysql.com/Downloads/MySQL-8.4/mysql-8.4.13.1-winx64.zip"
ZIP_SHA256="b96b13299bd0e74deaf543ae77d7aea5dac57bfae24ae30902d8899912a43382"

verify() {
  local file="$1" expected="$2"
  local actual
  actual="$(sha256sum "$file" | awk '{print $1}')"
  if [[ "$actual" != "$expected" ]]; then
    echo "Checksum tidak cocok untuk $file" >&2
    echo "  diharapkan: $expected" >&2
    echo "  aktual:     $actual" >&2
    exit 1
  fi
}

echo "[1/2] Mengunduh MySQL Community Client 8.4.13.1 (Linux x64)..."
curl -fsSL -o "$TMP/mysql-client.rpm" "$RPM_URL"
verify "$TMP/mysql-client.rpm" "$RPM_SHA256"

mkdir -p "$TMP/rpm"
(
  cd "$TMP/rpm"
  rpm2cpio "$TMP/mysql-client.rpm" | cpio -idmu --quiet 'usr/bin/mysqldump' 'usr/share/doc/mysql-community-client/LICENSE'
)
mkdir -p "$ROOT/tools/linux-x64"
install -m 0755 "$TMP/rpm/usr/bin/mysqldump" "$ROOT/tools/linux-x64/mysqldump"
install -m 0644 "$TMP/rpm/usr/share/doc/mysql-community-client/LICENSE" "$ROOT/tools/linux-x64/LICENSE"
echo "  tools/linux-x64 siap."

echo "[2/2] Mengunduh MySQL Community Server 8.4.13.1 (Windows x64, hanya berkas client yang diekstrak)..."
curl -fsSL -o "$TMP/mysql-win.zip" "$ZIP_URL"
verify "$TMP/mysql-win.zip" "$ZIP_SHA256"

mkdir -p "$TMP/win" "$ROOT/tools/win-x64"
unzip -q -o "$TMP/mysql-win.zip" \
  'mysql-8.4.13.1-winx64/bin/mysqldump.exe' \
  'mysql-8.4.13.1-winx64/bin/libcrypto-3-x64.dll' \
  'mysql-8.4.13.1-winx64/bin/libssl-3-x64.dll' \
  'mysql-8.4.13.1-winx64/LICENSE' \
  -d "$TMP/win"
install -m 0755 "$TMP/win/mysql-8.4.13.1-winx64/bin/mysqldump.exe" "$ROOT/tools/win-x64/mysqldump.exe"
install -m 0644 "$TMP/win/mysql-8.4.13.1-winx64/bin/libcrypto-3-x64.dll" "$ROOT/tools/win-x64/libcrypto-3-x64.dll"
install -m 0644 "$TMP/win/mysql-8.4.13.1-winx64/bin/libssl-3-x64.dll" "$ROOT/tools/win-x64/libssl-3-x64.dll"
install -m 0644 "$TMP/win/mysql-8.4.13.1-winx64/LICENSE" "$ROOT/tools/win-x64/LICENSE"
echo "  tools/win-x64 siap."

echo "Selesai. Jalankan 'tools/linux-x64/mysqldump --version' untuk verifikasi cepat."
