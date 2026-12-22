#!/usr/bin/env bash
set +x
set -euo pipefail

script_directory="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
repository_root="$(cd -- "$script_directory/.." && pwd)"
cd "$repository_root"

if ! command -v docker >/dev/null 2>&1; then
    printf '%s\n' "Docker CLI is required to resolve the local Compose configuration." >&2
    exit 1
fi

if ! command -v dotnet >/dev/null 2>&1; then
    printf '%s\n' ".NET SDK is required to apply database migrations." >&2
    exit 1
fi

if ! compose_environment="$(docker compose config --environment 2>/dev/null)"; then
    printf '%s\n' \
        "Docker Compose could not resolve its environment. Set non-empty POSTGRES_DB, POSTGRES_USER, POSTGRES_PASSWORD, and POSTGRES_PORT values, and check other required Compose settings." >&2
    exit 1
fi

compose_value() {
    local variable_name="$1"
    printf '%s\n' "$compose_environment" | awk -v key="$variable_name" '
        {
            separator = index($0, "=")
            if (separator > 0 && substr($0, 1, separator - 1) == key) {
                print substr($0, separator + 1)
                found = 1
                exit
            }
        }
        END {
            if (!found) {
                exit 1
            }
        }
    '
}

for variable_name in POSTGRES_DB POSTGRES_USER POSTGRES_PASSWORD POSTGRES_PORT; do
    if ! variable_value="$(compose_value "$variable_name")" || [[ -z "$variable_value" ]]; then
        printf 'Required PostgreSQL setting %s is missing from the resolved Compose environment.\n' \
            "$variable_name" >&2
        exit 1
    fi
    export "$variable_name=$variable_value"
done
unset compose_environment

case "$POSTGRES_PORT" in
    *[!0-9]*|'')
        printf '%s\n' "POSTGRES_PORT must be an integer between 1 and 65535." >&2
        exit 1
        ;;
esac
if (( ${#POSTGRES_PORT} > 5 )); then
    printf '%s\n' "POSTGRES_PORT must be an integer between 1 and 65535." >&2
    exit 1
fi
port_number=$((10#$POSTGRES_PORT))
if (( port_number < 1 || port_number > 65535 )); then
    printf '%s\n' "POSTGRES_PORT must be an integer between 1 and 65535." >&2
    exit 1
fi

unset ConnectionStrings__FiscalDocuments

dotnet tool restore --tool-manifest .config/dotnet-tools.json
dotnet ef database update \
    --project src/FiscalDocuments.Infrastructure/FiscalDocuments.Infrastructure.csproj \
    --startup-project src/FiscalDocuments.Infrastructure/FiscalDocuments.Infrastructure.csproj
