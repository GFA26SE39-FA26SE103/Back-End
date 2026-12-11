#!/usr/bin/env bash
set -Eeuo pipefail
repo=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
mkdir -p "$repo/.local/deploy-tests"
scratch=$(mktemp -d "$repo/.local/deploy-tests/main.XXXXXX")
scratch=$(cd "$scratch" && pwd -P)
[[ "$scratch" == "$repo/.local/deploy-tests/main."* ]] || exit 1
trap 'rm -rf -- "$scratch"' EXIT
mkdir "$scratch/bin"
export PATH="$scratch/bin:$PATH"

cat > "$scratch/bin/docker" <<'MOCK'
#!/usr/bin/env bash
set -eu
printf '%s\n' "$*" >> "$MOCK_CALLS"
case "$1" in
  image) printf '%s\n' sha256:previous ;;
  container) printf '%s\n' "sha256:${MOCK_RUNNING_ID:-previous}" ;;
  login) cat >/dev/null; touch "$DOCKER_CONFIG/config.json" ;;
  run) exit "${MOCK_IMAGE_FAIL:-0}" ;;
  compose)
    [[ "$2 $3 $4 $6 $8" == '--project-name capstone-backend-main --env-file -f --project-directory' ]]
    [[ -s "$7" ]]
    printf '%s\n' "$7" >> "$MOCK_COMPOSE_FILES"
    case "${10}" in
      config)
        [[ "${11} ${12}" == '--format json' ]]
        cat <<JSON
{"services":{"api":{"container_name":"capstone-backend-main","ports":[{"host_ip":"192.168.1.206","published":"5081","target":8080}],"environment":{"ASPNETCORE_ENVIRONMENT":"Production","Bootstrap__Enabled":"false","ConnectionStrings__SqlServer":"Server=capstone-sqlserver,1433;Database=${MOCK_DB:-FA26SE103};Password=test-secret"}}}}
JSON
        ;;
      pull)
        printf 'attempt\n' >> "$MOCK_PULLS"
        if [[ "${MOCK_PULL_FAIL_ONCE:-0}" == 1 && $(wc -l < "$MOCK_PULLS") == 1 ]]; then exit 1; fi
        exit "${MOCK_PULL_FAIL:-0}"
        ;;
      up)
        if [[ "${!#}" == redis ]]; then exit "${MOCK_REDIS_FAIL:-0}"; fi
        printf '%s\n' "$API_IMAGE" >> "$MOCK_UPS"
        if [[ "$API_IMAGE" == "$NEXT_IMAGE" ]]; then exit "${MOCK_NEW_FAIL:-0}"; fi
        exit "${MOCK_ROLLBACK_FAIL:-0}"
        ;;
      *) exit 98 ;;
    esac
    ;;
  *) exit 99 ;;
esac
MOCK
cat > "$scratch/bin/curl" <<'MOCK'
#!/usr/bin/env bash
if [[ "$API_IMAGE" == "$NEXT_IMAGE" ]]; then exit "${MOCK_READY_FAIL:-0}"; fi
exit 0
MOCK
printf '#!/usr/bin/env bash\nexit 0\n' > "$scratch/bin/flock"
printf '#!/usr/bin/env bash\nexit 0\n' > "$scratch/bin/sleep"
cat > "$scratch/bin/timeout" <<'MOCK'
#!/usr/bin/env bash
[[ "$1 $2" == '--signal=TERM --kill-after=10s' && "$3" -gt 0 && "$3" -le 1080 ]]
[[ "${MOCK_PULL_TIMEOUT:-0}" == 0 ]] || exit 124
shift 3
exec "$@"
MOCK
chmod +x "$scratch/bin/"*

export NEXT_IMAGE="ghcr.io/gfa26se39-fa26se103/back-end@sha256:$(printf 'a%.0s' {1..64})"
manual_image="capstone-backend-main:$(printf 'b%.0s' {1..40})-r1"
previous_digest="ghcr.io/gfa26se39-fa26se103/back-end@sha256:$(printf 'c%.0s' {1..64})"

