# Release Readiness — FiscalDocuments

Data da auditoria: 2026-12-23. Este documento distingue código e testes inspecionados, validações executadas nesta fase, verificações manuais relatadas pela responsável e limitações ainda aceitas. Não autoriza commit, push, mudança de visibilidade ou publicação.

## Parecer

**NO-GO para publicação pública neste momento; candidato tecnicamente pronto de forma condicional.** A auditoria do código e da documentação não encontrou bloqueio funcional novo. Antes de disponibilizar o repositório publicamente, a responsável deve revogar/substituir a API Key administrativa local considerada comprometida e decidir a mudança de visibilidade: a consulta GitHub feita nesta auditoria encontrou o repositório como **Private**. A visibilidade não foi alterada. O `.env` real não foi lido nem modificado.

O histórico Git foi pesquisado localmente por padrões conhecidos de credenciais e pela credencial local indicada, sem correspondências. Essa pesquisa não garante a ausência de todo segredo possível. `.env` e `.env.backup` não são rastreados e são cobertos pelas regras de ignore. `.dockerignore` foi atualizado para excluir também artefatos locais `.DS_Store` e `*.sln.DotSettings.user`; `.env` e `.env.*` já eram excluídos do contexto de build.

## Matriz de rastreabilidade do desafio

| Requisito | Implementação | Evidência | Estado e limites |
|---|---|---|---|
| API em ASP.NET Core | `src/FiscalDocuments.Api/Program.cs`; `FiscalDocumentsController.cs` | Build Release, testes HTTP/Kestrel e OpenAPI | Atendido. |
| Receber NFe, CTe e NFSe em XML | Estratégias em `src/FiscalDocuments.Infrastructure/Xml/Strategies/`; endpoint `POST /api/v1/fiscal-documents` | `PostgreSqlXmlIngestionTests`, `FiscalDocumentIngestionHttpTests`, `KestrelHttpEndToEndTests`; fixtures sintéticas em `samples/xml/` | Atendido nos perfis NFe 4.00, CTe 4.00 e NFS-e nacional 1.01. XML bem-formado e estrutura mínima são verificados; não há validação integral de XSD, assinatura ou autenticidade. |
| Persistência SQL e justificativa | EF Core/Npgsql, `FiscalDocumentsDbContext`, mapeamentos relacionais, migrations em `src/FiscalDocuments.Infrastructure/Persistence/` | [ADR 0003](adr/0003-postgresql-persistence-and-ef-core-modeling.md), Testcontainers PostgreSQL e `PostgreSqlIntegrityTests` | PostgreSQL escolhido por transações, constraints, índices e consistência relacional. Resultado não prova todas as cargas ou falhas físicas. |
| Publicar eventos RabbitMQ | `RabbitMqEventPublisher`, Outbox e `OutboxDispatcher` | `RabbitMqPublishingTests`, `OutboxRabbitMqDispatchTests`, `PostgreSqlOutboxDispatchTests`; ADRs 0005/0006 | Evento mínimo é publicado com publisher confirms. Confirmação de publicação não equivale a processamento pelo consumer. |
| Consumer executa ação útil | `RabbitMqFiscalDocumentConsumer` envia `ProcessFiscalDocumentIngestedCommand`; persiste resumo derivado do XML original | `RabbitMqFiscalDocumentConsumerTests` e fluxo end-to-end PostgreSQL/RabbitMQ | Atendido com Inbox transacional e resumo; mensagem para documento excluído é terminal e não o recria. |
| Listagem paginada e filtros | `GET /api/v1/fiscal-documents`; `FiscalDocumentReadStore` | `FiscalDocumentIngestionHttpTests`, `PostgreSqlReadTests` | Paginação e filtros por `issuedFrom`, `issuedBefore`, `taxId`, `stateCode` e `type` têm testes automatizados. Os filtros específicos não foram inspecionados manualmente na Fase 9.1. |
| Consulta individual | `GET /api/v1/fiscal-documents/{id}`, ETag forte | `FiscalDocumentIngestionHttpTests`, `KestrelHttpEndToEndTests` | Automatizado; consulta individual com ETag também foi relatada na homologação manual reduzida. |
| Atualização e exclusão | `PUT`/`DELETE /api/v1/fiscal-documents/{id}`, `If-Match`, policy administrativa e store transacional | `FiscalDocumentAdministrativeHttpTests`, `PostgreSqlAdministrativeTests`, `PostgreSqlDeletionTests` | Testes automatizados cobrem concorrência, ETag e auditoria. Manualmente foi relatado PUT `200`, ETag novo e `updatedAt`; exclusão, rejeição de ETag desatualizado e inspeção da auditoria não foram verificadas manualmente. |
| Performance, segurança e design REST | limites de upload, XML seguro, Problem Details, API Keys e políticas, cancelamento e paginação limitada | testes de API/Kestrel/XML; ADRs 0004/0008; [relatório k6](performance/load-test-report.md) | Requisito funcional coberto. Requer HTTPS, gestão de segredos e controles operacionais adicionais em produção. A Fase 9 foi aceita com ressalva de latência documentada; causa indeterminada, sem correção ou investigação adicional. |
| NUnit unitário e integração | `tests/FiscalDocuments.UnitTests` e `tests/FiscalDocuments.IntegrationTests` | Suíte Release: 483 aprovados (222 unitários, 257 integração e 4 arquitetura), zero falhas; teste HTTP `[Explicit]` executado separadamente e aprovado | Testcontainers executa cenários reais de PostgreSQL/RabbitMQ nos casos selecionados; os doubles não provam atomicidade real. O teste `[Explicit]` aparece como não executado na suíte padrão por desenho, não como falha. |
| Testes de arquitetura (opcional) | `tests/FiscalDocuments.ArchitectureTests` | Quatro testes aprovados na suíte e em execução direcionada | Atendido. |
| Tratamento de dados sensíveis | API Keys, logs sanitizados, XML original separado e eventos mínimos | testes de autenticação/logs, ADRs 0004/0008; `.env` não rastreado | Limitação: API Keys compartilhadas identificam perfil/cliente, não uma pessoa. A credencial administrativa local considerada comprometida ainda precisa ser rotacionada pela responsável. |
| Idempotência | Hash/identidade na ingestão e `eventId`/Inbox no consumo | `PostgreSqlIngestionTests`, `FiscalDocumentIngestionHttpTests`, testes RabbitMQ e fluxo manual reduzido relatado | Atendido nos cenários testados; entrega é at-least-once, não exactly-once. |
| Retentativas RabbitMQ | Backoff exponencial com jitter no Dispatcher e Consumer; quarentena para falhas permanentes | `OutboxDispatcherTests`, `OutboxRabbitMqDispatchTests`, `RabbitMqFiscalDocumentConsumerTests`; ADRs 0006/0007 | Atendido nos cenários exercitados. Falha persistente de quarentena pode bloquear uma instância com prefetch 1; não há garantia contra perda permanente do broker/disco. |
| Swagger/README | OpenAPI v1 em Development, documentação de execução e contratos | `ApiFoundationTests`, `ApiKeyAuthenticationTests`; este README e ADRs 0001–0009 | Atendido. |
| Testes de carga (opcional) | Harness k6 em `tests/FiscalDocuments.LoadTests/` | Execuções reais A–F e dados observados no relatório de performance | Atendido com ressalva aceita pela responsável; resultados locais não são SLO de produção. |
| Repositório público | Repositório GitHub `NathaliaLuizaGomes/fiscal-documents` | Estado consultado via GitHub CLI em 2026-12-23 | Ainda privado. Não alterar visibilidade sem autorização explícita. |

