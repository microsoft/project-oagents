#!/usr/bin/env bash
# Creates the chaos test's kind cluster, builds and loads the silo image, and deploys Redis and the silos.
# Uses its own kubeconfig (tests/Oagents.Chaos/.kubeconfig), so it never changes your current kubectl context.
#   DOTNET        the dotnet command (default: dotnet)
#   KIND          the kind command (default: kind)
#   REBUILD       0 skips building the image (default: 1)
#   NUGET_CONFIG  a NuGet.config to restore with (default: the repository's)
set -euo pipefail
here=$(cd "$(dirname "$0")/.." && pwd)
cluster=${OAGENTS_CHAOS_CLUSTER:-oagents-chaos}
dotnet=${DOTNET:-dotnet}
kind=${KIND:-kind}
export KUBECONFIG="$here/.kubeconfig"

if ! "$kind" get clusters 2>/dev/null | grep -qx "$cluster"; then
  "$kind" create cluster --name "$cluster" --config "$here/deploy/kind.yaml" --kubeconfig "$KUBECONFIG" --wait 180s
fi

if [[ "${REBUILD:-1}" == "1" ]]; then
  # The image's architecture is the Docker daemon's, which kind's nodes share.
  arch=$(docker version --format '{{.Server.Arch}}')
  rid="linux-${arch/amd64/x64}"
  "$dotnet" restore "$here/Silo" -r "$rid" ${NUGET_CONFIG:+--configfile "$NUGET_CONFIG"}
  "$dotnet" publish "$here/Silo" -c Release -r "$rid" --no-restore -t:PublishContainer
fi
"$kind" load docker-image oagents-chaos-silo:dev --name "$cluster"

kubectl apply -k "$here/deploy"
kubectl -n oagents rollout status deploy/redis --timeout 180s
kubectl -n oagents rollout restart deploy/silo >/dev/null
kubectl -n oagents rollout status deploy/silo --timeout 300s
echo "The chaos cluster is up: http://localhost:30180 (silos); KUBECONFIG=$KUBECONFIG"
