#!/usr/bin/env bash
# Deletes spike S4's kind cluster and its kubeconfig.
set -euo pipefail
here=$(cd "$(dirname "$0")/.." && pwd)
"${KIND:-kind}" delete cluster --name "${OAGENTS_S4_CLUSTER:-oagents-s4}" --kubeconfig "$here/.kubeconfig"
rm -f "$here/.kubeconfig"