## Homologação manual da Fase 9.1

O escopo abaixo é **relatado pela responsável pelo projeto** e não foi reexecutado nesta auditoria:

- Compose completo inicializado, migrations executadas, PostgreSQL/RabbitMQ saudáveis e API/Worker ativos.
- Interface visual, API Key e Swagger funcionais.
- Upload de NFe, CTe e NFS-e; quatro uploads resultaram em três documentos, três conteúdos XML, três eventos Outbox, três Inbox e três resumos, preservando o ID no replay.
- Filas RabbitMQ sem mensagens pendentes ou em quarentena no momento da inspeção.
- Listagem, consulta individual com ETag e PUT administrativo `200` com ETag novo e `updatedAt` preenchido.

Não foram verificados manualmente filtros específicos, DELETE, rejeição de ETag obsoleto ou leitura da auditoria após atualização. A matriz aponta os testes automatizados correspondentes; não se presume execução manual desses casos. A homologação reduzida foi encerrada por decisão da responsável e não precisa ser retomada.

## Segurança e ação para a credencial exposta

O scanner somente leitura não encontrou `.env`, `.env.backup`, credenciais pesquisadas ou logs/relatórios brutos rastreados no HEAD. `.env` e `.env.backup` existem localmente e são ignorados; o `.env` real não foi aberto. Não foi feita reescrita de histórico. A busca histórica foi local e por padrões conhecidos, portanto não é uma garantia absoluta.

