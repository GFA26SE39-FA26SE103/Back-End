#!/usr/bin/env bash
set -Eeuo pipefail
repo=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
mkdir -p "$repo/.local/deploy-tests"
scratch=$(mktemp -d "$repo/.local/deploy-tests/layers.XXXXXX")
trap 'rm -rf -- "$scratch"' EXIT
mkdir -p "$scratch/publish/runtimes/linux-x64/native" "$scratch/publish/assets"
printf 'application-v1' > "$scratch/publish/Supermarket.Api.dll"
printf 'domain-v1' > "$scratch/publish/Supermarket.Domain.dll"
printf 'symbols' > "$scratch/publish/Supermarket.Api.pdb"
printf '{"runtimeOptions":{}}' > "$scratch/publish/Supermarket.Api.runtimeconfig.json"
printf '{}' > "$scratch/publish/appsettings.json"
printf 'dependency' > "$scratch/publish/ThirdParty.dll"
printf 'native' > "$scratch/publish/runtimes/linux-x64/native/libthirdparty.so.1"
ln -s libthirdparty.so.1 "$scratch/publish/runtimes/linux-x64/native/libthirdparty.so"
printf 'content' > "$scratch/publish/assets/content.txt"
bash "$repo/deploy/split-publish.sh" "$scratch/publish" "$scratch/first"
[[ -f "$scratch/first/application/Supermarket.Api.dll" && -f "$scratch/first/application/appsettings.json" ]]
[[ ! -e "$scratch/first/dependencies/Supermarket.Api.dll" ]]
[[ -f "$scratch/first/dependencies/ThirdParty.dll" && -f "$scratch/first/dependencies/runtimes/linux-x64/native/libthirdparty.so.1" ]]
mkdir "$scratch/restored"
cp -a "$scratch/first/dependencies/." "$scratch/restored/"
cp -a "$scratch/first/application/." "$scratch/restored/"
diff -r "$scratch/publish" "$scratch/restored"
echo 'PASS: runtime files, configuration, native libraries and symlinks survive split/reassembly'

printf 'application-v2' > "$scratch/publish/Supermarket.Api.dll"
touch -t 202612111200 "$scratch/publish/ThirdParty.dll"
bash "$repo/deploy/split-publish.sh" "$scratch/publish" "$scratch/second"
tar -C "$scratch/first/dependencies" --sort=name -cf "$scratch/first.tar" .
tar -C "$scratch/second/dependencies" --sort=name -cf "$scratch/second.tar" .
cmp "$scratch/first.tar" "$scratch/second.tar"
! cmp -s "$scratch/first/application/Supermarket.Api.dll" "$scratch/second/application/Supermarket.Api.dll"
echo 'PASS: source-only edits and publish timestamps leave the dependency layer identical'

printf 'dependency-v2' > "$scratch/publish/ThirdParty.dll"
bash "$repo/deploy/split-publish.sh" "$scratch/publish" "$scratch/third"
! cmp -s "$scratch/first/dependencies/ThirdParty.dll" "$scratch/third/dependencies/ThirdParty.dll"
if bash "$repo/deploy/split-publish.sh" "$scratch/publish" "$scratch/first"; then exit 1; fi
[[ $(cat "$scratch/publish/Supermarket.Api.dll") == application-v2 ]]
echo 'PASS: dependency changes are included and an existing output is never overwritten'
