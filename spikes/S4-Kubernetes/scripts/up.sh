#!/usr/bin/env bash
# Creates spike S4's kind cluster, installs KEDA, builds and loads the silo image, and deploys the spike.
# Uses its own kubeconfig (spikes/S4-Kubernetes/.kubeconfig), so it never changes your current kubectl context.
#   DOTNET    the dotnet command (default: dotnet)
#   KIND      the kind command (default: kind)
#   REBUILD   0 skips building the image (default: 1)
#   NUGET_CONFIG  a NuGet.config to restore with (default: the repository's)
set -euo pipefail
here=$(cd "$(dirname "$0")/.." && pwd)
cluster=${OAGENTS_S4_CLUSTER:-oagents-s4}
dotnet=${DOTNET:-dotnet}
kind=${KIND:-kind}
keda_version=2.21.1
export KUBECONFIG="$here/.kubeconfig"

if ! "$kind" get clusters 2>/dev/null | grep -qx "$cluster"; then
  "$kind" create cluster --name "$cluster" --config "$here/deploy/kind.yaml" --kubeconfig "$KUBECONFIG" --wait 180s
fi

kubectl apply --server-side --force-conflicts \
  -f "https://github.com/kedacore/keda/releases/download/v${keda_version}/keda-${keda_version}.yaml" >/dev/null

if [[ "${REBUILD:-1}" == "1" ]]; then
  # The image's architecture is the Docker daemon's, which kind's nodes share.
  arch=$(docker version --format '{{.Server.Arch}}')
  rid="linux-${arch/amd64/x64}"
  "$dotnet" restore "$here/Silo" -r "$rid" ${NUGET_CONFIG:+--configfile "$NUGET_CONFIG"}
  "$dotnet" publish "$here/Silo" -c Release -r "$rid" --no-restore -t:PublishContainer
fi
"$kind" load docker-image oagents-s4-silo:dev --name "$cluster"

kubectl apply -k "$here/deploy"
kubectl -n keda rollout status deploy/keda-operator --timeout 180s
kubectl -n monitoring rollout status deploy/prometheus --timeout 180s
kubectl -n monitoring rollout status deploy/otel-collector --timeout 180s
kubectl -n oagents rollout status deploy/redis --timeout 180s
kubectl -n oagents rollout restart deploy/silo >/dev/null
kubectl -n oagents rollout status deploy/silo --timeout 300s
echo "Spike S4 is up: http://localhost:30080 (silos), http://localhost:30090 (Prometheus); KUBECONFIG=$KUBECONFIG"
