# FiscalDocuments

Projeto de desafio técnico para uma API de documentos fiscais brasileiros. A solução inclui uma modelagem inicial de persistência EF Core/PostgreSQL e infraestrutura local de PostgreSQL e RabbitMQ; a API ainda não integra esses serviços.

## Sistemas operacionais e pré-requisitos

A configuração destina-se a Windows x64, macOS x64/ARM64 e Linux x64/ARM64, com .NET SDK `10.0.405` (versão definida em `global.json`). Docker Compose é uma opção para a infraestrutura local; Docker com daemon ativo é necessário aos testes PostgreSQL com Testcontainers. O Rider é opcional; a solução também pode ser compilada, testada e executada pela .NET CLI. Docker não será obrigatório para executar a aplicação final quando os serviços necessários forem disponibilizados por outros meios.

- **Windows x64:** instale o .NET SDK e o Docker Desktop. Configure o backend WSL 2 e use **Linux containers**; as imagens deste Compose são Linux, não Windows containers.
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

### Testes com PostgreSQL e RabbitMQ

Os testes NUnit da categoria `PostgreSql` usam Testcontainers 4.17.0 e `postgres:17.12-bookworm`, com Docker ativo e acesso à imagem. Cada execução do projeto de testes cria um container descartável, com senha sintética aleatória e porta dinâmica vinculada a loopback. A migration existente é aplicada automaticamente **somente nesse banco descartável**; nenhum banco de desenvolvimento é usado. O container é descartado ao final, inclusive após falhas normais dos testes.

A fixture compartilha o container na execução e limpa as tabelas entre testes; sua execução é não paralela, mas os testes de concorrência usam `DbContext`s independentes e sincronização explícita. O módulo padrão desativa garantias de durabilidade para velocidade; esta fixture reabilita `fsync`, `full_page_writes` e `synchronous_commit`. Não são simulados quedas do servidor ou falhas de disco. A vinculação loopback pressupõe acesso ao daemon Docker local.

```text
dotnet test FiscalDocuments.slnx --configuration Release --filter "Category!=PostgreSql&Category!=RabbitMq"
dotnet test tests/FiscalDocuments.IntegrationTests --configuration Release --filter "Category=PostgreSql"
dotnet test tests/FiscalDocuments.IntegrationTests --configuration Release --filter "Category=RabbitMq"
```

O primeiro comando executa os testes sem Docker; os demais executam os respectivos testes de infraestrutura real. Os testes RabbitMQ usam Testcontainers 4.17.0, `rabbitmq:4.4.2-management-alpine`, credenciais sintéticas e porta dinâmica em loopback. A suíte completa inclui as duas categorias e falha caso o Docker necessário não esteja disponível; esses testes não são ignorados automaticamente.

### Modelo e migrations

O banco deve usar UTF-8. A factory de design-time gera modelo e SQL sem conexão; a ferramenta está fixada no manifesto local. Para inspecionar a migration inicial sem aplicá-la:

```text
dotnet ef migrations script --project src/FiscalDocuments.Infrastructure --startup-project src/FiscalDocuments.Infrastructure
dotnet ef migrations has-pending-model-changes --project src/FiscalDocuments.Infrastructure --startup-project src/FiscalDocuments.Infrastructure
```

Uma conexão autorizada poderá ser fornecida externamente por `ConnectionStrings__FiscalDocuments`; o `.env` do Compose não é carregado automaticamente pela aplicação .NET. Não inclua credenciais em arquivos versionados, comandos registrados ou logs. A aplicação não aplica migrations automaticamente; a fixture de testes aplica a migration somente no container descartável. Antes de aplicar uma migration em outro ambiente autorizado, confirme o banco de destino e revise o SQL. A API e o Worker ainda não registram o contexto.

O modelo, as restrições, os trade-offs de precisão, os controles de segurança e os cenários validados com PostgreSQL real estão no [ADR 0003](docs/adr/0003-postgresql-persistence-and-ef-core-modeling.md). Os testes de metadados e mapeamentos sem banco continuam distintos dos testes PostgreSQL.

Os três stores da Application estão implementados e registráveis por `AddInfrastructure`, mas ainda não estão configurados na API ou no Worker. Testes PostgreSQL exercitam consultas, concorrência, rollback, integridade e idempotência nos cenários descritos no ADR 0003; não demonstram comportamento sob todas as falhas ou cargas.

### Publicação RabbitMQ

