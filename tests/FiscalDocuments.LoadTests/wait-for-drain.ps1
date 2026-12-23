param(
    [Parameter(Mandatory = $true)]
    [string] $Project,

    [Parameter(Mandatory = $true)]
    [string] $EnvironmentFile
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
SELECT (
    (SELECT count(*) FROM fiscal_documents) > 0
    AND (SELECT count(*) FROM fiscal_documents) = (SELECT count(*) FROM fiscal_document_contents)
    AND (SELECT count(*) FROM fiscal_documents) = (SELECT count(*) FROM outbox_messages)
    AND (SELECT count(*) FROM fiscal_documents) = (SELECT count(*) FROM fiscal_document_inbox)
    AND (SELECT count(*) FROM fiscal_documents) = (SELECT count(*) FROM fiscal_document_summaries)
    AND NOT EXISTS (
        SELECT 1 FROM outbox_messages
        WHERE processed_at_utc_ticks IS NULL OR terminal_at_utc_ticks IS NOT NULL
    )
);
"@
$deadline = [DateTime]::UtcNow.AddSeconds(300)
$timer = [Diagnostics.Stopwatch]::StartNew()

while ([DateTime]::UtcNow -lt $deadline) {
    $databaseState = & docker compose @composeFiles exec -T postgres `
        psql -X -U phase9load -d phase9load -A -t -v ON_ERROR_STOP=1 -c $databaseQuery
    if ($LASTEXITCODE -ne 0) {
        throw "PostgreSQL drain check failed."
    }

    $queueOutput = & docker compose @composeFiles exec -T rabbitmq `
        rabbitmqctl --quiet list_queues -p phase9load messages_ready messages_unacknowledged
    if ($LASTEXITCODE -ne 0) {
        throw "RabbitMQ drain check failed."
    }

    $ready = 0
    $unacked = 0
    foreach ($line in $queueOutput) {
        if ("$line" -match "^\s*(\d+)\s+(\d+)\s*$") {
            $ready += [int]$Matches[1]
            $unacked += [int]$Matches[2]
        }
    }

    if (($databaseState -join "").Trim() -eq "t" -and $ready -eq 0 -and $unacked -eq 0) {
        $timer.Stop()
        Write-Output "Drain complete after $([math]::Floor($timer.Elapsed.TotalSeconds)) seconds: database effects are consistent; RabbitMQ ready/unacked counts are zero."
        exit 0
    }

    Start-Sleep -Seconds 2
}

throw "Drain deadline exceeded after 300 seconds; inspect the disposable project backlog."
