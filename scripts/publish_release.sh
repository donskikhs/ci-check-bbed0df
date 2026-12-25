#!/bin/zsh
# Подписывает проверенный установщик Windows для закрытого канала Cloud.ru.
set -euo pipefail
cd "$(dirname "$0")/.."
SETUP="${1:?Использование: scripts/publish_release.sh /путь/к/установщику.exe [--yes]}"
MODE="${2:-}"
[[ -z "$MODE" || "$MODE" == "--yes" ]] || { echo "Неизвестный параметр: $MODE"; exit 1; }
[[ -f "$SETUP" ]] || { echo "Файл установщика не найден"; exit 1; }
VERSION=$(sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' src/Donskikh.App/Donskikh.App.csproj)
NOTES="RELEASE_NOTES_${VERSION}.md"
[[ "$(basename "$SETUP")" == "DONSKIKH-Media-Player-$VERSION-win-x64-setup.exe" && -f "$NOTES" ]] ||
  { echo "Имя установщика или заметки не соответствуют версии $VERSION"; exit 1; }
grep -q "#define AppVersion \"$VERSION\"" installer/DonskikhPlayer.iss ||
  { echo "Версия установщика в проекте не $VERSION"; exit 1; }
if [[ "$MODE" != "--yes" ]]; then
  echo "Будет подписана версия $VERSION и загружена в закрытый канал Windows на Cloud.ru."
  shasum -a 256 "$SETUP"
  exit 0
fi

DOTNET="${DOTNET:-dotnet}"
KEY="${UPDATE_KEY:-../Инструменты/Подпись/update_ed25519.key}"
PUBLISHER="${WINDOWS_RELEASE_UPLOADER:-../Донат-бот/upload_windows_release.py}"
[[ -s "$KEY" && -f "$PUBLISHER" ]] || { echo "Нужны ключ автора и скрипт загрузки Cloud.ru"; exit 1; }
PUB=$(sed -n 's/.*const string PublicKey = "\([^"]*\)".*/\1/p' src/Donskikh.Core/Updates.cs)
SIG=$(mktemp)
trap 'rm -f -- "$SIG"' EXIT
"$DOTNET" run --project tools/UpdateSign -v q -- sign "$KEY" "$SETUP" "$VERSION" "$SIG"
"$DOTNET" run --project tools/UpdateSign -v q -- verify "$PUB" "$SETUP" "$VERSION" "$SIG"
python3 "$PUBLISHER" "$SETUP" "$VERSION" "$SIG" "$NOTES"
