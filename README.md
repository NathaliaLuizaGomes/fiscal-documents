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

### Quick Start: migrations locais

Depois de configurar o `.env`, confirme que o PostgreSQL local é o destino pretendido. Inicie somente o serviço necessário e aplique as migrations pendentes:

**Bash (macOS/Linux):**

```bash
docker compose up -d postgres
bash scripts/migrate.sh
```

**PowerShell (Windows):**

```powershell
docker compose up -d postgres
.\scripts\migrate.ps1
```

Os scripts resolvem as variáveis pelas regras do Docker Compose (`.env` e eventuais overrides do ambiente), usam o `dotnet-ef` do manifesto local e não colocam credenciais nos argumentos nem na saída. O processo é repetível: `dotnet ef database update` aplica somente migrations ainda não registradas no histórico do banco. Os scripts não iniciam a API ou o Worker e não executam migrations automaticamente no startup. Para outros destinos, a factory de design-time continua aceitando `ConnectionStrings__FiscalDocuments`; o uso direto deve indicar explicitamente o ambiente autorizado.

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

O teste de integração dos scripts cria um banco adicional dentro do container PostgreSQL descartável, aplica as migrations pelo script da plataforma e executa-o novamente para verificar idempotência. Nenhum banco local/de desenvolvimento é usado por essa validação.

```text
dotnet test FiscalDocuments.slnx --configuration Release --filter "Category!=PostgreSql&Category!=RabbitMq"
dotnet test tests/FiscalDocuments.IntegrationTests --configuration Release --filter "Category=PostgreSql"
dotnet test tests/FiscalDocuments.IntegrationTests --configuration Release --filter "Category=RabbitMq"
dotnet test tests/FiscalDocuments.IntegrationTests --configuration Release --filter "Category=Dispatcher"
```

O primeiro comando executa os testes sem Docker; `PostgreSql` e `RabbitMq` executam as categorias de infraestrutura correspondentes; `Dispatcher` e `RabbitMq` incluem cenários combinados de PostgreSQL e RabbitMQ reais. Os testes usam Testcontainers 4.17.0, credenciais sintéticas e portas dinâmicas em loopback. A suíte completa inclui essas categorias e falha caso o Docker necessário não esteja disponível; esses testes não são ignorados automaticamente.

### Modelo e migrations

O banco deve usar UTF-8. A factory de design-time gera modelo e SQL sem conexão quando nenhuma configuração de banco foi fornecida. Para operações conectadas, ela aceita `ConnectionStrings__FiscalDocuments` ou os valores `POSTGRES_DB`, `POSTGRES_USER`, `POSTGRES_PASSWORD` e `POSTGRES_PORT` resolvidos pelo Docker Compose, montando a connection string com `NpgsqlConnectionStringBuilder`. Os scripts acima usam a segunda forma; `POSTGRES_PORT` aponta para a porta local publicada em `127.0.0.1`. A ferramenta local está fixada em `10.0.16`, compatível com as dependências EF Core `10.0.16`.

Para gerar e revisar o SQL das migrations sem aplicá-las:

```text
dotnet ef migrations script --project src/FiscalDocuments.Infrastructure --startup-project src/FiscalDocuments.Infrastructure
dotnet ef migrations has-pending-model-changes --project src/FiscalDocuments.Infrastructure --startup-project src/FiscalDocuments.Infrastructure
```

Uma connection string autorizada poderá ser fornecida externamente por `ConnectionStrings__FiscalDocuments`; a aplicação .NET não carrega `.env` diretamente. Os scripts obtêm os valores efetivos usando `docker compose config --environment`, sem exibi-los, e limpam um eventual override de `ConnectionStrings__FiscalDocuments` para não desviar do banco definido pela configuração Compose local. Não inclua credenciais em arquivos versionados, argumentos registrados ou logs. A API e o Worker não aplicam migrations automaticamente; as fixtures de testes as aplicam somente em containers descartáveis. Antes de aplicar migrations fora do banco local pretendido, confirme o destino e revise o SQL. A API não registra o contexto; o Worker registra a Infrastructure quando Dispatcher ou Consumer está habilitado.

O modelo, as restrições, os trade-offs de precisão, os controles de segurança e os cenários validados com PostgreSQL real estão no [ADR 0003](docs/adr/0003-postgresql-persistence-and-ef-core-modeling.md). Os testes de metadados e mapeamentos sem banco continuam distintos dos testes PostgreSQL.

