# Testes de carga locais

Os cenários k6 são opcionais, executados sob demanda e separados da suíte NUnit. Eles usam somente a imagem local `grafana/k6:2.4.0`; não exigem k6, Node.js, serviços Grafana ou dependências NuGet no host. A imagem tem manifests `linux/amd64` e `linux/arm64`; não fixe `--platform`.

O k6 está sob AGPL-3.0. Esta configuração executa a ferramenta localmente e não usa Grafana Cloud. Não há cota comercial de VUs ou duração no runner OSS; CPU, memória, Docker e o serviço testado são os limites práticos. O projeto não recebe uma licença por usar esta ferramenta.

## Pré-requisitos e segurança

- Docker Engine/Desktop com Docker Compose **2.24.0 ou posterior**, necessário para o tag Compose `!reset`.
- Recursos livres suficientes no daemon Docker. Confira `docker info` e `docker stats` antes e durante a execução. Containers do teste compartilham CPU e memória do daemon com os demais containers locais.
- Execute somente em um daemon autorizado. A configuração cria um projeto, rede, imagens e volumes exclusivos; isso isola estado, mas não garante isolamento rígido de recursos do host. Se não houver margem, não inicie a carga.

O override `compose.no-host-ports.yml` remove as portas publicadas pela composição principal. O k6 acessa a API pela rede exclusiva do projeto (`http://api:8080`), sem usar portas locais ocupadas. Use um nome aleatório no `-p`, um arquivo de ambiente temporário fora do repositório e credenciais sintéticas distintas. Nunca leia, sobrescreva ou passe o `.env` real. Não use os containers `fiscaldocuments` existentes, banco de desenvolvimento, `fiscaldocuments-demo`, `docker system prune` ou `docker volume prune`.

As amostras e campos gerados são exclusivamente sintéticos. O script mantém o layout XML mínimo das fixtures, produz chaves estruturais distintas aceitas pelas regras implementadas e varia IDs sintéticos, UF, datas e valores. Comentários XML inofensivos ajustam o tamanho dos corpos para 1 KiB, 16 KiB e 64 KiB; esses tamanhos testam transporte e leitura, não representam uma distribuição de produção. Nenhum XML, corpo de resposta, API Key ou identificador fiscal é escrito no relatório. As tags de URL dos relatórios são normalizadas para rotas estáticas.

## Criar o ambiente temporário

Execute na raiz do repositório. O arquivo de configuração de Compose contém credenciais aleatórias e deve permanecer no diretório temporário. Os valores de porta abaixo são apenas interpolação: o override remove todas as publicações no host.

**Bash (macOS/Linux):**

```bash
project="phase9-load-$(openssl rand -hex 4)"
work_dir="$(mktemp -d)"
chmod 700 "$work_dir"
operational_key="$(openssl rand -base64 32)"
administrative_key="$(openssl rand -base64 32)"
postgres_password="$(openssl rand -base64 32)"
rabbitmq_password="$(openssl rand -base64 32)"
mkdir -p "$work_dir/reports"

cat > "$work_dir/compose.env" <<EOF
API_PORT=5112
API_KEY_OPERATIONAL=$operational_key
API_KEY_ADMINISTRATIVE=$administrative_key
POSTGRES_DB=phase9load
POSTGRES_USER=phase9load
POSTGRES_PASSWORD=$postgres_password
POSTGRES_PORT=5432
RABBITMQ_USER=phase9load
RABBITMQ_PASSWORD=$rabbitmq_password
RABBITMQ_VHOST=phase9load
RABBITMQ_AMQP_PORT=5672
RABBITMQ_MANAGEMENT_PORT=15672
EOF

cat > "$work_dir/k6.env" <<EOF
BASE_URL=http://api:8080
OPERATIONAL_API_KEY=$operational_key
EOF
chmod 600 "$work_dir/compose.env" "$work_dir/k6.env"
unset operational_key administrative_key postgres_password rabbitmq_password
```

**PowerShell:**

