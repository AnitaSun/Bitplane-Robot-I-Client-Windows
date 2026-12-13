#!/bin/sh
# Bitplane Robot I — C# 殻のクロスビルド（Linux VM 上で Windows 向け exe を作る）
# 使い方: ./build.sh [fdd|sc|all]   （既定: all）
#   fdd = framework-dependent 単一ファイル（要 .NET 8 Desktop Runtime + WebView2 Runtime）
#   sc  = self-contained 単一ファイル（ランタイム同梱）
set -e
cd "$(dirname "$0")"
DOTNET="${DOTNET:-$HOME/dotnet/dotnet}"
[ -x "$DOTNET" ] || DOTNET="dotnet"
MODE="${1:-all}"

publish() {
  kind="$1"; selfcontained="$2"
  echo "== publish: $kind (self-contained=$selfcontained) =="
  "$DOTNET" publish BitplaneRobotI.csproj -c Release -r win-x64 \
    --self-contained "$selfcontained" \
    -p:PublishSingleFile=true \
    -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:DebugType=None -p:DebugSymbols=false \
    -o "dist/$kind"
  # WebView2 パッケージ由来の XML ドキュメントは配布物に不要
  rm -f "dist/$kind"/*.xml
}

case "$MODE" in
  fdd) publish fdd false ;;
  sc)  publish sc true ;;
  all) publish fdd false; publish sc true ;;
  *) echo "unknown mode: $MODE" >&2; exit 1 ;;
esac
echo "done. outputs are in dist/"
