#!/bin/sh
# Gera os arquivos de release para Linux ou macOS em ./dist:
#   Linux:  ShotMark-<versao>-linux-<arq>.tar.gz   (binário único + install.sh)
#   macOS:  ShotMark-<versao>-macos-<arq>.zip      (ShotMark.app)
# Uso: ./build-unix.sh [versao] [rid]      ex.: ./build-unix.sh 1.3.0 linux-x64
#      rid: linux-x64 | linux-arm64 | osx-x64 | osx-arm64 (padrão: o desta máquina)
set -e
cd "$(dirname "$0")"
VERSION="${1:-1.3.0}"
RID="$2"
if [ -z "$RID" ]; then
  case "$(uname -m)" in arm64|aarch64) ARCH=arm64 ;; *) ARCH=x64 ;; esac
  case "$(uname -s)" in Darwin) RID="osx-$ARCH" ;; *) RID="linux-$ARCH" ;; esac
fi
ARCH="${RID##*-}"
OUT="publish/$RID"
rm -rf "$OUT"
mkdir -p dist

echo "Publicando ShotMark $VERSION ($RID)..."
dotnet publish src/ShotMark/ShotMark.csproj -c Release -r "$RID" -p:Version="$VERSION" -o "$OUT"

case "$RID" in
  linux-*)
    STAGE="publish/stage-$RID/ShotMark"
    rm -rf "publish/stage-$RID" && mkdir -p "$STAGE"
    cp "$OUT/ShotMark" "$STAGE/ShotMark"
    chmod +x "$STAGE/ShotMark"
    cp installer/shotmark.png installer/linux/shotmark.desktop installer/linux/shotmark-mime.xml installer/linux/install.sh "$STAGE/"
    FILE="dist/ShotMark-$VERSION-linux-$ARCH.tar.gz"
    tar -C "publish/stage-$RID" -czf "$FILE" ShotMark
    ;;
  osx-*)
    APP="publish/stage-$RID/ShotMark.app"
    rm -rf "publish/stage-$RID" && mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
    cp "$OUT/ShotMark" "$APP/Contents/MacOS/ShotMark"
    chmod +x "$APP/Contents/MacOS/ShotMark"
    sed "s/@VERSION@/$VERSION/g" installer/macos/Info.plist > "$APP/Contents/Info.plist"
    if command -v iconutil >/dev/null 2>&1; then
      SET="publish/stage-$RID/ShotMark.iconset"
      mkdir -p "$SET"
      for s in 16 32 128 256 512; do
        sips -z $s $s installer/shotmark.png --out "$SET/icon_${s}x${s}.png" >/dev/null
        d=$((s * 2))
        sips -z $d $d installer/shotmark.png --out "$SET/icon_${s}x${s}@2x.png" >/dev/null
      done
      iconutil -c icns "$SET" -o "$APP/Contents/Resources/ShotMark.icns"
      rm -rf "$SET"
    fi
    # Sem assinatura o macOS não guarda as permissões (Gravação de Tela, Acessibilidade). Com a assinatura
    # ad-hoc (-) elas valem só para esta compilação e se perdem a cada atualização; com uma identidade fixa
    # (Developer ID ou certificado próprio) em CODESIGN_IDENTITY, continuam valendo.
    command -v codesign >/dev/null 2>&1 && codesign --force --deep -s "${CODESIGN_IDENTITY:--}" "$APP"
    FILE="dist/ShotMark-$VERSION-macos-$ARCH.zip"
    rm -f "$FILE"
    if command -v ditto >/dev/null 2>&1; then
      ditto -c -k --keepParent "$APP" "$FILE"
    else
      (cd "publish/stage-$RID" && zip -qry "../../$FILE" ShotMark.app)
    fi
    ;;
  *)
    echo "RID não suportado: $RID" >&2
    exit 1
    ;;
esac
echo "Gerado: $FILE"
