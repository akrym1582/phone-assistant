#!/usr/bin/env bash
set -euo pipefail

demo=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
repo=$(cd -- "$demo/../.." && pwd)
output="$repo/.artifacts/admin-demo"
mode=cosmos

while (( $# )); do
    case "$1" in
        --disk) mode=disk; shift ;;
        --flatten-cosmos) mode=flatten; shift ;;
        --output)
            if (( $# < 2 )); then echo "--output に出力先を指定してください。" >&2; exit 2; fi
            output=$2
            shift 2
            ;;
        --help)
            echo "Usage: bash tools/admin-demo/run.sh [--disk | --flatten-cosmos] [--output DIRECTORY]"
            exit 0
            ;;
        *) echo "不明なオプション $1" >&2; exit 2 ;;
    esac
done

export PHONE_DEMO_APP_PORT=${PHONE_DEMO_APP_PORT:-17621}
export PHONE_DEMO_BLOB_PORT=${PHONE_DEMO_BLOB_PORT:-19000}
for port in "$PHONE_DEMO_APP_PORT" "$PHONE_DEMO_BLOB_PORT"; do
    if [[ ! "$port" =~ ^[1-9][0-9]{0,4}$ ]] || (( port > 65535 )); then
        echo "ポートは 1〜65535 の整数で指定してください。" >&2
        exit 2
    fi
done
if [[ "$PHONE_DEMO_APP_PORT" == "$PHONE_DEMO_BLOB_PORT" ]]; then
    echo "アプリと Azurite には異なるポートを指定してください。" >&2
    exit 2
fi

commands=(dotnet node npm curl openssl timeout)
if [[ "$mode" != disk ]]; then commands+=(docker); fi
if [[ "$mode" == flatten ]]; then commands+=(crane); fi
for command in "${commands[@]}"; do
    if ! command -v "$command" >/dev/null; then
        echo "必要なコマンドが見つかりません: $command" >&2
        exit 2
    fi
done

mkdir -p -- "$output"
output=$(cd -- "$output" && pwd)
work=$(mktemp -d "${TMPDIR:-/tmp}/phone-admin-demo.XXXXXXXX")
log="$work/logs"
mkdir -p -- "$log" "$work/screenshots" "$work/azurite" "$work/chrome/cache" "$work/chrome/config"
export PHONE_DEMO_WORK_DIRECTORY="$work"
export PHONE_DEMO_WEB_ROOT="$work/site/wwwroot"
export PHONE_DEMO_SCREENSHOTS="$work/screenshots"
export PHONE_DEMO_BROWSER=${PHONE_DEMO_BROWSER:-$(command -v chromium || command -v chromium-browser || true)}
unset PHONE_DEMO_COSMOS_PORT

