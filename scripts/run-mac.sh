#!/bin/zsh
# Запуск Windows-версии на этом Mac для разработки и проверки.
# Собирает приложение и кладёт его в обёртку .app (своё имя и bundle id, не путать с Mac-плеером
# com.donskikh.sonora), чтобы его можно было открыть и управлять им как обычной программой.
# Медиатека — отдельная: DONSKIKH_LIBRARY_NAME (по умолчанию Dev).
set -euo pipefail
cd "$(dirname "$0")/.."
export PATH="$HOME/.dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1
APP="artifacts/mac-dev/DONSKIKH Win Dev.app"
dotnet publish src/Donskikh.App -c Debug -f net10.0 -r osx-arm64 --self-contained false -o artifacts/mac-dev/out -v q -nologo
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS"
cp -R artifacts/mac-dev/out/. "$APP/Contents/MacOS/"
cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleIdentifier</key><string>com.donskikh.windows.dev</string>
  <key>CFBundleName</key><string>DONSKIKH Win Dev</string>
  <key>CFBundleExecutable</key><string>DONSKIKH Media Player</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>0.16.0</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>LSEnvironment</key><dict>
    <key>DONSKIKH_LIBRARY_NAME</key><string>${DONSKIKH_LIBRARY_NAME:-Dev}</string>
    <key>DOTNET_ROOT</key><string>$HOME/.dotnet</string>
  </dict>
</dict></plist>
PLIST
codesign --force --deep -s - "$APP" >/dev/null 2>&1 || true
/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister -f "$APP" >/dev/null 2>&1 || true
# Папку для --import копируем в служебную папку тестовой медиатеки: macOS спрашивает разрешение
# на «Рабочий стол»/«Документы» у каждой новой сборки, и импорт ждал бы ответа человека.
args=()
while (( $# )); do
  if [[ "$1" == "--import" && $# -ge 2 ]]; then
    dest="$HOME/Library/Application Support/DONSKIKH/Media Player/Libraries/${DONSKIKH_LIBRARY_NAME:-Dev}/TestMusic/$(basename "$2")"
    mkdir -p "$dest"; rsync -a --delete "$2/" "$dest/"
    args+=(--import "$dest"); shift 2
  else
    args+=("$1"); shift
  fi
done
set -- "${args[@]}"

# Параметры после имени скрипта уходят в программу: --import <папка>, --play, --screenshot <файл.png>.
# --no-open — только собрать.
if [[ "${1:-}" != "--no-open" ]]; then
  if (( $# )); then open -n "$APP" --args "$@"; else open -n "$APP"; fi
fi
echo "$APP"
