#!/usr/bin/env bash
# Linux 用の閉じた試験環境。公開サーバーや実際の電話回線は使用しない。
set -euo pipefail
cd "$(dirname "$0")/../.."
dotnet build OperatorRelay/OperatorRelay.csproj -c Release -warnaserror
dotnet build tools/operator-integration/OperatorIntegration.csproj -c Release -warnaserror
runner="$PWD/tools/operator-integration/bin/Release/net10.0/OperatorIntegration.dll"
relay="$PWD/OperatorRelay/bin/Release/net10.0/OperatorRelay.dll"
umask 077
scratch=$(mktemp -d)
children=()
cleanup() {
  for pid in "${children[@]}"; do kill "$pid" 2>/dev/null || true; done
  wait || true
  rm -rf -- "$scratch"
}
trap cleanup EXIT
cd "$scratch"
openssl req -newkey rsa:2048 -x509 -nodes -days 1 -subj '/CN=localhost' \
  -addext 'subjectAltName=IP:127.0.0.1,DNS:localhost' -keyout key.pem -out test.pem 2>/dev/null
export SSL_CERT_FILE="$scratch/test.pem"
export ASPNETCORE_Kestrel__Certificates__Default__Path="$scratch/test.pem"
export ASPNETCORE_Kestrel__Certificates__Default__KeyPath="$scratch/key.pem"
export ASPNETCORE_URLS=https://127.0.0.1:0
export Phone__OperatorRelayKey="$(openssl rand -base64 32)"
export Phone__OperatorRelayNode=0
export Phone__DistributedReceptionEnabled=true
export NO_PROXY=localhost,127.0.0.1
export no_proxy="$NO_PROXY"
wait_for_url() {
  for attempt in {1..200}; do
    if grep -q 'Now listening on: https://127.0.0.1:' "$1"; then
      sed -nE 's/.*Now listening on: https:\/\/127\.0\.0\.1:([0-9]+).*/wss:\/\/127.0.0.1:\1/p' "$1" | head -1
      return
    fi
    if ! kill -0 "$2" 2>/dev/null; then break; fi
    sleep 0.1
  done
  cat "$1" >&2
  exit 1
}
dotnet "$relay" > relay.log 2>&1 &
children+=("$!")
node=$(wait_for_url relay.log "$!")
export Phone__OperatorRelayUrls__0="$node/relay"
dotnet "$runner" browser > browser.log 2>&1 &
children+=("$!")
browser=$(wait_for_url browser.log "$!")
if ! timeout 75 dotnet "$runner" "$browser"; then
  cat browser.log relay.log >&2
  exit 1
fi
