#!/usr/bin/env bash
# ─────────────────────────────────────────────────────────────────────────────
# TaskManager DevOps Setup Script
# Usage: ./scripts/setup.sh [dev|staging|production]
# ─────────────────────────────────────────────────────────────────────────────
set -euo pipefail

ENVIRONMENT="${1:-dev}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(dirname "$SCRIPT_DIR")"

RED='\033[0;31m'; GREEN='\033[0;32m'; YELLOW='\033[1;33m'
BLUE='\033[0;34m'; NC='\033[0m'

log()     { echo -e "${GREEN}[✓]${NC} $*"; }
warn()    { echo -e "${YELLOW}[!]${NC} $*"; }
error()   { echo -e "${RED}[✗]${NC} $*" >&2; exit 1; }
section() { echo -e "\n${BLUE}══ $* ══${NC}"; }

# ─── Prerequisites check ──────────────────────────────────────────────────────
section "Checking prerequisites"
check_tool() {
    command -v "$1" &>/dev/null || error "$1 is required but not installed"
    log "$1 found: $(command -v "$1")"
}
check_tool docker
check_tool docker-compose
check_tool dotnet
check_tool git

if [ "$ENVIRONMENT" != "dev" ]; then
    check_tool kubectl
    check_tool helm
    check_tool terraform
fi

# ─── .env setup ───────────────────────────────────────────────────────────────
section "Environment configuration"
ENV_FILE="$ROOT_DIR/.env"
if [ ! -f "$ENV_FILE" ]; then
    warn ".env file not found, creating from template..."
    cat > "$ENV_FILE" << 'EOF'
# MongoDB Atlas
MONGODB_URI=mongodb+srv://<username>:<password>@<cluster>.mongodb.net/?retryWrites=true&w=majority
MONGODB_DATABASE=taskmanager_dev

# JWT
JWT_SECRET=REPLACE-WITH-64-CHAR-MINIMUM-SECURE-RANDOM-STRING-GENERATED-WITH-OPENSSL

# Grafana
GRAFANA_USER=admin
GRAFANA_PASSWORD=ChangeMe!123

# Redis
REDIS_PASSWORD=redis_secure_password
EOF
    warn "Please edit .env with your actual values before continuing"
    warn "Generate JWT secret: openssl rand -base64 64"
    exit 1
fi
log ".env file found"

# ─── Build application ────────────────────────────────────────────────────────
section "Building application"
dotnet restore "$ROOT_DIR/src/TaskManagerApp/TaskManagerApp.csproj"
dotnet build "$ROOT_DIR/src/TaskManagerApp/TaskManagerApp.csproj" \
    --configuration Release --no-restore
log "Build successful"

# ─── Run tests ────────────────────────────────────────────────────────────────
section "Running tests"
dotnet test "$ROOT_DIR/tests/TaskManagerApp.Tests/TaskManagerApp.Tests.csproj" \
    --configuration Release --no-restore \
    --logger "console;verbosity=minimal"
log "All tests passed"

# ─── Docker setup ─────────────────────────────────────────────────────────────
section "Starting Docker services"
cd "$ROOT_DIR"
docker-compose pull --quiet
docker-compose up -d --build

# ─── Wait for services ────────────────────────────────────────────────────────
section "Waiting for services to be healthy"
wait_for_health() {
    local url="$1"
    local service="$2"
    local max_attempts=30
    for i in $(seq 1 $max_attempts); do
        if curl -sf "$url" &>/dev/null; then
            log "$service is healthy"
            return 0
        fi
        echo -n "."
        sleep 2
    done
    error "$service failed to become healthy after $((max_attempts * 2))s"
}

wait_for_health "http://localhost:8080/health/live"  "TaskManager API"
wait_for_health "http://localhost:9090/-/healthy"    "Prometheus"
wait_for_health "http://localhost:3001/api/health"   "Grafana"

# ─── Summary ──────────────────────────────────────────────────────────────────
section "Setup Complete! 🚀"
echo ""
echo -e "  ${GREEN}API:${NC}          http://localhost:8080"
echo -e "  ${GREEN}Swagger UI:${NC}   http://localhost:8080/swagger"
echo -e "  ${GREEN}Health:${NC}       http://localhost:8080/health"
echo -e "  ${GREEN}Metrics:${NC}      http://localhost:8080/metrics"
echo -e "  ${GREEN}Prometheus:${NC}   http://localhost:9090"
echo -e "  ${GREEN}Grafana:${NC}      http://localhost:3001  (admin/admin)"
echo -e "  ${GREEN}Alertmanager:${NC} http://localhost:9093"
echo -e "  ${GREEN}Seq Logs:${NC}     http://localhost:5342"
echo ""
echo -e "  ${YELLOW}Demo credentials:${NC}"
echo -e "    Admin: admin@taskmanager.com / Admin@1234!"
echo -e "    User:  demo@taskmanager.com  / Demo@1234!"
echo ""
