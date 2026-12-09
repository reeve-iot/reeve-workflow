#!/usr/bin/env bash
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
image="${REEVE_AOT_POSTGRES_IMAGE:-postgres:18}"
rid="$(dotnet --info | sed -n 's/^ *RID: *//p' | head -n 1)"
out="$(mktemp -d)"
container="reeve-aot-fixture-$$"
password="$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')"

cleanup() {
  docker stop "$container" >/dev/null 2>&1 || true
  rm -rf "$out"
}
trap cleanup EXIT

docker run -d --rm --name "$container" -e POSTGRES_PASSWORD="$password" -p 127.0.0.1::5432 "$image" >/dev/null
until docker exec "$container" pg_isready -U postgres -h 127.0.0.1 >/dev/null 2>&1; do
  sleep 1
done
port="$(docker port "$container" 5432/tcp | head -n 1 | sed 's/.*://')"
export REEVE_AOT_POSTGRES="Host=127.0.0.1;Port=$port;Username=postgres;Password=$password;Database=postgres"

dotnet run --project "$here/AotConsumer" -c Release -p:PublishAot=false
dotnet publish "$here/AotConsumer" -c Release -r "$rid" -o "$out"
"$out/AotConsumer"