```powershell
$project = "phase9-load-" + [Guid]::NewGuid().ToString("N").Substring(0, 8)
$workDir = Join-Path ([IO.Path]::GetTempPath()) $project
New-Item -ItemType Directory -Path $workDir | Out-Null
New-Item -ItemType Directory -Path (Join-Path $workDir "reports") | Out-Null

function New-SyntheticSecret {
    $bytes = New-Object byte[] 32
    $generator = [Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $generator.GetBytes($bytes)
    }
    finally {
        $generator.Dispose()
    }
    return [Convert]::ToBase64String($bytes)
}

$operationalKey = New-SyntheticSecret
$administrativeKey = New-SyntheticSecret
$postgresPassword = New-SyntheticSecret
$rabbitmqPassword = New-SyntheticSecret

@"
API_PORT=5112
API_KEY_OPERATIONAL=$operationalKey
API_KEY_ADMINISTRATIVE=$administrativeKey
POSTGRES_DB=phase9load
POSTGRES_USER=phase9load
POSTGRES_PASSWORD=$postgresPassword
POSTGRES_PORT=5432
RABBITMQ_USER=phase9load
RABBITMQ_PASSWORD=$rabbitmqPassword
RABBITMQ_VHOST=phase9load
RABBITMQ_AMQP_PORT=5672
RABBITMQ_MANAGEMENT_PORT=15672
"@ | Set-Content -Encoding ascii (Join-Path $workDir "compose.env")

@"
BASE_URL=http://api:8080
OPERATIONAL_API_KEY=$operationalKey
"@ | Set-Content -Encoding ascii (Join-Path $workDir "k6.env")

Remove-Variable operationalKey, administrativeKey, postgresPassword, rabbitmqPassword
```

Valide a composição e inicie somente o projeto descartável. O comando de configuração é silencioso para não exibir credenciais interpoladas:

```text
docker compose --project-name <project> --env-file <work-dir>/compose.env -f docker-compose.yml -f tests/FiscalDocuments.LoadTests/compose.no-host-ports.yml config --quiet
docker compose --project-name <project> --env-file <work-dir>/compose.env -f docker-compose.yml -f tests/FiscalDocuments.LoadTests/compose.no-host-ports.yml up --build --detach --wait --wait-timeout 180
```

Confirme que `migrations`, API, Worker, PostgreSQL e RabbitMQ pertencem ao nome do projeto escolhido e que API e dependências estão saudáveis. Não prossiga se a composição, migração ou health check falhar. O overlay foi validado para remover as portas publicadas; a rede e os volumes recebem o prefixo do projeto.

## Validar fixtures e preparar dados

O validador offline não faz requests:

```text
docker run --rm --network none --env-file <work-dir>/k6.env -v <repo>/tests/FiscalDocuments.LoadTests:/scripts:ro -v <repo>/samples/xml:/fixtures:ro grafana/k6:2.4.0 run --include-system-env-vars /scripts/validate-templates.js
```

Prepare o dataset fora do tempo medido. O limite do gerador é 1.000 documentos; cada upload deve retornar `201` e ter identidade distinta:

```text
docker run --rm --network <project>_default --env-file <work-dir>/k6.env -v <repo>/tests/FiscalDocuments.LoadTests:/scripts:ro -v <repo>/samples/xml:/fixtures:ro -v <work-dir>/reports:/reports grafana/k6:2.4.0 run --include-system-env-vars -e DOC_COUNT=1000 -e RUN_ID=seed --out csv=/reports/prepare-seed.csv /scripts/prepare.js
```

Substitua `<repo>` e `<work-dir>` por caminhos absolutos. Para Docker Desktop no PowerShell, use caminhos absolutos Windows nos volumes. Não habilite shell tracing ao criar ou usar credenciais.

Antes das medições de consulta, aguarde a drenagem usando o deadline de **5 minutos**. O script verifica Outbox sem eventos pendentes/terminais, filas RabbitMQ sem mensagens prontas/não confirmadas e contagens consistentes entre documentos, XML original, Outbox, Inbox e resumos:

**Bash:**

```bash
bash tests/FiscalDocuments.LoadTests/wait-for-drain.sh "$project" "$work_dir/compose.env"
```

**PowerShell:**

```powershell
pwsh -File tests/FiscalDocuments.LoadTests/wait-for-drain.ps1 -Project $project -EnvironmentFile (Join-Path $workDir "compose.env")
```

Se a drenagem não terminar em cinco minutos, não comece outra carga: registre o backlog, a falha observada e encerre a medição. O estado detalhado (contagens e distribuições sintéticas) pode ser consultado no banco descartável:

```bash
docker compose --project-name <project> --env-file <work-dir>/compose.env -f docker-compose.yml -f tests/FiscalDocuments.LoadTests/compose.no-host-ports.yml exec -T postgres psql -X -U phase9load -d phase9load -v ON_ERROR_STOP=1 < tests/FiscalDocuments.LoadTests/integrity.sql
```