prepare() {
  root="$scratch/$1"
  previous=$2
  release="$root/releases/101-1"
  mkdir -p "$release"
  sed "s|/opt/capstone/backend-main|$root|g" "$repo/deploy/main/deploy.sh" > "$release/deploy.sh"
  printf 'services: {}\n' > "$root/compose.yml"
  cp "$root/compose.yml" "$root/original-compose.yml"
  printf 'services: {next: {}}\n' > "$release/compose.yml"
  printf 'API_IMAGE=%s\nAPI_BIND_IP=192.168.1.206\nSQL_NETWORK=capstone_default\n' "$previous" > "$root/.env"
  cp "$root/.env" "$root/original.env"
  printf 'Jwt__Key=test-secret\n' > "$root/api.env"
  export MOCK_CALLS="$root/calls" MOCK_UPS="$root/ups" MOCK_COMPOSE_FILES="$root/compose-files"
  export MOCK_CLEANUP="$root/cleanup"
  export MOCK_PULLS="$root/pull-attempts"
  cat > "$release/cleanup-images.py" <<'MOCK'
import os, pathlib, sys
root = pathlib.Path(__file__).parents[2]
assert ('API_IMAGE=' + os.environ['NEXT_IMAGE']) in (root / '.env').read_text()
assert (root / 'compose.yml').read_text() == (pathlib.Path(__file__).parent / 'compose.yml').read_text()
pathlib.Path(os.environ['MOCK_CLEANUP']).write_text(' '.join(sys.argv[1:]))
sys.exit(int(os.environ.get('MOCK_CLEANUP_FAIL', '0')))
MOCK
  unset MOCK_RUNNING_ID MOCK_DB MOCK_PULL_FAIL MOCK_PULL_FAIL_ONCE MOCK_PULL_TIMEOUT MOCK_IMAGE_FAIL MOCK_NEW_FAIL MOCK_READY_FAIL MOCK_REDIS_FAIL MOCK_ROLLBACK_FAIL MOCK_CLEANUP_FAIL
}

deploy() {
  printf 'fake-registry-token' | bash "$release/deploy.sh" "$NEXT_IMAGE" example > "$root/output" 2>&1
}

expect_failure() {
  if deploy; then
    echo 'Expected deploy to fail' >&2
    exit 1
  fi
  cmp "$root/.env" "$root/original.env"
  cmp "$root/compose.yml" "$root/original-compose.yml"
  [[ ! -e "$MOCK_CLEANUP" ]]
}

check_cleanup() {
  [[ -z $(find "$root" -maxdepth 1 \( -name '.registry.*' -o -name '.env.next.*' -o -name '.compose.next.*' \) -print) ]]
  ! grep -Eq 'test-secret|fake-registry-token' "$root/output"
}

prepare adopt "$manual_image"
deploy
[[ $(sed -n 's/^API_IMAGE=//p' "$root/.env") == "$NEXT_IMAGE" ]]
[[ $(cat "$MOCK_UPS") == "$NEXT_IMAGE" ]]
[[ $(grep -E ' up .* (redis|api)$' "$MOCK_CALLS" | awk '{print $NF}') == $'redis\napi' ]]
grep -qx 'API_BIND_IP=192.168.1.206' "$root/.env"
grep -qx 'SQL_NETWORK=capstone_default' "$root/.env"
cmp "$root/compose.yml" "$release/compose.yml"
[[ $(sort -u "$MOCK_COMPOSE_FILES") == "$release/compose.yml" ]]
check_cleanup
grep -q -- '--apply --record main' "$MOCK_CLEANUP"
echo 'PASS: deploys with the release compose.yml and keeps it as the active configuration'

prepare cleanup-failure "$previous_digest"
export MOCK_CLEANUP_FAIL=1
deploy
grep -q 'WARNING: Main is ready' "$root/output"
[[ $(sed -n 's/^API_IMAGE=//p' "$root/.env") == "$NEXT_IMAGE" ]]
[[ $(wc -l < "$MOCK_UPS") == 1 ]]
check_cleanup
echo 'PASS: cleanup failure does not roll back a healthy Main release'

prepare rollout-rollback "$manual_image"
export MOCK_NEW_FAIL=1
expect_failure
[[ $(cat "$MOCK_UPS") == "$(printf '%s\n%s' "$NEXT_IMAGE" "$previous")" ]]
[[ $(tail -n 1 "$MOCK_COMPOSE_FILES") == "$root/compose.yml" ]]
check_cleanup
echo 'PASS: restores the previous image and compose when the new container is unhealthy'

