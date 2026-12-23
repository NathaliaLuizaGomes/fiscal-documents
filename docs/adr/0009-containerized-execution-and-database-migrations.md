# ADR 0009: Execução containerizada e migrations dedicadas

- **Status:** Aceito e implementado; fluxo Compose validado em macOS ARM64.
- **Data:** 2026-12-23

## Contexto

O Compose existente iniciava PostgreSQL e RabbitMQ, mas API e Worker exigiam o SDK .NET no host e as migrations eram aplicadas pelos scripts locais. A entrega precisa ser executável em um clone usando Docker Compose, mantendo a execução manual existente e sem aplicar migrations automaticamente no startup dos hosts.

O baseline usa .NET SDK `10.0.405`, EF Core e ferramenta local `dotnet-ef` `10.0.16`, PostgreSQL `17.12-bookworm`, RabbitMQ `4.4.2-management-alpine` e migrations já existentes. O schema e as versões das imagens de infraestrutura não devem ser alterados nesta decisão.

## Alternativas consideradas

- **Aplicar migrations no startup da API ou do Worker:** rejeitada por misturar ciclo de vida dos hosts com alteração de schema e por permitir que mais de um processo dispute migrations.
- **Exigir SDK e `dotnet-ef` no host:** preservado como alternativa manual, mas rejeitado como fluxo principal de avaliação.
- **Migration bundle:** não escolhido nesta fase; exigiria introduzir o bundle e revisar sua configuração de design-time/connection string. O serviço SDK reutiliza o manifesto local e a `FiscalDocumentsDesignTimeFactory` existentes, sem mudar contratos ou migrations.

## Decisão

### Imagens e contexto de build

- `Dockerfile.api` publica a API em Release e usa `mcr.microsoft.com/dotnet/aspnet:10.0.16-noble` na imagem final.
- `Dockerfile.worker` publica o Worker em Release e usa `mcr.microsoft.com/dotnet/runtime:10.0.16-noble` na imagem final.
- Ambos usam `mcr.microsoft.com/dotnet/sdk:10.0.405-noble` somente no estágio de build e executam como UID não-root `1654`.
- `Dockerfile.migrations` usa o SDK fixado e o manifesto local `dotnet-ef` `10.0.16`; copia somente os projetos Domain, Application e Infrastructure necessários e executa como UID `1654`.
- As imagens locais de API, Worker e migrations recebem tags explícitas derivadas de `COMPOSE_PROJECT_NAME`; não dependem da tag implícita `latest`.
- O projeto Compose usa `fiscaldocuments-demo` como nome padrão, configurável por `COMPOSE_PROJECT_NAME`, para não compartilhar implicitamente a rede ou os volumes com o nome da pasta do repositório. Validações automatizadas usam um projeto exclusivo.
- `.dockerignore` exclui arquivos `.env*`, conteúdo privado, testes, documentação, exemplos XML, artefatos de build e arquivos locais desnecessários. As imagens finais de API/Worker recebem apenas os artefatos publicados.
- As imagens oficiais e tags foram inspecionadas em 2026-12-23. Seus manifests consultados incluem `linux/amd64` e variantes ARM64 (`linux/arm64` ou `linux/arm64/v8`, conforme a imagem); nenhuma arquitetura é fixada no Compose.

### Serviço de migrations

`migrations` aguarda PostgreSQL saudável e executa `dotnet-ef database update --no-build` sobre o projeto Infrastructure, com `ConnectionStrings__FiscalDocuments` apontando para `Host=postgres`. O build da imagem restaura a ferramenta e compila as migrations; a aplicação no container é limitada ao serviço one-shot. Um banco ausente é criado pelo mecanismo de migrations do provider; as migrations existentes são aplicadas sem apagar ou recriar volumes e sem alterações de schema nesta fase.

O serviço encerra com código zero quando o banco está atualizado ou quando as migrations aplicam com sucesso; uma falha de conexão ou aplicação retorna código não zero. Não usa `EnsureCreated`, não executa migrations na inicialização dos hosts e não imprime connection strings intencionalmente. O serviço é repetível e pode ser executado novamente com `docker compose run --rm migrations`.

### Dependências e health checks

1. PostgreSQL inicia e fica saudável usando `pg_isready`.
2. RabbitMQ inicia e fica saudável usando `rabbitmq-diagnostics -q check_running`.
3. `migrations` aguarda PostgreSQL saudável.
4. API e Worker aguardam `migrations` concluir com sucesso; Worker também aguarda RabbitMQ saudável.

