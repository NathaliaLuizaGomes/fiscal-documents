$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repositoryRoot = Split-Path -Parent $PSScriptRoot
Set-Location -LiteralPath $repositoryRoot

if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
    [Console]::Error.WriteLine('Docker CLI is required to resolve the local Compose configuration.')
    exit 1
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    [Console]::Error.WriteLine('.NET SDK is required to apply database migrations.')
    exit 1
}

$composeEnvironment = & docker compose config --environment 2>$null
if ($LASTEXITCODE -ne 0) {
    [Console]::Error.WriteLine('Docker Compose could not resolve its environment. Set non-empty POSTGRES_DB, POSTGRES_USER, POSTGRES_PASSWORD, and POSTGRES_PORT values, and check other required Compose settings.')
    exit 1
}

$requiredVariables = @('POSTGRES_DB', 'POSTGRES_USER', 'POSTGRES_PASSWORD', 'POSTGRES_PORT')
$resolvedValues = @{}
foreach ($line in $composeEnvironment) {
    $separator = $line.IndexOf('=')
    if ($separator -gt 0) {
        $name = $line.Substring(0, $separator)
        if ($requiredVariables -contains $name) {
            $resolvedValues[$name] = $line.Substring($separator + 1)
        }
    }
}
$composeEnvironment = $null

foreach ($name in $requiredVariables) {
    if (-not $resolvedValues.ContainsKey($name) -or [string]::IsNullOrWhiteSpace($resolvedValues[$name])) {
        [Console]::Error.WriteLine("Required PostgreSQL setting $name is missing from the resolved Compose environment.")
        exit 1
    }
    Set-Item -Path "Env:$name" -Value $resolvedValues[$name]
}

$port = 0
if (
    $resolvedValues['POSTGRES_PORT'] -notmatch '^[0-9]+$' -or
    -not [int]::TryParse($resolvedValues['POSTGRES_PORT'], [ref]$port) -or
    $port -lt 1 -or
    $port -gt 65535
) {
    [Console]::Error.WriteLine('POSTGRES_PORT must be an integer between 1 and 65535.')
    exit 1
}

Remove-Item -Path Env:ConnectionStrings__FiscalDocuments -ErrorAction SilentlyContinue

& dotnet tool restore --tool-manifest .config/dotnet-tools.json
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

& dotnet ef database update `
    --project src/FiscalDocuments.Infrastructure/FiscalDocuments.Infrastructure.csproj `
    --startup-project src/FiscalDocuments.Infrastructure/FiscalDocuments.Infrastructure.csproj
exit $LASTEXITCODE
