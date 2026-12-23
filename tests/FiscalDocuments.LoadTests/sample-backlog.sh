#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 3 ]]; then
    printf 'Usage: %s <phase9-project-name> <temporary-compose-env-file> <csv-output-path>\n' "$0" >&2
    exit 2
fi

project="$1"
environment_file="$2"
output_file="$3"
if [[ ! "$project" =~ ^phase9-load-[a-z0-9-]+$ || ! -f "$environment_file" ]]; then
    printf 'Expected a phase9-load-* project and an existing temporary env file.\n' >&2
    exit 2
fi

compose() {
    docker compose \
        --project-name "$project" \
        --env-file "$environment_file" \
        --file docker-compose.yml \
        --file tests/FiscalDocuments.LoadTests/compose.no-host-ports.yml \
        "$@"
}

database_query="SELECT
    (SELECT count(*) FROM outbox_messages
        WHERE processed_at_utc_ticks IS NULL AND terminal_at_utc_ticks IS NULL),
    (SELECT count(*) FROM outbox_messages WHERE terminal_at_utc_ticks IS NOT NULL),
    (SELECT count(*) FROM fiscal_document_inbox),
    (SELECT count(*) FROM fiscal_document_summaries);"
printf 'timestamp_utc,outbox_pending,outbox_terminal,inbox_records,summaries,rabbit_ready,rabbit_unacked\n' > "$output_file"

while true; do
    sample_time="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    database_counts="$(compose exec --no-TTY postgres \
        psql -X -U phase9load -d phase9load -A -t -F, -v ON_ERROR_STOP=1 -c "$database_query")"
    queue_counts="$(compose exec --no-TTY rabbitmq \
        rabbitmqctl --quiet list_queues -p phase9load messages_ready messages_unacknowledged \
        | awk 'NF >= 2 { ready += $1; unacked += $2 } END { printf "%d,%d", ready, unacked }')"
    printf '%s,%s,%s\n' "$sample_time" "$database_counts" "$queue_counts" >> "$output_file"
    sleep 5
done
