#!/usr/bin/env bash
# Deletes the chaos test's kind cluster and its kubeconfig.
set -euo pipefail
here=$(cd "$(dirname "$0")/.." && pwd)
"${KIND:-kind}" delete cluster --name "${OAGENTS_CHAOS_CLUSTER:-oagents-chaos}" --kubeconfig "$here/.kubeconfig"
rm -f "$here/.kubeconfig"
