#!/usr/bin/env bash
# Builds AuraSense for Windows: credential provider (MinGW-w64), the app and service
# (.NET 8, self-contained win-x64), and the NSIS installer build/AuraSense-Setup.exe.
# Works on Linux and macOS (install mingw-w64, nsis and the .NET 8 SDK) and in MSYS2/Git Bash on Windows.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")"
VERSION=$(sed -n 's:.*<AuraSenseVersion>\(.*\)</AuraSenseVersion>.*:\1:p' Directory.Build.props)
echo "==> AuraSense for Windows ${VERSION}"

echo "==> Unit tests"
dotnet test tests/AuraSense.Tests -nologo -v q

echo "==> Credential provider (MinGW-w64)"
make -C src/AuraSense.CredentialProvider OUT="$PWD/build/cp"

echo "==> App and service (self-contained win-x64)"
rm -rf build/publish
dotnet publish src/AuraSense.Windows -c Release -r win-x64 --self-contained -o build/publish -nologo -v q
dotnet publish src/AuraSense.Service -c Release -r win-x64 --self-contained -o build/publish -nologo -v q

echo "==> Installer (NSIS)"
makensis -V2 -DVERSION="${VERSION}" installer/AuraSense.nsi
ls -lh build/AuraSense-Setup.exe