container=""
app_pid=""
blob_pid=""
cleanup() {
    local result=$?
    trap - EXIT INT TERM
    for pid in "$app_pid" "$blob_pid"; do
        if [[ -n "$pid" ]]; then
            kill "$pid" 2>/dev/null || true
            wait "$pid" 2>/dev/null || true
        fi
    done
    if [[ -n "$container" ]]; then
        docker logs "$container" > "$log/cosmos.log" 2>&1 || true
        docker rm -f "$container" >/dev/null 2>&1 || true
    fi
    mkdir -p -- "$output/logs"
    cp -R -- "$log/." "$output/logs/"
    rm -rf -- "$work"
    if (( result != 0 )); then echo "実行に失敗しました。ログは $output/logs にあります。" >&2; fi
    exit "$result"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

echo "アプリと撮影用ホストをビルドしています。"
npm --prefix "$demo" ci > "$log/npm.log" 2>&1
(
    cd -- "$repo"
    dotnet publish PhoneAssistant/PhoneAssistant.csproj -c Release -o "$work/site"
    dotnet build tools/admin-demo/AdminDemo.csproj -c Release -p:OpenApiGenerateDocuments=false
) > "$log/build.log" 2>&1

if [[ "$mode" != disk ]]; then
    image=${PHONE_DEMO_COSMOS_IMAGE:-mcr.microsoft.com/cosmosdb/linux/azure-cosmos-emulator@sha256:2f6b341767e9fb963c06d104da68b10984b467990abc7a2149d5ae162d19046d}
    if [[ "$mode" == flatten ]]; then
        echo "Cosmos イメージを単一レイヤーにまとめています。"
        image_id=$(printf '%s' "$image" | openssl dgst -sha256 | awk '{print substr($NF, 1, 16)}')
        flat="phone-assistant-admin-demo-cosmos:$image_id"
        if ! docker image inspect "$flat" >/dev/null 2>&1; then
            crane config "$image" > "$work/cosmos-image.json"
            crane export "$image" - | node "$demo/import-cosmos.mjs" "$work/cosmos-image.json" "$flat" > "$log/cosmos-import.log" 2>&1
        fi
        image=$flat
    fi

    echo "Cosmos DB Emulator を起動しています。"
    container="phone-admin-demo-${work##*.}"
    docker run --detach --name "$container" --publish 127.0.0.1::8081 \
        -e ENABLE_EXPLORER=false -e ENABLE_TELEMETRY=false "$image" --protocol https > "$log/cosmos-start.log" 2>&1
    binding=$(docker port "$container" 8081/tcp)
    export PHONE_DEMO_COSMOS_PORT=${binding##*:}
    cosmos_url="https://localhost:$PHONE_DEMO_COSMOS_PORT/"
    ready=""
    for ((attempt = 0; attempt < 90; attempt++)); do
        if timeout 2 openssl s_client -connect "127.0.0.1:$PHONE_DEMO_COSMOS_PORT" -servername localhost \
            </dev/null 2>/dev/null | openssl x509 -out "$work/cosmos.pem" 2>/dev/null &&
            curl --noproxy '*' --cacert "$work/cosmos.pem" -fsS --max-time 2 "$cosmos_url" >/dev/null 2>&1; then
            ready=yes
            break
        fi
        if [[ $(docker inspect -f '{{.State.Running}}' "$container" 2>/dev/null) != true ]]; then break; fi
        sleep 1
    done
    if [[ -z "$ready" ]]; then echo "Cosmos が起動しませんでした。" >&2; exit 1; fi
fi

echo "Azurite と撮影用ホストを起動しています。"
(umask 077; openssl rand -base64 48 > "$work/azurite.key")
AZURITE_ACCOUNTS="phonefixture:$(cat "$work/azurite.key")" \
    "$demo/node_modules/.bin/azurite-blob" --silent --disableTelemetry --blobHost 127.0.0.1 --blobPort "$PHONE_DEMO_BLOB_PORT" \
    --location "$work/azurite" > "$log/azurite.log" 2>&1 &
blob_pid=$!

wait_for() {
    local pid=$1 file=$2 marker=$3 url=$4
    for ((attempt = 0; attempt < 45; attempt++)); do
        if ! kill -0 "$pid" 2>/dev/null; then return 1; fi
        if [[ -f "$file" ]] && grep -Fq "$marker" "$file" && curl --noproxy '*' -sS --max-time 2 -o /dev/null "$url"; then return 0; fi
        sleep 1
    done
    return 1
}

wait_for "$blob_pid" "$log/azurite.log" 'successfully listens' "http://127.0.0.1:$PHONE_DEMO_BLOB_PORT/" ||
    { echo "Azurite が起動しませんでした。" >&2; exit 1; }

dotnet "$demo/bin/Release/net10.0/AdminDemo.dll" > "$log/host.log" 2>&1 &
app_pid=$!
wait_for "$app_pid" "$log/host.log" 'Now listening on:' "http://127.0.0.1:$PHONE_DEMO_APP_PORT/api/identity" ||
    { echo "撮影用ホストが起動しませんでした。" >&2; exit 1; }

echo "画面を撮影し、録音再生と設定公開を確認しています。"
XDG_CACHE_HOME="$work/chrome/cache" XDG_CONFIG_HOME="$work/chrome/config" \
    timeout 180 node "$demo/capture.mjs" | tee "$log/browser.log"
cp -- "$work/screenshots/"*.png "$output/"
echo "画面を保存しました: $output"
