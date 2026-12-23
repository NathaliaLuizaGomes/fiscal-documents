param(
    [Parameter(Mandatory = $true)]
    [string] $Project,

    [Parameter(Mandatory = $true)]
    [string] $EnvironmentFile,

    [Parameter(Mandatory = $true)]
    [string] $OutputFile
)

$ErrorActionPreference = "Stop"
if ($Project -notmatch "^phase9-load-[a-z0-9-]+$" -or -not (Test-Path -LiteralPath $EnvironmentFile)) {
    throw "Expected a phase9-load-* project and an existing temporary env file."
}

$composeFiles = @(
    "--project-name", $Project,
    "--env-file", $EnvironmentFile,
    "--file", "docker-compose.yml",
    "--file", "tests/FiscalDocuments.LoadTests/compose.no-host-ports.yml"
)
$databaseQuery = @"
SELECT
    (SELECT count(*) FROM outbox_messages
        WHERE processed_at_utc_ticks IS NULL AND terminal_at_utc_ticks IS NULL),
    (SELECT count(*) FROM outbox_messages WHERE terminal_at_utc_ticks IS NOT NULL),
    (SELECT count(*) FROM fiscal_document_inbox),
    (SELECT count(*) FROM fiscal_document_summaries);
"@
"timestamp_utc,outbox_pending,outbox_terminal,inbox_records,summaries,rabbit_ready,rabbit_unacked" |
    Set-Content -Encoding ascii -LiteralPath $OutputFile

while ($true) {
    $sampleTime = [DateTime]::UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
    $databaseCounts = & docker compose @composeFiles exec -T postgres `
        psql -X -U phase9load -d phase9load -A -t -F, -v ON_ERROR_STOP=1 -c $databaseQuery
    if ($LASTEXITCODE -ne 0) {
        throw "PostgreSQL backlog sampling failed."
    }

    $queueOutput = & docker compose @composeFiles exec -T rabbitmq `
        rabbitmqctl --quiet list_queues -p phase9load messages_ready messages_unacknowledged
    if ($LASTEXITCODE -ne 0) {
        throw "RabbitMQ backlog sampling failed."
    }

    $ready = 0
    $unacked = 0
    foreach ($line in $queueOutput) {
        if ("$line" -match "^\s*(\d+)\s+(\d+)\s*$") {
            $ready += [int]$Matches[1]
            $unacked += [int]$Matches[2]
        }
    }

    "$sampleTime,$(($databaseCounts -join '').Trim()),$ready,$unacked" |
        Add-Content -Encoding ascii -LiteralPath $OutputFile
    Start-Sleep -Seconds 5
}
