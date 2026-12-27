#!/bin/sh
# Instala o ShotMark para o usuário atual (sem root):
#   ~/.local/share/ShotMark          arquivos do app
#   ~/.local/share/applications      atalho no menu
#   ~/.local/share/mime              tipo de arquivo .smk (abre com o ShotMark)
# Uso: ./install.sh            instala / atualiza
#      ./install.sh --remove   desinstala
set -e
here="$(cd "$(dirname "$0")" && pwd)"
app="${XDG_DATA_HOME:-$HOME/.local/share}/ShotMark"
apps="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
icons="${XDG_DATA_HOME:-$HOME/.local/share}/icons/hicolor/256x256/apps"
mime="${XDG_DATA_HOME:-$HOME/.local/share}/mime"
images="image/png image/jpeg image/bmp image/gif image/webp image/tiff"

refresh() {
  command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$apps" >/dev/null 2>&1
  command -v update-mime-database >/dev/null 2>&1 && [ -d "$mime" ] && update-mime-database "$mime" >/dev/null 2>&1
  return 0
}

if [ "$1" = "--remove" ]; then
  rm -rf "$app" "$apps/shotmark.desktop" "$icons/shotmark.png" "$HOME/.config/autostart/shotmark.desktop" "$mime/packages/shotmark.xml"
  refresh
  echo "ShotMark removido."
  exit 0
fi

# Quem abre as imagens hoje continua abrindo: o ShotMark só entra na lista do "Abrir com".
before=""
if command -v xdg-mime >/dev/null 2>&1; then
  for type in $images; do
    before="$before$type $(xdg-mime query default "$type" 2>/dev/null || true)
"
  done
fi

mkdir -p "$app" "$apps" "$icons" "$mime/packages"
# Um arquivo novo no lugar do antigo: funciona com o ShotMark aberto e não deixa um executável pela metade.
cp -f "$here/ShotMark" "$app/ShotMark.new" || { rm -f "$app/ShotMark.new"; exit 1; }
chmod +x "$app/ShotMark.new"
mv -f "$app/ShotMark.new" "$app/ShotMark"
cp -f "$here/shotmark.png" "$icons/shotmark.png"
sed "s|@EXEC@|\"$app/ShotMark\"|g" "$here/shotmark.desktop" > "$apps/shotmark.desktop"
[ -f "$here/shotmark-mime.xml" ] && cp -f "$here/shotmark-mime.xml" "$mime/packages/shotmark.xml"
refresh

printf '%s' "$before" | while read -r type old; do
  [ -n "$old" ] && [ "$old" != shotmark.desktop ] || continue
  [ "$(xdg-mime query default "$type" 2>/dev/null)" = shotmark.desktop ] && xdg-mime default "$old" "$type" 2>/dev/null
done || true
echo "ShotMark instalado em $app. Procure por ShotMark no menu de aplicativos."