Para avaliar filas manualmente:

```text
docker compose --project-name <project> --env-file <work-dir>/compose.env -f docker-compose.yml -f tests/FiscalDocuments.LoadTests/compose.no-host-ports.yml exec -T rabbitmq rabbitmqctl --quiet list_queues -p phase9load name messages_ready messages_unacknowledged
```

No PowerShell 7 ou posterior, o SQL pode ser enviado pela entrada padrão:

```powershell
Get-Content -Raw tests/FiscalDocuments.LoadTests/integrity.sql | docker compose --project-name $project --env-file (Join-Path $workDir "compose.env") -f docker-compose.yml -f tests/FiscalDocuments.LoadTests/compose.no-host-ports.yml exec -T postgres psql -X -U phase9load -d phase9load -v ON_ERROR_STOP=1
```

Durante os cenários A, B e F, inicie o amostrador de backlog em um terminal separado, antes do k6; encerre-o com `Ctrl+C` depois de `wait-for-drain`. Ele registra contagens a cada cinco segundos, então o máximo reportado é amostrado e pode não capturar picos mais curtos:

```bash
bash tests/FiscalDocuments.LoadTests/sample-backlog.sh "$project" "$work_dir/compose.env" "$work_dir/reports/backlog-ingest-1.csv"
```

```powershell
pwsh -File tests/FiscalDocuments.LoadTests/sample-backlog.ps1 -Project $project -EnvironmentFile (Join-Path $workDir "compose.env") -OutputFile (Join-Path $workDir "reports/backlog-ingest-1.csv")
```

## Executar cenários

Use um novo `RUN_ID` para cada arquivo de relatório. Incremente `RUN_NUMBER` em toda execução que ingere documentos novos, inclusive cenário misto, para que as identidades geradas não colidam no mesmo banco. O replay sempre usa os mesmos bytes sintéticos preparados. Cada iteração de carga gera uma request; smoke executa um request por operação.

O primeiro comando é o smoke obrigatório:

```text
docker run --rm --network <project>_default --env-file <work-dir>/k6.env -v <repo>/tests/FiscalDocuments.LoadTests:/scripts:ro -v <repo>/samples/xml:/fixtures:ro -v <work-dir>/reports:/reports grafana/k6:2.4.0 run --include-system-env-vars -e SCENARIO=smoke -e PROFILE=smoke -e RUN_NUMBER=10 -e RUN_ID=smoke --out csv=/reports/smoke.csv /scripts/load.js
```

Para os demais, mantenha a mesma configuração de `docker run` e altere os parâmetros:

| Cenário | `SCENARIO` | Comportamento |
|---|---|---|
| A — ingestão distinta | `ingest-new` | Espera `201` e UUID novo; `RUN_NUMBER` reservado a essa execução. |
| B — idempotência | `replay` | Espera `200` e o mesmo ID persistido; nenhuma nova Outbox/resumo. |
| C — detalhe | `detail` | IDs distribuídos deterministicamente pelo dataset, não apenas um ID. |
| D — paginação | `list` | `pageSize` 20/50/100 e páginas inicial, intermediária e profunda. |
| E — filtros | `filters` | Data, taxId, UF, tipo e combinação seletiva; status e formato da resposta validados. |
| F — misto | `mixed` | 40% detalhe, 25% lista, 20% filtros, 10% ingestão nova e 5% replay. É hipótese sintética, não perfil de produção. |

Perfis padrão: smoke (uma iteração); leve (1 iteração/s por 60 s); moderado (3/s por 120 s); elevado controlado (5/s por até 120 s, no máximo 10 VUs); fechado opcional (5 VUs, 60 s e 1 s de espera por iteração). Os perfis de taxa usam o modelo aberto `constant-arrival-rate`; o perfil fechado usa `constant-vus`. `RATE` não pode exceder 5/s, duração 120 s, `MAX_VUS`/`VUS` 10 e timeout 30 s. Execute o perfil elevado somente após revisão dos resultados moderados e nova checagem de recursos.

Exemplo de perfil moderado:

```text
docker run --rm --network <project>_default --env-file <work-dir>/k6.env -v <repo>/tests/FiscalDocuments.LoadTests:/scripts:ro -v <repo>/samples/xml:/fixtures:ro -v <work-dir>/reports:/reports grafana/k6:2.4.0 run --include-system-env-vars -e SCENARIO=detail -e PROFILE=moderate -e RUN_ID=detail-moderate-1 --out csv=/reports/detail-moderate-1.csv /scripts/load.js
```