Os stores fiscais da Application são registráveis por `AddInfrastructure`; a API ainda não os configura. Quando Dispatcher ou Consumer está habilitado, o Worker registra Infrastructure e seus stores scoped. Testes PostgreSQL exercitam consultas, concorrência, rollback, integridade e idempotência nos cenários descritos nos ADRs 0003, 0006 e 0007; não demonstram comportamento sob todas as falhas ou cargas.

### Publicação RabbitMQ

O publisher é registrado explicitamente por `AddRabbitMqPublishing`, com `RabbitMqOptions` contendo host, porta, virtual host, usuário, senha, exchange, fila, routing key e timeout. As credenciais devem ser fornecidas externamente; o registro não abre conexão. A topologia padrão usa exchange direta durável `fiscal.documents`, fila durável `fiscal.documents.ingested` e routing key `fiscal_document_ingested`.

A publicação exige confirmação do broker e roteamento, mas isso não comprova processamento por consumidor. Timeout ou perda de conexão após o início do envio podem deixar o resultado indeterminado; republicações podem duplicar mensagens. O publisher não realiza retries e não acessa a Outbox. O Worker integra o publisher à Outbox por um Dispatcher opt-in e também disponibiliza um Consumer opt-in com Inbox transacional. O transporte implementado usa TCP sem TLS e é apropriado somente ao ambiente local controlado; produção exige suporte a TLS e gestão de segredos. Consulte [ADR 0005](docs/adr/0005-rabbitmq-reliable-event-publishing.md), [ADR 0006](docs/adr/0006-transactional-outbox-dispatching.md) e [ADR 0007](docs/adr/0007-idempotent-event-consumption-and-transactional-inbox.md).

#### Dispatcher da Outbox

O Worker mantém o Dispatcher desabilitado por padrão. Para habilitá-lo, forneça configuração por variáveis de ambiente (Bash, PowerShell e demais hosts suportados pelo .NET usam os mesmos nomes):

```text
OutboxDispatcher__Enabled=true
ConnectionStrings__FiscalDocuments=<connection-string autorizada>
RabbitMq__Host=<host>
RabbitMq__Port=5672
RabbitMq__VirtualHost=<virtual-host>
RabbitMq__UserName=<usuário>
RabbitMq__Password=<segredo>
```

Não coloque segredos no repositório, em argumentos registrados ou em arquivos privados versionados. O Worker exige PostgreSQL e RabbitMQ válidos somente quando `OutboxDispatcher:Enabled=true`; não aplica migrations.

O padrão usa polling de 1 segundo, lote máximo de 10 eventos, lease de 30 segundos, timeout RabbitMQ de 10 segundos, finalização de 5 segundos e margem de lease de 5 segundos. Retentativas usam atraso exponencial a partir de 5 segundos, jitter positivo até 20% e teto de 5 minutos; falhas recuperáveis são retentadas indefinidamente, sem descarte. `attempt_count` conta reservas de despacho, não chamadas comprovadas ao broker. O estado inválido terminal é preservado para recuperação operacional controlada futura, ainda sem ferramenta administrativa. A seleção usa `FOR UPDATE SKIP LOCKED`; confirmações, retries e terminalizações também ignoram linhas temporariamente bloqueadas e as deixam recuperáveis pela expiração. Publicação ocorre fora da transação. Instâncias concorrentes não garantem ordenação global estrita. Após confirmação RabbitMQ, uma falha ao persistir o resultado pode causar duplicata com o mesmo `eventId`; não há garantia exactly-once. O Consumer e a Inbox estão implementados conforme o ADR 0007. Testes end-to-end com PostgreSQL e RabbitMQ descartáveis percorrem ingestão, Outbox, Dispatcher, publicação, Consumer, Inbox e resumo para os três perfis XML sintéticos suportados.

NACK e perda ou timeout após início do envio são cobertos por simulações, não por testes dessas falhas com broker real. Uma falha ao liberar recursos é registrada e impede outra publicação até a limpeza ser concluída.

O timeout de encerramento do host não limita as operações de limpeza assíncronas do cliente RabbitMQ existente. Se a limpeza do canal/conexão travar, o encerramento do processo poderá ultrapassar `OutboxDispatcher:ShutdownTimeout`; esta limitação não impede a recuperação dos eventos pelo lease, mas não há garantia de shutdown dentro desse prazo.

