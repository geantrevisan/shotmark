#!/bin/sh
# Instala o ShotMark para o usuário atual (sem root):
#   ~/.local/share/ShotMark          arquivos do app
#   ~/.local/share/applications      atalho no menu
# Uso: ./install.sh            instala / atualiza
#      ./install.sh --remove   desinstala
set -e
here="$(cd "$(dirname "$0")" && pwd)"
app="${XDG_DATA_HOME:-$HOME/.local/share}/ShotMark"
apps="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
icons="${XDG_DATA_HOME:-$HOME/.local/share}/icons/hicolor/256x256/apps"

if [ "$1" = "--remove" ]; then
  rm -rf "$app" "$apps/shotmark.desktop" "$icons/shotmark.png" "$HOME/.config/autostart/shotmark.desktop"
  echo "ShotMark removido."
  exit 0
fi

mkdir -p "$app" "$apps" "$icons"
cp -f "$here/ShotMark" "$app/ShotMark"
chmod +x "$app/ShotMark"
cp -f "$here/shotmark.png" "$icons/shotmark.png"
sed "s|@EXEC@|\"$app/ShotMark\"|g" "$here/shotmark.desktop" > "$apps/shotmark.desktop"
command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$apps" >/dev/null 2>&1 || true
echo "ShotMark instalado em $app. Procure por ShotMark no menu de aplicativos."