Parâmetros configuráveis: `BASE_URL` (restrito a `api:8080` ou loopback), `OPERATIONAL_API_KEY`, `SCENARIO`, `PROFILE`, `RATE`, `DURATION_SECONDS`, `MAX_VUS`, `VUS`, `REQUEST_TIMEOUT_SECONDS`, `DOC_COUNT`, `EXPECTED_DOCS`, `RUN_ID` e `RUN_NUMBER`. Credenciais são lidas de arquivo temporário, não de argumentos visíveis no comando. Para cada execução, registre warm-up, duração, VUs, taxa oferecida, iterações descartadas e timeouts.

## Métricas, integridade e relatórios

Cada execução grava CSV de métricas temporais e JSON de resumo em `<work-dir>/reports`. Os relatórios incluem throughput, duração por operação (mediana/P50, P95 e P99), erros e status. Nenhum threshold de latência/RPS foi escolhido como meta de produção. Métricas customizadas excluem as chamadas de preparação e de enumeração no setup; elas podem aparecer nas métricas HTTP gerais do k6 e devem ser tratadas separadamente.

Após cada cenário, compare `integrity.sql` antes/depois. Para ingestão distinta, confira `201`, documentos, conteúdo original, eventos, publicação, Inbox e resumo após a drenagem. Para replay, confira `200`, ID original e contagens sem crescimento. Na carga mista, confira novos documentos e resultados por operação, sem usar apenas médias agregadas.

Execute `plans.sql` somente no banco descartável e após o dataset estar preparado. As consultas de leitura usam `EXPLAIN (ANALYZE, BUFFERS)`; a reserva da Outbox usa somente `EXPLAIN`, sem `ANALYZE`, pois é uma instrução mutável. Registre tipo de scan, linhas estimadas/reais, buffers, sort e custo de offsets. Um sequential scan não é defeito por si só; não altere índices/schema nesta fase.

Observe CPU/memória por serviço com `docker stats` e filas com `rabbitmqctl`. O amostrador de backlog registra a cada cinco segundos Outbox pendente/terminal, RabbitMQ ready/unacked, Inbox e resumos; seus máximos são amostrados, não garantias de pico absoluto. As amostras de CPU/memória também são locais e instantâneas; se não houver coleta contínua suficiente, não as descreva como média ou máximo. Registre versões das imagens, OS/arquitetura, recursos Docker, contagem/distribuição/tamanho do dataset e repetições. A consolidação manual sanitizada fica em `docs/performance/load-test-report.md`; não versione CSVs grandes, credenciais, XML ou IDs.

Interrompa o cenário em OOM/restart, memória do daemon acima de 80% por 30 s, taxa de erros acima de 5% por 30 s, ou backlog acima de 1.000 e ainda crescente. Uma execução com `dropped_iterations` não atingiu a taxa oferecida planejada: registre a perda e não aumente a carga. Se houver contenção com serviços preexistentes ou margem insuficiente, encerre somente o projeto descartável e solicite outro daemon/VM.

## Limitações e limpeza

As fixtures originais têm aproximadamente 0,5 KiB; comentários sintéticos nas faixas maiores exercitam transporte e limites de leitura, não layout fiscal completo ou distribuição real. Os resultados são de uma máquina local, não uma garantia de produção. O Worker consome serialmente com prefetch 1; configurações de concorrência, retries, topologia, índices e produção não são alteradas. At-least-once não significa exactly-once. O projeto não mede carga com dados reais.

Depois de salvar somente os resultados sanitizados necessários, confirme o nome/projeto e remova **apenas** seus containers, rede e volumes:

```text
docker compose --project-name <project> --env-file <work-dir>/compose.env -f docker-compose.yml -f tests/FiscalDocuments.LoadTests/compose.no-host-ports.yml down --volumes --remove-orphans
```

Confirme que os recursos com label `com.docker.compose.project=<project>` desapareceram. Não use comandos globais de prune. Apague os arquivos temporários `compose.env`, `k6.env` e relatórios brutos somente depois da conferência. Não use `down --volumes` no projeto de desenvolvimento nem em containers existentes.

No PowerShell, use o mesmo comando `docker compose ... down --volumes --remove-orphans` com `$project` e os caminhos de `$workDir`; confirme os recursos pelo label do projeto antes de remover arquivos temporários.