A Application exige um ator válido para excluir documentos. Autenticação e autorização concretas ainda deverão ser implementadas na API. As auditorias de atualizações anteriores são preservadas, mas não existe auditoria durável específica de exclusão: sua ausência é uma decisão de escopo, pois o enunciado não a exige. Essa auditoria poderá ser considerada como melhoria futura.

#### Consumer e Inbox transacional

O Consumer do Worker também é opt-in e independente do Dispatcher. Para habilitá-lo, defina `FiscalDocumentConsumer__Enabled=true` e forneça `ConnectionStrings__FiscalDocuments` e as mesmas configurações `RabbitMq__*` usadas pelo Dispatcher. `FiscalDocumentConsumer__MaximumMessageBytes` tem padrão de 65536 e limite máximo de 5 MiB; retries e reconexões iniciam em 1 segundo, usam jitter e têm teto padrão de 30 segundos. O prefetch é 1 e cada instância processa serialmente. Com ambos os serviços desabilitados, o Worker não abre conexões com PostgreSQL ou RabbitMQ.

Após validar tipo, versão, propriedades AMQP, identificadores e payload, o Consumer processa novamente o XML original imutável. O resumo persistido em `fiscal_document_summaries` contém tipo, instante original com offset, total e UF; não inclui XML ou identificadores fiscais. A Inbox `fiscal_document_inbox` usa `event_id` como chave única para este consumidor e registra fingerprint do evento e resultado terminal. Inbox e resumo são gravados na mesma transação PostgreSQL. Entrega duplicada com fingerprint igual não repete o resumo; o mesmo `eventId` com conteúdo diferente é tratado como conflito permanente. Se o documento já foi excluído, a Inbox registra resultado terminal sem recriá-lo.

O ACK manual ocorre somente após commit ou duplicidade comprovada. Falhas transitórias são retentadas no Consumer com backoff exponencial até o teto, sem limite de tentativas; encerramento/desconexão deixa entregas não confirmadas recuperáveis pelo RabbitMQ. Mensagens malformadas, incompatíveis ou com conflito permanente são publicadas com persistência e Publisher Confirms na exchange direta durável `fiscal.documents.dead`, fila durável `fiscal.documents.rejected` e routing key `fiscal_document_ingested.rejected`; o ACK original só ocorre após confirmação do roteamento. Se essa publicação falhar, a original permanece sem ACK e é retentada; com prefetch 1, ela bloqueia o progresso daquela instância e, com apenas uma instância, pode bloquear a fila inteira. Mensagens maiores que o limite configurado não são desserializadas nem truncadas: o Consumer tenta encaminhar o corpo integral. Uma falha permanente de quarentena mantém a entrega pendente, sem descarte silencioso. A janela entre confirmação da quarentena e ACK original pode gerar duplicata. Essa estratégia não garante recuperação diante de perda de disco ou falha permanente do broker, nem exatamente uma cópia.

O corpo da quarentena pode conter conteúdo arbitrário ou sensível; proteja o acesso à fila pelas permissões e controles operacionais do RabbitMQ. A mensagem rejeitada preserva o corpo e `MessageId` quando presente, mas não propaga headers, `CorrelationId` ou `AppId` arbitrários; adiciona apenas o código seguro `fiscal-failure-code`. Não há política de retenção nem limpeza automática.

Os testes reais cobrem o fluxo ingestão → Outbox → Dispatcher → RabbitMQ → Consumer → Inbox/resumo para NFe, CTe e NFS-e nacional sintéticas, incluindo `dhProc`, offset e UF nula. Também verificam ingestão sequencial e concorrente duplicada, conflito de identidade, republicação idempotente, fingerprint conflitante e quarentena, evento tardio após exclusão, retomada de mensagem durável após reiniciar o Worker, dois Workers/consumidores, alteração administrativa sem modificar XML/resumo, exclusão preservando Inbox e início do Worker com ambos os serviços desabilitados. Para validar reconexão RabbitMQ sem reiniciar o Worker, o teste executa `rabbitmqctl stop_app/start_app` somente no container descartável: confirma a falha de publicação, a desconexão/reconexão do Consumer, o retorno da subscription e o processamento após restauração, mantendo o mesmo `IHost` e a mesma porta dinâmica. Para PostgreSQL, o container descartável é pausado/restaurado com `PauseAsync`/`UnpauseAsync`, mantendo o endpoint; o Consumer permanece no mesmo host, registra retries, mantém a mensagem não confirmada no RabbitMQ e persiste Inbox/resumo após a recuperação. Separadamente, um trigger no PostgreSQL real injeta falha transacional e comprova rollback/reentrega após reinício; não equivale à indisponibilidade real. Esses cenários não simulam crash físico, falha de disco ou perda permanente do broker. Não há exactly-once delivery, limpeza automática da Inbox, endpoint de reprocessamento, autenticação/autorização do Worker, TLS ou garantias contra perda física do broker.

