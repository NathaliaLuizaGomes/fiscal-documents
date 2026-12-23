# FiscalDocuments

API REST em ASP.NET Core para ingestão, preservação e processamento assíncrono de XMLs fiscais (NFe, CTe e NFS-e nacional). Os exemplos e fixtures do repositório usam dados sintéticos. A solução utiliza PostgreSQL, Entity Framework Core e RabbitMQ com Transactional Outbox/Inbox.

**Stack:** .NET 10, ASP.NET Core, MediatR 12.5, EF Core 10, PostgreSQL 17, RabbitMQ 4.4, Docker Compose, NUnit, Testcontainers e k6.

## Sumário

- [Quick Start com Docker Compose](#quick-start-com-docker-compose)
- [Funcionalidades e endpoints](#funcionalidades-e-endpoints)
- [Arquitetura](#arquitetura)
- [Estrutura dos projetos](#estrutura-dos-projetos)
- [Testes e validação](#testes-e-validação)
- [Limitações conhecidas](#limitações-conhecidas)
- [Documentação complementar e ADRs](#documentação-complementar-e-adrs)

## Quick Start com Docker Compose

Para iniciar a aplicação completa, são necessários Docker Engine/Desktop e Docker Compose. O host não precisa do SDK .NET, PostgreSQL, RabbitMQ ou Node.js. Este ambiente Compose é voltado a desenvolvimento e avaliação local, não a produção.

1. Na raiz do repositório, copie o exemplo de configuração sem sobrescrever um `.env` existente:

   **Bash (macOS/Linux):**

   ```bash
   if [ ! -e .env ]; then cp .env.example .env; fi
   ```

   **PowerShell:**

   ```powershell
   if (-not (Test-Path -LiteralPath .env)) {
       Copy-Item -LiteralPath .env.example -Destination .env
   }
   ```

2. Gere quatro valores aleatórios distintos e substitua os placeholders no `.env`: duas API Keys e as senhas do PostgreSQL e RabbitMQ. Cada API Key deve ser Base64 canônico de 32 bytes. Execute o gerador separadamente para cada valor:

   **Bash (macOS/Linux):**

   ```bash
   openssl rand -base64 32
   ```

   **PowerShell:**

   ```powershell
   [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
   ```

   Não compartilhe nem versione o `.env`; Compose e variáveis dos containers não substituem um secret manager.

3. Valide e inicie os serviços:

   ```text
   docker compose config --quiet
   docker compose up --build -d
   docker compose ps
   ```

   O serviço one-shot `migrations` aplica migrations pendentes antes da API e do Worker. Aguarde os serviços e health checks ficarem saudáveis. Não é necessário aplicar migrations manualmente no fluxo Compose.

4. Acesse os serviços pelos endereços padrão:

   | Serviço | Endereço |
   |---|---|
   | Interface Web | <http://127.0.0.1:5112/> |
   | Swagger | <http://127.0.0.1:5112/swagger> |
   | RabbitMQ Management | <http://127.0.0.1:15672/> |
   | Liveness | <http://127.0.0.1:5112/health/live> |
   | Readiness | <http://127.0.0.1:5112/health/ready> |

   Esses padrões correspondem a `API_PORT=5112` e `RABBITMQ_MANAGEMENT_PORT=15672` em `.env.example` e às publicações em loopback no `docker-compose.yml`. UI e Swagger estão disponíveis no Compose local, que usa `Development`; não são servidos em `Production`. Readiness verifica PostgreSQL e schema, não RabbitMQ.

   Para entrar no RabbitMQ Management, use o usuário e a senha definidos no `.env` (`RABBITMQ_USER` e `RABBITMQ_PASSWORD`); não há credenciais reais documentadas aqui. O virtual host padrão utilizado pela aplicação é `fiscaldocuments` (`RABBITMQ_VHOST`).

5. Envie um dos XMLs sintéticos usando a API Key operacional do `.env`:

   ```bash
   curl --fail-with-body -X POST 'http://127.0.0.1:5112/api/v1/fiscal-documents' \
     -H 'X-Api-Key: <operational-api-key>' \
     -F 'file=@samples/xml/nfe/nfe.xml;type=application/xml'
   ```

   XMLs de exemplo: `samples/xml/nfe/nfe.xml`, `samples/xml/cte/cte.xml` e `samples/xml/nfse/nfse-nacional.xml`. Em PowerShell, use `curl.exe`. O resumo é assíncrono; acompanhe `docker compose logs -f worker`.

### Acompanhar o processamento assíncrono

1. Abra o [RabbitMQ Management](http://127.0.0.1:15672/) e autentique-se com `RABBITMQ_USER` e `RABBITMQ_PASSWORD` do `.env`.
2. No menu, acesse **Queues and Streams**.
3. Localize as filas `fiscal.documents.ingested` e `fiscal.documents.rejected`, no virtual host `fiscaldocuments` (ou no valor configurado em `RABBITMQ_VHOST`).
4. Envie um XML sintético pela interface Web com a API Key operacional.
5. Observe as taxas/contadores de publicação, entrega ao consumidor e confirmação (ack) das mensagens. O processamento pode ser rápido; confira também as taxas de mensagens prontas e não confirmadas.

Uma fila de entrada vazia após o processamento é esperada quando o consumidor está funcionando corretamente. Isso, isoladamente, não comprova que o resumo fiscal foi persistido; para confirmar o resumo, verifique `fiscal_document_summaries` no PostgreSQL.

As portas padrão são configuráveis no `.env` por `API_PORT`, `POSTGRES_PORT`, `RABBITMQ_AMQP_PORT` e `RABBITMQ_MANAGEMENT_PORT`, todas publicadas em loopback. Se houver conflito, altere apenas a variável correspondente; não encerre outros processos. `docker compose stop` ou `docker compose down` preserva os volumes. `docker compose down -v` apaga os dados persistidos.

## Funcionalidades e endpoints

| Operação | Endpoint | Acesso |
|---|---|---|
| Ingerir XML fiscal | `POST /api/v1/fiscal-documents` | API Key operacional; `201` novo documento, `200` replay idempotente |
| Listar e filtrar | `GET /api/v1/fiscal-documents` | API Key operacional; paginação e filtros por data, identificador fiscal, UF e tipo |
| Consultar documento | `GET /api/v1/fiscal-documents/{id}` | API Key operacional; retorna ETag |
| Atualizar dados cadastrais | `PUT /api/v1/fiscal-documents/{id}` | API Key administrativa e `If-Match` |
| Excluir documento | `DELETE /api/v1/fiscal-documents/{id}` | API Key administrativa e `If-Match` |
| Health | `GET`/`HEAD /health/live`, `GET`/`HEAD /health/ready` | Anônimo |

A ingestão preserva os bytes originais e rejeita conteúdo com a mesma identidade fiscal e bytes diferentes. A atualização administrativa não altera XML, hash ou identidade fiscal. A listagem não retorna o XML; não há endpoint para baixá-lo ou consultar o resumo.

## Arquitetura

O Domain contém regras e invariantes; Application coordena os casos de uso com MediatR; Infrastructure implementa persistência, XML e mensageria. API e Worker são composition roots independentes.

```mermaid
flowchart LR
    Client[Cliente] --> API[ASP.NET Core API]
    API --> APP[Application]

    subgraph DB[PostgreSQL]
        DOC[(Documento e XML original)]
        OUTBOX[(Transactional Outbox)]
        INBOX[(Transactional Inbox)]
        SUMMARY[(Resumo fiscal)]
    end

    APP -->|mesma transação| DOC
    APP -->|mesma transação| OUTBOX
    OUTBOX --> DISP[Worker: Dispatcher]
    DISP -->|publicação confirmada| MQ[RabbitMQ]
    MQ --> CONSUMER[Worker: Consumer]
    CONSUMER -->|mesma transação| INBOX
    CONSUMER -->|mesma transação| SUMMARY
```

Documento, XML e evento Outbox são persistidos atomicamente. O Dispatcher publica fora da transação do banco; o Consumer grava Inbox e resumo antes de confirmar a mensagem. A entrega é at-least-once, não exactly-once; a Inbox torna o processamento idempotente. PostgreSQL foi escolhido por transações, constraints, índices e consistência relacional.

## Estrutura dos projetos

| Projeto | Responsabilidade |
|---|---|
| `FiscalDocuments.Domain` | Entidades, invariantes e tipos do domínio, sem dependências de infraestrutura |
| `FiscalDocuments.Application` | Casos de uso, Commands/Queries, validação e contratos |
| `FiscalDocuments.Infrastructure` | EF Core/Npgsql, migrations, processamento XML e RabbitMQ |
| `FiscalDocuments.Api` | Endpoints HTTP, autenticação e composição da API |
| `FiscalDocuments.Worker` | Dispatcher da Outbox e Consumer com Inbox |
| `FiscalDocuments.UnitTests` | Testes unitários NUnit |
| `FiscalDocuments.IntegrationTests` | Testes de integração NUnit, incluindo Testcontainers |
| `FiscalDocuments.ArchitectureTests` | Regras de dependência entre projetos |
| `FiscalDocuments.LoadTests` | Cenários k6 opcionais |

## Testes e validação

Resultados da validação Release registrada em 23/12/2026:

| Suíte | Resultado |
|---|---:|
| Unitários NUnit | 222 aprovados |
| Integração NUnit | 257 aprovados |
| Arquitetura NUnit | 4 aprovados |
| **Total** | **483 aprovados, zero falhas** |
| Teste explícito de exemplos curl | **1 aprovado**, executado separadamente |

O teste explícito não integra a execução padrão. Para executá-lo separadamente, são necessários Docker e `curl`:

```text
dotnet test tests/FiscalDocuments.IntegrationTests -c Release --filter "FullyQualifiedName~ReadmeCurlFlow_RunsAgainstRealKestrel"
```

Para restaurar, compilar e executar a suíte completa:

```text
dotnet restore FiscalDocuments.slnx
dotnet tool restore
dotnet build FiscalDocuments.slnx --configuration Release
dotnet test FiscalDocuments.slnx --configuration Release
```

Para executar a aplicação pela .NET CLI, instale o .NET SDK `10.0.405` definido em `global.json` e disponibilize PostgreSQL; o Worker também requer RabbitMQ quando Dispatcher ou Consumer estiver habilitado. Os testes de integração com PostgreSQL/RabbitMQ usam Docker e containers descartáveis. Para executar apenas os testes de arquitetura: `dotnet test tests/FiscalDocuments.ArchitectureTests --configuration Release`.

Os testes de carga k6 são opcionais, separados da suíte NUnit, e não devem ser confundidos com as medições de uma máquina de produção. Instruções e dados observados estão no [guia k6](tests/FiscalDocuments.LoadTests/README.md) e no [relatório de performance](docs/performance/load-test-report.md).

## Limitações conhecidas

- O processamento cobre subconjuntos de NFe 4.00, CTe 4.00 e NFS-e nacional 1.01. Não há validação fiscal integral de XSD, assinatura, autorização ou autenticidade. NFS-e municipal, DPS isolada e eventos não são suportados.
- As chaves de acesso NFe/CTe aceitas são limitadas a 44 dígitos ASCII; o perfil NFS-e exige prestador identificado. Os exemplos são sintéticos e não comprovam validade fiscal.
- Resumos são assíncronos e refletem o XML original. A mensageria é at-least-once, sem garantia exactly-once no transporte.
- API Keys são compartilhadas por perfil, não identificam operadores individuais. Esta configuração local não substitui HTTPS, gestão de segredos ou controles de produção.
- Não existe auditoria durável específica para exclusão.
- O relatório de carga registra variabilidade de latência: uma repetição moderada de consulta descartou 16 iterações e observou P95 de 516,88 ms e P99 de 2.908,79 ms; outra repetição observou P95 de 13,14 ms. A causa permanece indeterminada. Não se afirma que o comportamento foi corrigido; os resultados estão no [relatório](docs/performance/load-test-report.md).
- A execução foi validada em macOS ARM64; Windows e Linux são alvos de portabilidade, não ambientes testados nesta validação.

## Documentação complementar e ADRs

- [Guia detalhado da API e execução local](API_GUIDE.md)
- [Relatório de Release Readiness](docs/release-readiness.md)
- [Relatório de performance k6](docs/performance/load-test-report.md) e [instruções dos testes de carga](tests/FiscalDocuments.LoadTests/README.md)
- ADR 0001 — [modelo de domínio](docs/adr/0001-fiscal-document-domain-model.md)
- ADR 0002 — [casos de uso e contratos da Application](docs/adr/0002-application-use-cases-and-persistence-contracts.md)
- ADR 0003 — [PostgreSQL e modelagem EF Core](docs/adr/0003-postgresql-persistence-and-ef-core-modeling.md)
- ADR 0004 — [processamento seguro de XML fiscal](docs/adr/0004-secure-fiscal-xml-processing.md)
- ADR 0005 — [publicação confiável RabbitMQ](docs/adr/0005-rabbitmq-reliable-event-publishing.md)
- ADR 0006 — [Transactional Outbox](docs/adr/0006-transactional-outbox-dispatching.md)
- ADR 0007 — [consumo idempotente e Transactional Inbox](docs/adr/0007-idempotent-event-consumption-and-transactional-inbox.md)
- ADR 0008 — [contratos HTTP e erros](docs/adr/0008-http-api-contracts-and-error-handling.md)
- ADR 0009 — [Docker Compose e migrations](docs/adr/0009-containerized-execution-and-database-migrations.md)