O publisher é registrado explicitamente por `AddRabbitMqPublishing`, com `RabbitMqOptions` contendo host, porta, virtual host, usuário, senha, exchange, fila, routing key e timeout. As credenciais devem ser fornecidas externamente; o registro não abre conexão. A topologia padrão usa exchange direta durável `fiscal.documents`, fila durável `fiscal.documents.ingested` e routing key `fiscal_document_ingested`.

A publicação exige confirmação do broker e roteamento, mas isso não comprova processamento por consumidor. Timeout ou perda de conexão após o início do envio podem deixar o resultado indeterminado; republicações podem duplicar mensagens. O publisher **não lê nem atualiza a Outbox**: não existe Dispatcher nem Consumer de produção nesta fase, e API e Worker não o inicializam. O transporte implementado usa TCP sem TLS e é apropriado somente ao ambiente local controlado; produção exige suporte a TLS e gestão de segredos. Detalhes e limitações estão no [ADR 0005](docs/adr/0005-rabbitmq-reliable-event-publishing.md).

NACK e perda ou timeout após início do envio são cobertos por simulações, não por testes dessas falhas com broker real. Uma falha ao liberar recursos é registrada e impede outra publicação até a limpeza ser concluída.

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

## Processamento XML

O processador da Infrastructure está integrado ao caso de uso de ingestão e disponível em `AddInfrastructure`; API e Worker ainda não o configuram. Os perfis implementados são subconjuntos para extração:

| Tipo | Perfis e namespace |
|---|---|
| NFe 4.00 | `NFe` e `nfeProc`, `http://www.portalfiscal.inf.br/nfe` |
| CTe 4.00 | `CTe` e `cteProc`, `http://www.portalfiscal.inf.br/cte` |
| NFS-e nacional 1.01 | `NFSe`, `http://www.sped.fazenda.gov.br/nfse`; somente prestador com identificador |

Para NFe e CTe, somente chaves de acesso com 44 dígitos ASCII são aceitas. Os [schemas oficiais NFe](https://www.nfe.fazenda.gov.br/portal/exibirArquivo.aspx?conteudo=2ZYbFrRFKL8%3D) e [CTe](https://www.cte.fazenda.gov.br/portal/exibirArquivo.aspx?conteudo=2oAI3pZFSWk%3D) também permitem chaves alfanuméricas, cujo suporte depende de evolução futura do Domain e da persistência. Essa restrição é distinta dos identificadores fiscais administrativos, que continuam aceitando letras. Conforme o [schema nacional NFS-e 1.01](https://www.gov.br/nfse/pt-br/biblioteca/documentacao-tecnica/documentacao-atual/esquemas-xsd-v1.01-20260209.zip/@@download/file), o prestador pode ser informado somente por `cNaoNIF`; esse perfil não é suportado aqui e exige revisão futura do modelo e schema.

Os exemplos em `samples/xml/nfe`, `samples/xml/cte` e `samples/xml/nfse` são sintéticos e poderão servir a testes futuros de Swagger e Demo UI. Demonstram apenas a estrutura mínima extraída: não são documentos completos validados por XSD, não contêm certificados reais e não representam autorização fiscal. Não há suporte genérico a layouts municipais, DPS isolada, RPS ou eventos.

A leitura proíbe DTD e resolução externa, limita caracteres, profundidade e quantidade de nós e preserva os bytes originais. A Application limita a entrada a 5 MiB por padrão. O processamento valida XML bem-formado e estrutura mínima, mas não valida integralmente o XSD, regras fiscais, assinaturas ou autenticidade. Mapeamento, fontes, limites e demais restrições estão no [ADR 0004](docs/adr/0004-secure-fiscal-xml-processing.md).

Na NFS-e nacional 1.01, `IssuedAt` utiliza `infNFSe/dhProc` como aproximação aprovada: o XSD o descreve como instante de validação da DPS e geração da NFS-e, não como um campo denominado data de emissão. `infDPS/dhEmi` é a emissão da declaração, não da nota. Os filtros por emissão usam `dhProc` nesse perfil.

Os perfis suportados, erros e essa aproximação temporal deverão ser documentados no Swagger quando a API de ingestão for implementada. O processamento não depende de comunicação com a SEFAZ.

## Segurança e produção

Esta configuração é destinada exclusivamente ao desenvolvimento local: credenciais são carregadas do `.env`, portas são vinculadas ao loopback e volumes locais preservam dados entre execuções. Isso não substitui controles de produção. Um ambiente produtivo requer, entre outros aspectos, gestão segura de segredos, rede e TLS apropriados, controle de acesso, backups testados, monitoramento, política de atualização e planejamento de alta disponibilidade.