Para executar API e Worker, use terminais separados:

```text
dotnet run --no-launch-profile --project src/FiscalDocuments.Api/FiscalDocuments.Api.csproj -- --urls http://localhost:5112
dotnet run --no-launch-profile --project src/FiscalDocuments.Worker/FiscalDocuments.Worker.csproj
```

A porta `5112` é somente o padrão de desenvolvimento da API e pode ser alterada no argumento `--urls`. A API continua sem integração com PostgreSQL/RabbitMQ. O Worker inicia sem conexões enquanto Dispatcher e Consumer permanecerem desabilitados; cada serviço requer as configurações descritas acima e uma migration aplicada previamente por processo controlado.

Para interromper os containers sem apagar os dados (Bash ou PowerShell), execute:

```text
docker compose stop
```

Também é possível executar `docker compose down`: isso remove containers e a rede do projeto, mas preserva os named volumes. Não use `docker compose down -v` se quiser manter os dados.

## Roadmap para integração local final

A Fase 5D validou o pipeline assíncrono integrado. A Fase 5D.1 comprovou a reconexão RabbitMQ e a recuperação após indisponibilidade de conectividade PostgreSQL mantendo cada Worker ativo e o endpoint estável, sem alterações de produção, schema, contratos, dependências ou topologia. O teste de PostgreSQL por trigger continua sendo evidência separada de rollback transacional injetado. Esses testes não simulam crash físico, falha de disco ou perda permanente do broker. O descarte do publisher continua sem garantia de término dentro do `ShutdownTimeout`; a limpeza não é abandonada para simular cumprimento do prazo. Com prefetch 1, uma falha persistente ao confirmar a quarentena ainda pode bloquear uma instância do Consumer. Permanecem pendentes: implementar API REST e Swagger; avaliar a página de upload; adicionar serviço dedicado de migrations ao Docker Compose; integrar API e Worker ao sucesso das migrations e aos health checks do PostgreSQL e RabbitMQ; concluir Quick Start com `docker compose up --build`; validar o script PowerShell e um clone limpo, com banco vazio e reinicialização preservando dados; implementar testes end-to-end HTTP; e concluir a revisão da entrega final. O endpoint interno de alteração administrativa deverá manter a finalidade, os campos mutáveis/imutáveis, política provisória `FiscalDocuments.Write` e documentação detalhada já definidas neste repositório. A Fase 6 não foi iniciada e aguarda aprovação explícita.

### Roadmap de testes de carga

Os testes de arquitetura NUnit já estão implementados. Após disponibilizar a API REST e validar a integração completa dos hosts, planejar testes de carga opcionais e executados sob demanda, separados da suíte convencional. NBomber é candidato, sujeito à avaliação de versão, licença e compatibilidade; k6 permanece uma alternativa. Cobrir ingestão, consultas por identificador, paginação e filtros, carga mista, ingestão concorrente de documentos distintos e duplicados, processamento assíncrono e recuperação de backlog. Registrar throughput, latências P50/P95/P99, taxa de erros e características reproduzíveis do ambiente; avaliar planos de execução PostgreSQL quando pertinente. Não fabrique métricas nem declare resultados sem execução real.

## Processamento XML

O processador da Infrastructure está integrado ao caso de uso de ingestão e disponível em `AddInfrastructure`. A API não o configura; o Worker registra a Infrastructure quando Dispatcher ou Consumer está habilitado. O Consumer usa o processador para gerar o resumo do XML original; o Worker não recebe uploads nem executa o caso de uso HTTP de ingestão. Os perfis implementados são subconjuntos para extração:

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
