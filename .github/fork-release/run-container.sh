#!/usr/bin/env bash
set -euo pipefail

workspace=$(git rev-parse --show-toplevel)
stage=${RELEASE_STAGE:?Set RELEASE_STAGE to an empty absolute directory}
[[ "$stage" == /* && -d "$stage" && -z "$(ls -A -- "$stage")" ]] || {
    echo "Expected an empty, absolute RELEASE_STAGE directory." >&2
    exit 1
}
[[ "$(uname -s)-$(uname -m)" == Linux-x86_64 ]] || {
    echo "Use a native Linux x64 runner with Docker." >&2
    exit 1
}

# Upstream's CentOS Stream 9 x64 source-build CI image, pinned by manifest.
image=mcr.microsoft.com/dotnet-buildtools/prereqs@sha256:c60ebb0c847a20943ef01fea0f929c431511dd6bbd31427062d3e39d0599b681
df -h "$workspace" "$stage"
available_kib=$(df -Pk "$workspace" | awk 'END {print $4}')
if (( available_kib < 64 * 1024 * 1024 )); then
    echo 'The checkout filesystem has less than 64 GiB free. For a full VMR build, select a larger Linux runner with NET8_VMR_RUNNER.' >&2
fi

# Give the container user a private, writable home; keep the checkout and
# release files owned by the runner user on persistent hosts.
build_home=$(mktemp -d)
trap 'rm -rf -- "$build_home"' EXIT
# The host UID can be absent from the source-build image's passwd database.
# .NET needs a private runtime directory for named mutexes in that case.
mkdir -m 700 "$build_home/runtime"
docker run --rm --init --platform linux/amd64 \
    --user "$(id -u):$(id -g)" \
    --mount "type=bind,source=$workspace,target=/vmr" \
    --mount "type=bind,source=$stage,target=/release-output" \
    --mount "type=bind,source=$build_home,target=/home/builder" \
    --env HOME=/home/builder --env XDG_RUNTIME_DIR=/home/builder/runtime --env RELEASE_STAGE=/release-output \
    --workdir /vmr "$image" bash .github/fork-release/build.sh