A cópia local de instruções do Copilot em `.github/copilot-instructions.md` não está rastreada; é excluída por `.git/info/exclude`, não aparece no clone limpo e `.github/` é excluído do contexto Docker. Ela não faz parte das alterações propostas nem da entrega do repositório.

A chave administrativa local que apareceu em capturas deve ser tratada como comprometida:

1. Gere uma nova API Key administrativa criptograficamente aleatória e distinta da operacional. Bash/macOS/Linux: `openssl rand -base64 32`. PowerShell: `[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))`.
2. Em editor local seguro, substitua `API_KEY_ADMINISTRATIVE` no `.env`; nunca cole a chave em issue, log, commit, relatório, linha de comando registrada ou captura. Não reutilize a chave antiga.
3. Atualize ou remova `.env.backup` para que não conserve a credencial comprometida. Não deixe cópias em diretórios de entrega.
4. Recrie somente a API Compose para carregar a nova configuração: `docker compose up -d --force-recreate api`. Confirme o acesso administrativo com a chave nova e rejeição da antiga sem registrá-las.

Esta auditoria não executou esses passos e não alterou arquivos de ambiente. Como os arquivos locais não aparecem no Git nem no histórico pesquisado, não há evidência que justifique reescrita do histórico.

## Execução do avaliador

O caminho principal não exige SDK .NET instalado no host: instale Docker Engine/Desktop e Compose, clone o repositório, copie `.env.example` para `.env` sem sobrescrever arquivos existentes e preencha as API Keys/senhas com valores aleatórios. Depois:

```text
docker compose config --quiet
docker compose up --build
docker compose ps
```

O serviço `migrations` executa migrations pendentes antes de API e Worker. Health checks são `/health/live` e `/health/ready`; este último verifica PostgreSQL/schema, não RabbitMQ. Interface e Swagger: `http://127.0.0.1:5112/` e `http://127.0.0.1:5112/swagger`. XMLs sintéticos: `samples/xml/nfe/nfe.xml`, `samples/xml/cte/cte.xml` e `samples/xml/nfse/nfse-nacional.xml`. O README contém requests HTTP, configuração de portas e troubleshooting. Se uma porta padrão estiver ocupada, ajuste somente a variável correspondente no `.env`; não pare outro processo para liberá-la.

`docker compose stop` ou `docker compose down` encerra preservando named volumes. Reinicie com `docker compose up -d`; a persistência permanece nos volumes. `docker compose down -v` apaga os dados e só deve ser usado se isso for intencional.

Para a suíte convencional com SDK .NET 10:

```text
dotnet restore FiscalDocuments.slnx
dotnet tool restore
dotnet build FiscalDocuments.slnx --configuration Release
dotnet test FiscalDocuments.slnx --configuration Release
dotnet test tests/FiscalDocuments.ArchitectureTests --configuration Release
dotnet format FiscalDocuments.slnx --verify-no-changes
dotnet list package --vulnerable --include-transitive
dotnet ef migrations has-pending-model-changes --project src/FiscalDocuments.Infrastructure --startup-project src/FiscalDocuments.Infrastructure
```

Os testes NUnit PostgreSQL/RabbitMQ usam Docker e containers descartáveis; a suíte não ignora falhas se Docker estiver indisponível. Testes de carga são opcionais, executados explicitamente conforme `tests/FiscalDocuments.LoadTests/README.md`, e não fazem parte de `dotnet test`.

## Validação em clone limpo e verificações desta fase

A validação foi feita em clone temporário do HEAD inicial (`953562847bf8f6f2a6b49ba1e533f2b1fe2a2934`), com as alterações candidatas desta fase sobrepostas; portanto, não representa um HEAD publicado. O clone usou `.env` próprio, chaves e senhas sintéticas, nome Compose exclusivo, portas dinâmicas e volumes descartáveis. Não usou `.env` real, banco, containers, volumes ou credenciais da homologação. O daemon Docker Linux ARM64 tinha 8 CPUs e aproximadamente 4,1 GB de memória; não foi necessário interromper os serviços preexistentes.