prepare public-binding-rollback "$previous_digest"
export MOCK_READY_FAIL=1
expect_failure
[[ $(cat "$MOCK_UPS") == "$(printf '%s\n%s' "$NEXT_IMAGE" "$previous")" ]]
check_cleanup
echo 'PASS: restores the prior digest when the Main host endpoint fails'

prepare bad-rollback "$previous_digest"
export MOCK_NEW_FAIL=1 MOCK_ROLLBACK_FAIL=1
expect_failure
grep -q 'Rollback also failed' "$root/output"
check_cleanup
echo 'PASS: reports a failed rollback and keeps the previous image reference'

prepare pull-failure "$previous_digest"
export MOCK_PULL_FAIL=1
expect_failure
[[ ! -f "$MOCK_UPS" ]]
check_cleanup
echo 'PASS: failed image pull leaves the current container alone'

[[ $(wc -l < "$MOCK_PULLS") == 2 ]]
grep -q 'Image pull failed exit=1' "$root/output"
grep -q 'Image pull failed exit=1 elapsed=' "$root/output"

prepare transient-pull "$previous_digest"
export MOCK_PULL_FAIL_ONCE=1
deploy
[[ $(wc -l < "$MOCK_PULLS") == 2 ]]
grep -q 'Image pull finished elapsed=' "$root/output"
grep -q 'API rollout and readiness finished elapsed=' "$root/output"
grep -q 'Deployment finished exit=0 elapsed=' "$root/output"
check_cleanup
echo 'PASS: a transient pull retries once and logs pull, readiness and total timings'

prepare pull-timeout "$previous_digest"
export MOCK_PULL_TIMEOUT=1
expect_failure
[[ ! -e "$MOCK_PULLS" && ! -e "$MOCK_UPS" ]]
grep -q 'Image pull failed exit=124' "$root/output"
! grep -q 'retrying once' "$root/output"
check_cleanup
echo 'PASS: exhausted image-pull timeout does not retry or modify the running release'

prepare redis-failure "$previous_digest"
export MOCK_REDIS_FAIL=1
expect_failure
[[ ! -f "$MOCK_UPS" ]]
check_cleanup
echo 'PASS: failed Redis startup leaves the active API alone'

prepare unreadable-image "$previous_digest"
export MOCK_IMAGE_FAIL=1
expect_failure
[[ ! -f "$MOCK_UPS" ]]
check_cleanup
echo 'PASS: protects the running API from an image with inaccessible appsettings'

prepare wrong-database "$manual_image"
export MOCK_DB=FA26SE103_Dev
expect_failure
[[ ! -f "$MOCK_UPS" ]]
! grep -q '^login ' "$MOCK_CALLS"
check_cleanup
echo 'PASS: refuses to roll out a config pointing at the Dev database'

prepare image-drift "$manual_image"
export MOCK_RUNNING_ID=unexpected
expect_failure
[[ ! -f "$MOCK_UPS" ]]
! grep -q '^login ' "$MOCK_CALLS"
check_cleanup
echo 'PASS: refuses rollout if the active image differs from the rollback target'

prepare outside-release "$previous_digest"
cp "$release/deploy.sh" "$root/deploy.sh"
if printf 'fake-registry-token' | bash "$root/deploy.sh" "$NEXT_IMAGE" example > "$root/output" 2>&1; then
  echo 'Expected deploy outside a release to fail' >&2; exit 1
fi
cmp "$root/.env" "$root/original.env"
[[ ! -f "$MOCK_CALLS" ]]
echo 'PASS: refuses to run outside a numbered release directory'

prepare missing-release-compose "$previous_digest"
rm "$release/compose.yml"
expect_failure
[[ ! -f "$MOCK_CALLS" ]]
echo 'PASS: refuses to deploy without the release compose.yml'

prepare first-release "$previous_digest"
rm "$root/compose.yml"
export MOCK_NEW_FAIL=1
if deploy; then echo 'Expected deploy to fail' >&2; exit 1; fi
cmp "$root/.env" "$root/original.env"
[[ ! -e "$root/compose.yml" ]]
[[ $(tail -n 1 "$MOCK_COMPOSE_FILES") == "$release/compose.yml" ]]
check_cleanup
echo 'PASS: without an active compose, rollback reuses the release compose and records nothing'
