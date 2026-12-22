# FiscalDocuments

Projeto de desafio técnico para uma API de documentos fiscais brasileiros. A solução inclui uma modelagem inicial de persistência EF Core/PostgreSQL e infraestrutura local de PostgreSQL e RabbitMQ; a API ainda não integra esses serviços.

## Sistemas operacionais e pré-requisitos

A configuração destina-se a Windows x64, macOS x64/ARM64 e Linux x64/ARM64, com .NET SDK `10.0.405` (versão definida em `global.json`) e Docker Compose. O Rider é opcional; a solução também pode ser compilada, testada e executada pela .NET CLI.

- **Windows x64:** instale o .NET SDK e o Docker Desktop. Configure o backend WSL 2 e use **Linux containers**; as imagens deste Compose são Linux, não Windows containe–rs.
- **macOS x64/ARM64:** instale o .NET SDK e o Docker Desktop para Mac.
- **Linux x64/ARM64:** instale o .NET SDK, o Docker Engine e o plugin Docker Compose.

As versões de SDK e os manifests das imagens foram verificados, mas a execução deste projeto foi testada somente em macOS ARM64. Windows e Linux são alvos de portabilidade, não ambientes cuja execução tenha sido validada nesta etapa.

## Infraestrutura

- **PostgreSQL 17**: banco relacional para os dados do projeto. Oferece transações, restrições de integridade e índices adequados para consultas e dados estruturados, além de integração madura com o ecossistema .NET.
- **RabbitMQ 4.x com Management Plugin**: broker para as necessidades futuras de processamento assíncrono e administração local.

As imagens oficiais selecionadas são `postgres:17.12-bookworm` e `rabbitmq:4.4.2-management-alpine`. Os manifests dessas tags incluem `linux/amd64` e `linux/arm64/v8`; o Compose não fixa uma arquitetura. Essa compatibilidade foi confirmada pela inspeção dos manifests do registry em 2026-12-21. Isso não equivale a uma execução testada em cada plataforma.

## Configuração e execução local

Crie `.env` a partir do exemplo somente se o arquivo ainda não existir.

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

Se `.env` já existir, não o sobrescreva. Edite-o localmente e substitua os placeholders por senhas fortes, aleatórias e diferentes, por exemplo, geradas por um gerenciador de senhas. O arquivo contém credenciais locais e não deve ser versionado.

Valide e inicie a infraestrutura (os comandos são iguais no Bash e no PowerShell):

```text
docker compose config --quiet
docker compose up -d
docker compose ps
```

As portas externas são configuráveis no `.env`: `POSTGRES_PORT` (padrão `5432`), `RABBITMQ_AMQP_PORT` (padrão `5672`) e `RABBITMQ_MANAGEMENT_PORT` (padrão `15672`). Se houver conflito, altere somente a variável correspondente; as portas dos containers permanecem internas e os serviços são publicados em `127.0.0.1`. Não interrompa processos de outros projetos para liberar portas. A interface de administração usa `http://127.0.0.1:<RABBITMQ_MANAGEMENT_PORT>` e as credenciais definidas localmente em `.env`.

## Compilação, testes e execução pela .NET CLI

Execute na raiz do repositório, independentemente da IDE:

```text
dotnet restore FiscalDocuments.slnx
dotnet tool restore
dotnet build FiscalDocuments.slnx --configuration Release
dotnet test FiscalDocuments.slnx --configuration Release
```

### Modelo e migrations

O banco deve usar UTF-8. A factory de design-time gera modelo e SQL sem conexão; a ferramenta está fixada no manifesto local. Para inspecionar a migration inicial sem aplicá-la:

```text
dotnet ef migrations script --project src/FiscalDocuments.Infrastructure --startup-project src/FiscalDocuments.Infrastructure
dotnet ef migrations has-pending-model-changes --project src/FiscalDocuments.Infrastructure --startup-project src/FiscalDocuments.Infrastructure
```

Uma conexão autorizada poderá ser fornecida externamente por `ConnectionStrings__FiscalDocuments`; o `.env` do Compose não é carregado automaticamente pela aplicação .NET. Não inclua credenciais em arquivos versionados, comandos registrados ou logs. Nenhuma migration é aplicada automaticamente; antes de aplicá-la, confirme o banco de destino e revise o SQL. A API e o Worker ainda não registram o contexto.

O modelo, as restrições, os trade-offs de precisão, os controles de segurança e as pendências de validação com PostgreSQL real estão no [ADR 0003](docs/adr/0003-postgresql-persistence-and-ef-core-modeling.md). Os testes atuais de metadados e mapeamentos não substituem testes de integração com PostgreSQL.

Os três stores da Application estão implementados e registráveis por `AddInfrastructure`, mas ainda não estão configurados na API ou no Worker. As garantias de concorrência, transação e consultas ainda precisam de testes contra PostgreSQL real na fase 3C; a Outbox não possui publisher.

A Application exige um ator válido para excluir documentos. Autenticação e autorização concretas ainda deverão ser implementadas na API. As auditorias de atualizações anteriores são preservadas, mas não existe auditoria durável específica de exclusão: sua ausência é uma decisão de escopo, pois o enunciado não a exige. Essa auditoria poderá ser considerada como melhoria futura.

Para executar API e Worker, use terminais separados:

```text
dotnet run --no-launch-profile --project src/FiscalDocuments.Api/FiscalDocuments.Api.csproj -- --urls http://localhost:5112
dotnet run --no-launch-profile --project src/FiscalDocuments.Worker/FiscalDocuments.Worker.csproj
```

A porta `5112` é somente o padrão de desenvolvimento da API e pode ser alterada no argumento `--urls`. A API e o Worker ainda não integram PostgreSQL ou RabbitMQ; iniciar esses processos não configura conexões com a infraestrutura.

Para interromper os containers sem apagar os dados (Bash ou PowerShell), execute:

```text
docker compose stop
```

Também é possível executar `docker compose down`: isso remove containers e a rede do projeto, mas preserva os named volumes. Não use `docker compose down -v` se quiser manter os dados.

## Segurança e produção

Esta configuração é destinada exclusivamente ao desenvolvimento local: credenciais são carregadas do `.env`, portas são vinculadas ao loopback e volumes locais preservam dados entre execuções. Isso não substitui controles de produção. Um ambiente produtivo requer, entre outros aspectos, gestão segura de segredos, rede e TLS apropriados, controle de acesso, backups testados, monitoramento, política de atualização e planejamento de alta disponibilidade.