- Build das imagens de migrations, API e Worker, startup do Compose, migration one-shot e health checks concluídos.
- Upload sintético de NFe, CTe e NFS-e retornou `201`; reenvio idêntico retornou `200` com o ID original. Foram observados três documentos/conteúdos, três eventos Outbox publicados, três entradas Inbox e três resumos. As filas estavam sem mensagens pendentes ou em quarentena.
- Interface visual, Swagger, health checks, autenticação anônima rejeitada, listagem, detalhe e ETag foram verificados.
- API e Worker reiniciados sem perda dos dados; adicionalmente, um cenário isolado confirmou persistência após `docker compose down` seguido de `up` sem `-v`: o volume nomeado foi reutilizado, o documento voltou a responder `200` e documento, conteúdo, Outbox, Inbox e resumo permaneceram presentes.
- O teste de persistência completa usou uma ingestão sintética e verificou contagens `1|1|1|1|1|1|0` antes/depois (documento, conteúdo, Outbox, Outbox processada, Inbox, resumo e mensagens Outbox pendentes/terminais). Este cenário adicional não substitui nem altera os resultados da homologação relatada.
- O restart mudou a porta host dinâmica; ela foi consultada novamente via Compose antes dos requests. Não foi necessário liberar portas em uso.
- Restore, build Release (0 warnings/0 errors), suíte NUnit, teste explícito HTTP, arquitetura, formatação, auditoria NuGet e comparação modelo EF/migrations concluídos sem falhas. A auditoria NuGet não reportou vulnerabilidades conhecidas; o modelo não tem mudanças pendentes de migration.
- `pwsh` não está instalado: scripts PowerShell foram revisados estaticamente, não executados. Não se afirma validação real em Windows ou Linux como host.
- O projeto Compose, containers, rede, volumes, tags de imagens e o container auxiliar Testcontainers criados para a validação foram removidos; não restaram recursos descartáveis identificados. O diretório temporário de clone/credenciais foi removido após consolidar os resultados.

As validações acima não repetiram benchmarks e não cobrem execução em produção, falhas físicas, carga, nem os cenários que a responsável não verificou manualmente na Fase 9.1. Os testes automatizados existentes são a evidência para esses cenários, sem inferir homologação manual.

## Limitações aceitas e melhorias futuras

- XML: subconjuntos NFe 4.00 e CTe 4.00, chaves limitadas a 44 dígitos ASCII, e NFS-e nacional 1.01 com perfil de prestador identificado. Não há validação fiscal integral de XSD, assinatura, autorização ou autenticidade; não há layouts municipais, DPS isolada ou eventos.
- Segurança/produção: API Keys compartilhadas, sem identidade individual; HTTPS/TLS, secret manager, rate limiting, backup/monitoramento e controles de operação são responsabilidades adicionais de produção.
- Mensageria: at-least-once com Inbox idempotente; sem exactly-once. Não existe auditoria durável específica para exclusão. Falha persistente de quarentena e shutdown do publisher têm limites documentados em README/ADRs.
- Performance: uma repetição moderada de detalhe apresentou alta variabilidade e 16 iterações descartadas. A causa permanece indeterminada. A investigação adicional é possível melhoria futura, mas não será feita nesta entrega e não há correção alegada.
- Dependência: MediatR 12.5.0 foi adotado conforme ADR 0002; a linha 12.x está fora da política de suporte de segurança consultada. A auditoria NuGet desta fase não reportou vulnerabilidades conhecidas, mas a avaliação/migração para uma linha suportada permanece melhoria futura e deve considerar compatibilidade e licença.
- Plataforma: execução confirmada em macOS ARM64; Windows e Linux são alvos de portabilidade, não ambientes validados nesta auditoria.
- Licença do código próprio: não há arquivo LICENSE; nenhuma licença foi escolhida nesta fase.

## Auditoria Git e publicação

- Estado inicial: branch `main`, HEAD e `origin/main` em `953562847bf8f6f2a6b49ba1e533f2b1fe2a2934`, staging/worktree limpos.
- Estado final: branch `main` ainda no mesmo HEAD de `origin/main`; sem alterações staged. Worktree contém apenas `.dockerignore`, `README.md`, `docs/performance/load-test-report.md` modificados e `docs/release-readiness.md` novo.
- `git diff --check` passou. `git diff --stat` (arquivos rastreados) e o arquivo novo constam no relatório final desta fase; não há código de produção, dependências, schema ou migrations alterados.
- Sem alteração de visibilidade, release, tag, commit ou push nesta tarefa.
- Antes da publicação: rotacionar a credencial local; revisar `git status`, `git diff --check`, `.dockerignore` e ausência de `.env`/backups/CSV/logs; decidir explicitamente tornar o repositório público; conferir a licença pretendida sem adicioná-la sem autorização.

Descrição curta sugerida para GitHub: **“ASP.NET Core API for synthetic Brazilian fiscal documents with PostgreSQL, RabbitMQ, transactional messaging, and idempotent processing.”**

Mensagem de commit sugerida (não criada): `chore: prepare FiscalDocuments release readiness`
