#!/usr/bin/env bash
# Keep unchanged third-party binaries in their own reusable runtime layer.
set -Eeuo pipefail
source_dir=${1:?Pass the published application directory}
target_dir=${2:?Pass a new layer directory}
[[ -d "$source_dir" && ! -e "$target_dir" ]] || {
  echo 'Expected an existing publish directory and a new output directory.' >&2
  exit 1
}
mkdir -p "$target_dir/dependencies" "$target_dir/application"
cp -a "$source_dir/." "$target_dir/application/"
while IFS= read -r -d '' file; do
  relative=${file#"$target_dir/application/"}
  mkdir -p "$target_dir/dependencies/$(dirname -- "$relative")"
  mv -- "$file" "$target_dir/dependencies/$relative"
done < <(find "$target_dir/application" -type f ! -name 'Supermarket.*' \
  \( -name '*.dll' -o -name '*.so' -o -name '*.so.*' -o -name '*.dylib' \) -print0)
# Publish timestamps must not change the otherwise identical dependency layer.
find "$target_dir/dependencies" -exec touch -h -d '@0' {} +
echo "Runtime layers: dependencies=$(du -sk "$target_dir/dependencies" | cut -f1)KiB application=$(du -sk "$target_dir/application" | cut -f1)KiB"