API não depende do RabbitMQ e readiness não consulta o broker. O health check da API executa um modo de probe no próprio assembly .NET, sem depender de `curl` ou `wget`, e consulta `/health/live` e `/health/ready`. O Worker não recebe endpoint artificial nem health check que confunda processo ativo com processamento saudável.

Compose configura a API em `Development` somente para o fluxo local de demonstração. UI e Swagger permanecem restritos ao ambiente já existente. Os processos de API e Worker não recebem migrations automáticas.

### Configuração, portas e persistência

`.env.example` contém placeholders locais para API Keys operacionais/administrativas, credenciais PostgreSQL/RabbitMQ, virtual host e portas. As API Keys devem ser chaves distintas, Base64 canônico de 32 bytes. Connection strings internas usam nomes de serviço (`postgres` e `rabbitmq`), não `localhost`.

`COMPOSE_PROJECT_NAME` assume `fiscaldocuments-demo`; cada cópia concorrente deve usar nome diferente. `API_PORT` assume `5112` se não estiver definido. As API Keys não têm credenciais padrão: variáveis ausentes resultam em valores vazios no container e a validação `ValidateOnStart` impede a API de iniciar. Mantê-las opcionais na interpolação Compose permite que os scripts manuais de migrations existentes resolvam a configuração PostgreSQL sem depender de credenciais da API.

As portas publicadas são vinculadas a `127.0.0.1`: API `5112` (container `8080`), PostgreSQL `5432`, RabbitMQ AMQP `5672` e Management `15672`, todas configuráveis pelo `.env`. PostgreSQL e RabbitMQ mantêm volumes nomeados; a identidade do projeto Compose prefixa os nomes e redes. `docker compose stop` e `docker compose down` preservam volumes; `docker compose down -v` os remove e pode destruir dados.

Compose e variáveis de ambiente destinam-se somente a desenvolvimento/avaliação. Operadores com privilégios Docker podem acessar as variáveis de ambiente. O fluxo não implementa secret manager, TLS para RabbitMQ, política de backup, alta disponibilidade ou controles de produção.

## Consequências

- Um clone pode compilar imagens, aplicar migrations e iniciar API/Worker com `docker compose up --build`, sem SDK no host.
- O serviço one-shot faz a aplicação de migrations observável e bloqueia os dependentes em caso de falha.
- API continua apta a persistir na Outbox enquanto RabbitMQ está indisponível; o Worker despacha após a recuperação do broker.
- A composição mantém PostgreSQL, RabbitMQ, topologia, contratos, schema, migrations e lógica de mensageria existentes.
- A imagem de migrations inclui o SDK e os fontes mínimos dos projetos necessários; não é imagem de produção.
- O health check da API verifica liveness e readiness. O Worker não tem health check que garanta progresso; falhas e recuperação devem ser observadas nos logs e no backlog.

## Validação e limites observados

Em 2026-12-23, o build das três imagens e a composição descartável foram executados em macOS ARM64 (`linux/arm64`), com projeto, rede, volumes, portas e credenciais sintéticas exclusivos. As migrations aplicaram o schema e, na segunda execução, informaram que não havia migrations pendentes. API iniciou saudável; Worker iniciou com Dispatcher e Consumer habilitados. Health checks, UI, Swagger, autenticação operacional/administrativa, ingestão dos três XMLs sintéticos, publicação, Inbox e resumos foram exercitados.

Reinicializações de PostgreSQL, RabbitMQ, API e Worker preservaram dados. Com `down` sem `-v`, volumes e dados permaneceram após novo `up`; filas RabbitMQ duráveis também foram observadas após reinicialização. Com RabbitMQ parado, readiness continuou `200` e a API persistiu documento e Outbox; após iniciar o broker, o Worker publicou o evento e completou Inbox/resumo. Uma falha controlada de conexão em `migrations` retornou exit code `1`; API e Worker permaneceram em estado `Created`, sem iniciar.

Os manifests indicam AMD64, mas execução Compose em Linux AMD64 ou Windows não foi testada. `pwsh` não estava disponível; o script PowerShell foi preservado, mas não executado nesta fase. Os scripts de migrations não foram alterados.

Na validação, o runtime .NET Noble registrou diagnóstico de biblioteca GSSAPI nativa opcional ausente; as conexões PostgreSQL e processamento funcionaram. RabbitMQ `4.4.2-management-alpine` emitiu aviso de depreciação de `management_metrics_collection`. As versões e dependências não foram alteradas para suprimir esses avisos. A composição local não é adequada para exposição pública ou produção.
