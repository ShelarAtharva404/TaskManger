#!/usr/bin/env bash
# ─────────────────────────────────────────────────────────────────────────────
# TaskManager Production Deploy Script
# Usage: ./scripts/deploy.sh <image-tag> <environment>
# ─────────────────────────────────────────────────────────────────────────────
set -euo pipefail

IMAGE_TAG="${1:?Usage: deploy.sh <image-tag> <environment>}"
ENVIRONMENT="${2:?Usage: deploy.sh <image-tag> <environment>}"
NAMESPACE="taskmanager${ENVIRONMENT == 'production' && echo '' || echo "-${ENVIRONMENT}"}"
RELEASE_NAME="taskmanager${ENVIRONMENT == 'production' && echo '' || echo "-${ENVIRONMENT}"}"

RED='\033[0;31m'; GREEN='\033[0;32m'; YELLOW='\033[1;33m'
NC='\033[0m'

log()   { echo -e "${GREEN}[$(date +'%H:%M:%S')] ✓${NC} $*"; }
warn()  { echo -e "${YELLOW}[$(date +'%H:%M:%S')] !${NC} $*"; }
error() { echo -e "${RED}[$(date +'%H:%M:%S')] ✗${NC} $*" >&2; }

REGISTRY="ghcr.io/${GITHUB_REPOSITORY_OWNER:-yourusername}"
IMAGE="${REGISTRY}/taskmanager-api:${IMAGE_TAG}"

log "Deploying ${IMAGE} to ${ENVIRONMENT}"

# ─── Pre-flight checks ────────────────────────────────────────────────────────
kubectl version --client --short || { error "kubectl not configured"; exit 1; }
kubectl cluster-info --request-timeout=5s || { error "Cannot reach cluster"; exit 1; }

# ─── Create namespace if needed ──────────────────────────────────────────────
kubectl create namespace "$NAMESPACE" --dry-run=client -o yaml | kubectl apply -f -

# ─── Deploy ──────────────────────────────────────────────────────────────────
log "Running Helm upgrade..."
helm upgrade --install "$RELEASE_NAME" ./infra/helm/taskmanager \
    --namespace "$NAMESPACE" \
    --set "image.repository=${REGISTRY}/taskmanager-api" \
    --set "image.tag=${IMAGE_TAG}" \
    --set "env=${ENVIRONMENT}" \
    --values "infra/helm/taskmanager/values.yaml" \
    --values "infra/helm/taskmanager/values-${ENVIRONMENT}.yaml" \
    --timeout 10m \
    --atomic \
    --wait \
    --wait-for-jobs

# ─── Verify rollout ───────────────────────────────────────────────────────────
log "Verifying rollout..."
kubectl rollout status \
    "deployment/${RELEASE_NAME}" \
    --namespace "$NAMESPACE" \
    --timeout=10m

# ─── Smoke test ───────────────────────────────────────────────────────────────
log "Running smoke tests..."
INGRESS_IP=$(kubectl get svc -n ingress-nginx ingress-nginx-controller \
    -o jsonpath='{.status.loadBalancer.ingress[0].ip}' 2>/dev/null || echo "")

if [ -n "$INGRESS_IP" ]; then
    HTTP_CODE=$(curl -s -o /dev/null -w "%{http_code}" \
        "http://${INGRESS_IP}/health/live" \
        -H "Host: taskmanager.yourdomain.com" || echo "000")

    if [ "$HTTP_CODE" = "200" ]; then
        log "Smoke test passed (HTTP ${HTTP_CODE})"
    else
        error "Smoke test failed (HTTP ${HTTP_CODE})"
        warn "Rolling back..."
        helm rollback "$RELEASE_NAME" --namespace "$NAMESPACE"
        exit 1
    fi
fi

# ─── Post-deploy info ─────────────────────────────────────────────────────────
log "Deployment successful!"
echo ""
kubectl get pods -n "$NAMESPACE" -l "app.kubernetes.io/name=taskmanager" \
    --sort-by='.status.startTime'
echo ""
log "Image: ${IMAGE}"
log "Namespace: ${NAMESPACE}"
log "Release: ${RELEASE_NAME}"
