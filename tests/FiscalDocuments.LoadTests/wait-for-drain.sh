#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 2 ]]; then
    printf 'Usage: %s <phase9-project-name> <temporary-compose-env-file>\n' "$0" >&2
    exit 2
fi

project="$1"
environment_file="$2"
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

database_query="SELECT (
    (SELECT count(*) FROM fiscal_documents) > 0
    AND (SELECT count(*) FROM fiscal_documents) = (SELECT count(*) FROM fiscal_document_contents)
    AND (SELECT count(*) FROM fiscal_documents) = (SELECT count(*) FROM outbox_messages)
    AND (SELECT count(*) FROM fiscal_documents) = (SELECT count(*) FROM fiscal_document_inbox)
    AND (SELECT count(*) FROM fiscal_documents) = (SELECT count(*) FROM fiscal_document_summaries)
    AND NOT EXISTS (
        SELECT 1 FROM outbox_messages
        WHERE processed_at_utc_ticks IS NULL OR terminal_at_utc_ticks IS NOT NULL
    )
);"
deadline=$((SECONDS + 300))
started_at=$SECONDS

while (( SECONDS < deadline )); do
    database_drained="$(compose exec --no-TTY postgres \
        psql -X -U phase9load -d phase9load -A -t -v ON_ERROR_STOP=1 -c "$database_query")"
    queue_counts="$(compose exec --no-TTY rabbitmq \
        rabbitmqctl --quiet list_queues -p phase9load messages_ready messages_unacknowledged \
        | awk 'NF >= 2 { ready += $1; unacked += $2 } END { printf "%d %d", ready, unacked }')"

    if [[ "$database_drained" == "t" && "$queue_counts" == "0 0" ]]; then
        printf 'Drain complete after %d seconds: database effects are consistent; RabbitMQ ready/unacked counts are zero.\n' \
            "$((SECONDS - started_at))"
        exit 0
    fi

    sleep 2
done

printf 'Drain deadline exceeded after 300 seconds; inspect the disposable project backlog.\n' >&2
exit 1
