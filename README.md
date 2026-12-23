# FiscalDocuments

Projeto de desafio técnico para uma API de documentos fiscais brasileiros. A solução usa EF Core/PostgreSQL e RabbitMQ para persistência e processamento assíncrono. A API oferece ingestão multipart, listagem paginada, consulta individual, atualização administrativa e exclusão física de documentos.

## Sistemas operacionais e pré-requisitos

A configuração destina-se a Windows x64, macOS x64/ARM64 e Linux x64/ARM64, com .NET SDK `10.0.405` (versão definida em `global.json`). Docker Compose é uma opção para a infraestrutura local; Docker com daemon ativo é necessário aos testes PostgreSQL com Testcontainers. O Rider é opcional; a solução também pode ser compilada, testada e executada pela .NET CLI. Docker não será obrigatório para executar a aplicação final quando os serviços necessários forem disponibilizados por outros meios.

- **Windows x64:** instale o .NET SDK e o Docker Desktop. Configure o backend WSL 2 e use **Linux containers**; as imagens deste Compose são Linux, não Windows containers.
- **macOS x64/ARM64:** instale o .NET SDK e o Docker Desktop para Mac.
- **Linux x64/ARM64:** instale o .NET SDK, o Docker Engine e o plugin Docker Compose.

As versões de SDK e os manifests das imagens foram verificados, mas a execução deste projeto foi testada somente em macOS ARM64. Windows e Linux são alvos de portabilidade, não ambientes cuja execução tenha sido validada nesta etapa.

## Infraestrutura

- **PostgreSQL 17**: banco relacional para os dados do projeto. Oferece transações, restrições de integridade e índices adequados para consultas e dados estruturados, além de integração madura com o ecossistema .NET.
- **RabbitMQ 4.x com Management Plugin**: broker para publicação confiável, despacho da Outbox e consumo idempotente; a API grava eventos na Outbox sem depender da disponibilidade imediata do broker.

As imagens oficiais selecionadas são `postgres:17.12-bookworm`, `rabbitmq:4.4.2-management-alpine`, `mcr.microsoft.com/dotnet/sdk:10.0.405-noble`, `mcr.microsoft.com/dotnet/aspnet:10.0.16-noble` e `mcr.microsoft.com/dotnet/runtime:10.0.16-noble`. Os manifests consultados em 2026-12-23 incluem `linux/amd64` e variantes ARM64 (`linux/arm64` ou `linux/arm64/v8`, conforme a imagem); o Compose não fixa uma arquitetura. As imagens locais de API, Worker e migrations usam tags explícitas derivadas do projeto Compose, não `latest`. O build e o fluxo completo de Compose foram executados em macOS ARM64 (`linux/arm64`). Isso não comprova execução em Linux AMD64 ou Windows.

## Quick Start com Docker Compose

Este Compose é destinado a desenvolvimento e avaliação local, não a produção. Não exige SDK .NET, PostgreSQL, RabbitMQ ou Node.js instalados no host. Docker Engine e Docker Compose são necessários.

1. Clone o repositório, copie `.env.example` para `.env` sem sobrescrever um arquivo existente e substitua todos os placeholders. Gere separadamente as duas API Keys e as senhas PostgreSQL/RabbitMQ; use valores Base64 gerados criptograficamente, sem reutilização. As API Keys devem ser Base64 canônico de 32 bytes. Os comandos portáveis estão em [API Key e autorização](#api-key-e-autorização). O arquivo `.env` é local, ignorado pelo Git, e não deve ser compartilhado.
2. Na raiz do repositório, valide e inicie a composição:

   ```text
   docker compose config --quiet
   docker compose up --build
   ```

   PostgreSQL e RabbitMQ precisam ficar saudáveis; o serviço one-shot `migrations` aplica somente migrations pendentes e encerra com código zero. API e Worker aguardam esse sucesso. O Worker também aguarda o RabbitMQ saudável. A API não depende do RabbitMQ e pode receber documentos mesmo quando o broker estiver indisponível. Migrations não são aplicadas automaticamente pelo startup da API ou do Worker.
3. Em outro terminal, confirme os serviços e health checks:

   ```text
   docker compose ps
   ```

   Acesse a interface em `http://127.0.0.1:5112/`, o Swagger em `http://127.0.0.1:5112/swagger` e os health checks em `/health/live` e `/health/ready`. A readiness verifica PostgreSQL e schema, não o RabbitMQ. A interface e Swagger ficam disponíveis porque o Compose local usa `Development`; continuam indisponíveis em `Production`.
4. Envie um exemplo XML sintético usando a API Key operacional definida localmente:

   ```bash
   curl --fail-with-body -X POST 'http://127.0.0.1:5112/api/v1/fiscal-documents' \
     -H 'X-Api-Key: <operational-api-key>' \
     -F 'file=@samples/xml/nfe/nfe.xml;type=application/xml'
   ```

   Para CTe e NFS-e, use respectivamente `samples/xml/cte/cte.xml` e `samples/xml/nfse/nfse-nacional.xml`. A resposta inclui o ID para consulta por `GET /api/v1/fiscal-documents/{id}`. O resumo é assíncrono; após alguns instantes, verifique `fiscal_document_summaries` no PostgreSQL ou acompanhe `docker compose logs -f worker`.

O RabbitMQ Management fica em `http://127.0.0.1:15672` com as credenciais de `.env`. Para DBeaver, conecte ao PostgreSQL em `127.0.0.1:5432` usando database, usuário e senha de `.env`. O projeto Compose usa por padrão o nome isolado `fiscaldocuments-demo`, configurável por `COMPOSE_PROJECT_NAME`, para separar sua rede e volumes do nome da pasta do repositório e de composições de desenvolvimento existentes. Para executar cópias simultâneas, use nomes de projeto diferentes. As portas padrão permanecem configuráveis por `API_PORT`, `POSTGRES_PORT`, `RABBITMQ_AMQP_PORT` e `RABBITMQ_MANAGEMENT_PORT`; todas são publicadas somente em loopback.

Para inspecionar logs, use `docker compose logs --tail=100 api worker migrations`. O encerramento preservando dados é `docker compose stop` ou `docker compose down`; ambos mantêm os volumes nomeados. `docker compose down -v` remove esses volumes e destrói os dados persistidos. Não use essa opção se quiser preservar documentos, Inbox, Outbox ou estado do RabbitMQ. Reexecutar migrations é seguro: `docker compose run --rm migrations`.

**Troubleshooting:** se API ou Worker não iniciarem, confira `docker compose ps -a` e `docker compose logs migrations`; dependentes não iniciam quando migrations falha. Se `/health/ready` estiver indisponível, confirme que PostgreSQL está saudável e que migrations terminou. Se a API funcionar mas o processamento não avançar, verifique a saúde do RabbitMQ e os logs do Worker. Portas ocupadas podem ser alteradas no `.env`; não encerre outros processos para liberá-las.

As credenciais e variáveis de ambiente de containers podem ser acessadas por operadores com privilégios sobre o Docker. `.env` e Compose não são um secret manager. Para produção, use gestão de segredos, TLS, rede, autorização, backup e controles operacionais apropriados.

## Arquitetura e fluxo de processamento

A solução aplica Clean Architecture de forma pragmática: Domain mantém as regras e invariantes; Application coordena os casos de uso com MediatR; Infrastructure implementa PostgreSQL, EF Core, processamento XML e mensageria; API e Worker são composition roots independentes. Controllers e consumidores delegam operações à Application. O processamento XML usa estratégias específicas para NFe, CTe e NFS-e nacional.

Fluxo principal: `HTTP → Application → PostgreSQL + Transactional Outbox → Dispatcher → RabbitMQ → Consumer → Transactional Inbox + resumo`. Documento, conteúdo XML e evento Outbox são persistidos atomicamente; o Dispatcher publica fora da transação do banco, com leasing, retries e quarentena para eventos inválidos. O Consumer confirma a mensagem somente após persistir Inbox e resumo; a deduplicação é idempotente. A entrega é at-least-once, não exactly-once: falhas após confirmação do broker podem produzir duplicatas, tratadas pelo consumidor.

O resumo representa o XML original e não é alterado por correções administrativas. Atualizações usam concorrência otimista com ETag/`If-Match`; exclusão remove o documento, conteúdo associado e eventos ainda pendentes, sem revogar mensagens já publicadas. O Dispatcher e o Consumer são opt-in no Worker; a API não executa o Dispatcher.

## Configuração e execução local sem Docker Compose para a aplicação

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

Se `.env` já existir, não o sobrescreva. Edite-o localmente e substitua os placeholders por credenciais fortes, aleatórias e diferentes. Para as senhas PostgreSQL/RabbitMQ do Compose, prefira Base64 gerado criptograficamente, sem `;` (delimitador da connection string interpolada). O arquivo contém credenciais locais e não deve ser versionado.

## API REST — ingestão, consultas e administração (Fases 6A–6D)

A API registra `AddApplication()` e `AddInfrastructure()` usando `ConnectionStrings__FiscalDocuments`, fornecida pelo ambiente. Ela não carrega `.env` diretamente, não aplica migrations no startup e não registra Publisher, Dispatcher ou Consumer. O PostgreSQL precisa estar acessível; `/health/ready` retorna indisponível se houver migrations pendentes ou faltar alguma tabela esperada. A prontidão não depende do RabbitMQ.

Estão disponíveis `GET` e `HEAD /health/live`, `GET` e `HEAD /health/ready`, `POST /api/v1/fiscal-documents`, `GET /api/v1/fiscal-documents`, `GET /api/v1/fiscal-documents/{id}`, `PUT /api/v1/fiscal-documents/{id}` e `DELETE /api/v1/fiscal-documents/{id}`. Outros métodos nos health checks retornam `405 Method Not Allowed` com `Allow: GET, HEAD`; HEAD não retorna corpo. Não há endpoint para download do XML ou consulta do resumo. Swagger UI em `/swagger` e o documento `/swagger/v1/swagger.json` ficam disponíveis somente no ambiente `Development`. A API exige configuração válida de duas API Keys distintas antes de iniciar. Ingestão e leitura aplicam explicitamente `FiscalDocuments.Ingest` e `FiscalDocuments.Read`; PUT e DELETE aplicam explicitamente `FiscalDocuments.Write`, disponível somente ao perfil administrativo. Health checks são anônimos. Liveness não acessa dependências e as respostas de health check não divulgam detalhes do banco.

O OpenAPI v1 agrupa operações nas tags **Fiscal Documents** e **Health**, documenta `X-Api-Key` nas operações protegidas e deixa os health checks anônimos. Health checks aceitam somente GET e HEAD; outros métodos retornam 405 com `Allow: GET, HEAD`. O Swagger UI não persiste autorização. Readiness verifica PostgreSQL e o estado do schema/migrations, mas não consulta RabbitMQ nem garante que todas as operações estejam disponíveis.

Configure a connection string externamente com valores locais autorizados e execute:

**Bash (macOS/Linux):**

```bash
export ConnectionStrings__FiscalDocuments='Host=127.0.0.1;Port=5432;Database=<database>;Username=<user>;Password=<secret>'
export ApiKeyAuthentication__OperationalKey='<base64-44-character-random-key>'
export ApiKeyAuthentication__AdministrativeKey='<different-base64-44-character-random-key>'
dotnet run --project src/FiscalDocuments.Api/FiscalDocuments.Api.csproj
```

**PowerShell:**

```powershell
$env:ConnectionStrings__FiscalDocuments = 'Host=127.0.0.1;Port=5432;Database=<database>;Username=<user>;Password=<secret>'
$env:ApiKeyAuthentication__OperationalKey = '<base64-44-character-random-key>'
$env:ApiKeyAuthentication__AdministrativeKey = '<different-base64-44-character-random-key>'
dotnet run --project src/FiscalDocuments.Api/FiscalDocuments.Api.csproj
```

Substitua os placeholders localmente; não salve credenciais em arquivos versionados, comandos registrados ou documentação. O perfil local existente usa a porta `5112`. O Swagger interativo fica restrito ao ambiente `Development`.

### API Key e autorização

Configure externamente `ApiKeyAuthentication__OperationalKey` e `ApiKeyAuthentication__AdministrativeKey` (o `__` representa `:` na configuração .NET). Cada valor precisa ser Base64 canônico de exatamente 32 bytes, portanto 44 caracteres. O formato permite validar comprimento e decodificação, mas **não comprova a entropia da origem**: gere ambas as chaves independentemente com um gerador criptográfico e mantenha-as distintas. Exemplo de geração local:

**Bash (macOS/Linux):**

```bash
openssl rand -base64 32
```

**PowerShell:**

```powershell
[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
```

Execute o gerador separadamente para cada API Key e senha. Defina os valores no ambiente ou em um secret manager; a aplicação não fornece chaves padrão e falha no startup se uma chave estiver ausente, inválida ou duplicada. Não coloque chaves reais em `.env.example`, `appsettings*.json`, linha de comando, repositório, query string ou cookies. No fluxo Compose local, os valores podem ficar no `.env` não versionado; em outros ambientes, forneça-os por configuração protegida ou um secret manager.

Esta versão aceita uma chave por perfil; a rotação requer atualizar a configuração externa e reiniciar/reimplantar o serviço. Não há sobreposição temporária de chaves nem revogação individual por operador.

| Perfil identificado pelo servidor | Policies |
|---|---|
| Operacional | `FiscalDocuments.Read`, `FiscalDocuments.Ingest` |
| Administrativo | `FiscalDocuments.Read`, `FiscalDocuments.Ingest`, `FiscalDocuments.Write` |

Envie a credencial exclusivamente no header `X-Api-Key`. Credenciais vazias, inválidas, longas demais ou em headers repetidos são recusadas; comparações usam digests SHA-256 de tamanho fixo e `FixedTimeEquals`. Isso reduz diferenças óbvias de comparação, mas não representa garantia absoluta contra todos os ataques de timing. Respostas de autenticação inválida são 401 com `WWW-Authenticate: ApiKey`; uma identidade válida sem policy exigida recebe 403. As respostas não refletem chaves ou motivos internos.

`ICurrentActor` recebe um identificador estável definido pelo servidor, como `fiscal-documents:operational`, nunca a chave ou identidade de headers do cliente. Uma chave compartilhada identifica um cliente/perfil, não uma pessoa; auditoria individual exige credenciais por operador ou mecanismo de identidade mais completo. O adaptador retorna `null` para principal anônimo.

### Interface de demonstração — Fase 7

Em `Development`, a interface está disponível na raiz da API, por exemplo `http://localhost:5112/`; em outros ambientes ela e seus recursos estáticos não são servidos. O link **Documentação API** abre o Swagger em `/swagger`, também restrito a `Development`. A interface é um complemento ao Swagger, não um sistema de gerenciamento fiscal.

Informe uma API Key operacional válida no campo de senha, selecione ou arraste um único XML sintético e envie. O navegador envia o arquivo original por `multipart/form-data` no campo `file`; o servidor continua responsável pela validação. A checagem de 5 MiB no cliente é apenas informativa, e o limite definitivo da API também restringe o overhead multipart. A UI aceita perfis suportados pelo servidor: NFe 4.00, CTe 4.00 e NFS-e nacional 1.01. Exemplos sintéticos: `samples/xml/nfe/nfe.xml`, `samples/xml/cte/cte.xml` e `samples/xml/nfse/nfse-nacional.xml`; eles não são disponibilizados como arquivos estáticos.

`201 Created` indica uma nova persistência; `200 OK` indica reenvio idêntico já recebido. Ambos retornam somente o ID na resposta de ingestão. A interface consulta `GET /api/v1/fiscal-documents/{id}` com a mesma API Key para mostrar os dados úteis disponíveis, omitindo CPF/CNPJ completos. Ela não usa um `Location` arbitrário nem segue redirecionamentos com a credencial. Um `409 Conflict` indica identidade fiscal igual com conteúdo divergente. Erros mostram mensagens sanitizadas e, quando fornecidos, o código público e o `TraceId` de Problem Details.

A ingestão persiste documento, XML original e evento Outbox; não confirma que o Consumer já processou a mensagem ou gerou o resumo. Não existe endpoint público para consultar a conclusão do processamento, e a interface explicita essa limitação.

A API Key fica temporariamente no campo da página e na memória do JavaScript enquanto utilizada. Não é inserida em URLs, cookies, `localStorage` ou `sessionStorage`; ainda assim, permanece acessível ao contexto do navegador durante o uso. A interface usa recursos locais, CSP sem scripts/estilos inline, `Referrer-Policy: no-referrer`, proteção contra framing, `nosniff` e `Cache-Control: no-store`. A exposição exclusiva em `Development` e esses cabeçalhos não tornam a API pronta para exposição irrestrita à internet; use apenas em ambiente controlado e proteja as credenciais.

### Ingestão de documentos

`POST /api/v1/fiscal-documents` recebe `multipart/form-data` com exatamente uma seção de arquivo no campo `file`. Campos ou arquivos adicionais são rejeitados. O tipo fiscal é identificado pelo XML, não pelo nome, extensão ou MIME informado na parte; o MIME da parte pode ser `application/octet-stream`. O limite do XML é 5 MiB (5.242.880 bytes) e o overhead multipart é limitado a 64 KiB, totalizando no máximo 5 MiB + 64 KiB por requisição. Boundary aceita até 70 caracteres; cada seção aceita até 16 headers e 16 KiB de headers. Os limites são aplicados também sem `Content-Length`. O endpoint usa `MultipartReader` e desativa o model binding de formulários; não usa `IFormFile`, `Request.Form` nem arquivos temporários.

Perfis aceitos: NFe 4.00, CTe 4.00 e NFS-e nacional 1.01. DTD e resolução de entidades externas são proibidos; aplicam-se também os limites estruturais do processador XML. O conteúdo original é preservado em bytes. A operação não valida integralmente XSD, assinatura digital ou autenticidade fiscal; na NFS-e, `dhProc` é aproximação de `IssuedAt`.

Uma nova persistência retorna `201 Created` e ID; o `Location` é gerado pela rota nomeada de consulta individual e pode ser usado diretamente. Reenvio idêntico retorna `200 OK` com o ID original e não cria outro evento; identidade fiscal igual com bytes divergentes retorna `409 Conflict`. XML/entrada inválidos retornam `400`, credencial inválida `401`, ausência de permissão `403`, limites excedidos `413`, Content-Type HTTP incompatível `415`; falhas inesperadas retornam Problem Details sanitizado `500`. A persistência do documento e da Outbox é transacional e não depende de conexão ou confirmação imediata do RabbitMQ; resumo é assíncrono e não está disponível na resposta de ingestão.

O XML é mantido em memória no buffer da requisição e entregue à Application como memória somente leitura. A Application e o processador fazem cópias/allocações próprias; o consumo total por requisição pode exceder 5 MiB e não é limitado apenas pelo limite do arquivo. O cancelamento é propagado até o caso de uso, mas uma desconexão após commit pode deixar o documento persistido; o reenvio idempotente recupera seu ID.

Exemplo Bash/macOS/Linux (substitua placeholders localmente):

```bash
curl --fail-with-body -X POST 'http://localhost:5112/api/v1/fiscal-documents' \
  -H 'X-Api-Key: <api-key>' \
  -F 'file=@<arquivo.xml>;type=application/xml'
```

PowerShell:

```powershell
curl.exe --fail-with-body -X POST 'http://localhost:5112/api/v1/fiscal-documents' `
  -H 'X-Api-Key: <api-key>' `
  -F 'file=@<arquivo.xml>;type=application/xml'
```

O Swagger descreve multipart, campo binário obrigatório, limite, autenticação, respostas e perfis suportados. Erros rejeitados diretamente pelo servidor HTTP antes do pipeline MVC podem não usar exatamente a mesma representação Problem Details do endpoint.

### Transporte HTTP real — Fase 6F

Além dos testes com `WebApplicationFactory`, a categoria NUnit `Kestrel` inicia o assembly real da API em processo separado, em loopback e porta dinâmica, com PostgreSQL descartável; os cenários end-to-end também usam RabbitMQ descartável e a composição real do Worker. O Kestrel recebeu uploads com `Content-Length` e HTTP/1.1 chunked (sem `Content-Length`). Um XML sintético de exatamente 5 MiB foi aceito; um XML multipart válido de um byte acima do limite do arquivo foi rejeitado com `413` no transporte chunked, sem persistência. Overhead multipart acima de 64 KiB em transporte chunked retornou `413`, também sem persistência. Um header `Content-Length` um byte acima do limite total recebeu `413` antes da leitura do corpo. Cabeçalhos multipart excessivos, seção ausente/múltiplos arquivos, boundary inválido e mídia HTTP incompatível também foram rejeitados sem documento/Outbox. A aceitação de um corpo multipart exatamente igual a 5 MiB + 64 KiB não foi demonstrada: tentativas de completar o overhead até o teto com preâmbulo/epílogo foram rejeitadas como multipart inválido. Essa fronteira exata do tamanho total permanece não comprovada.

Framing HTTP ambíguo (dois `Content-Length` divergentes) recebeu `400` do Kestrel com corpo vazio, antes do Problem Details da aplicação. Uma desconexão física antes de completar o `Content-Length` encerrou a conexão sem resposta HTTP e não persistiu documento nem Outbox. Em contraste, uma requisição cujo commit foi observado antes de descartar a conexão foi recuperada por reenvio idempotente (`200`, mesmo ID, um documento e um evento). Isso comprova apenas esses cenários, não um rollback universal após cancelamento nem todos os pontos de falha entre commit e entrega da resposta.

No transporte Kestrel, `If-Match` ausente retorna `428`; campo vazio ou somente espaços, linhas duplicadas, sintaxe malformada, lista e wildcard retornam `400`; ETag fraco ou desatualizado retorna `412`; ETag forte correspondente permite PUT. Portanto, o Kestrel não normalizou os casos raw vazios testados como header ausente: a resposta observada foi `400` sanitizado. `GET` e `HEAD` anônimos dos health checks retornam `200`; HEAD não tem corpo. POST e OPTIONS retornam `405` com `Allow: GET, HEAD`. O OpenAPI documenta GET e HEAD, e o teste de Kestrel confirma que Swagger está disponível somente em Development.

Um fluxo HTTP executado com `curl` contra Kestrel e PostgreSQL descartáveis cobre health, Swagger, upload, reenvio idempotente, listagem/filtro, detalhe/ETag, PUT, nova consulta, DELETE e confirmação de `404`. As chaves são geradas para o teste e enviadas a `curl` por stdin de configuração, não persistidas nem incluídas em argumentos. Esse fluxo executa requisições equivalentes, com URL/IDs dinâmicos; não executa literalmente os comandos placeholder do README. Os exemplos Bash e PowerShell foram revisados estaticamente. Para repetir os cenários (Docker e curl necessários):

```bash
dotnet test tests/FiscalDocuments.IntegrationTests -c Release --filter "Category=Kestrel"
dotnet test tests/FiscalDocuments.IntegrationTests -c Release --filter "FullyQualifiedName~ReadmeCurlFlow_RunsAgainstRealKestrel"
```

### Consultas de documentos — Fase 6C

As consultas exigem `FiscalDocuments.Read` e API Key no header `X-Api-Key`. Os perfis operacional e administrativo têm essa permissão.

`GET /api/v1/fiscal-documents` aceita filtros opcionais e combináveis:

| Parâmetro | Semântica |
|---|---|
| `pageNumber` | Página começando em 1; padrão 1. Valores menores ou offsets acima do limite suportado retornam 400. |
| `pageSize` | Padrão 20; intervalo permitido de 1 a 100. |
| `issuedFrom` | ISO 8601 com offset explícito (`Z` ou `+/-HH:mm`), inclusivo. |
| `issuedBefore` | ISO 8601 com offset explícito, exclusivo. |
| `taxId` | Correspondência exata com emitente ou destinatário; espaços externos são removidos. Não valida CNPJ, não converte para número e não normaliza pontuação. |
| `stateCode` | UF; espaços externos são removidos, letras convertidas para maiúsculas e valor validado contra as 27 UFs. Documentos sem UF, como o perfil atual de NFS-e, não correspondem a esse filtro. |
| `type` | `NFe`, `CTe` ou `NFSe`, aceitos sem distinção entre maiúsculas e minúsculas; valores numéricos, desconhecidos ou repetidos são inválidos. |

Datas são comparadas pelo instante UTC; a resposta preserva o offset original representável no cadastro. `issuedFrom` isolado ou `issuedBefore` isolado é permitido; quando ambos são enviados, o primeiro precisa ser anterior ao segundo. A ordenação é emissão descendente e ID ascendente. Consultas são projetadas, filtradas e paginadas no banco, sem materializar o XML. A contagem e a página são consultas separadas e podem divergir sob concorrência; não há garantia de snapshot único.

A resposta contém `items`, `totalCount`, `pageNumber`, `pageSize` e `totalPages`. Cada item apresenta `id`, tipo público textual, `stateCode`, `issuedAt` e `totalAmount`; a listagem omite identificadores fiscais. A consulta individual retorna `200`, `400` para UUID malformado ou vazio e `404` para documento inexistente. Seu DTO expõe os dados cadastrais atuais (inclusive `issuerTaxId` e `recipientTaxId`), `createdAt` e `updatedAt`, mas não o XML original, hash, identidade fiscal interna, versão, auditoria, Outbox ou Inbox. Respostas GET bem-sucedidas retornam `Cache-Control: no-store`; o GET individual também fornece ETag forte baseado na versão opaca de concorrência já persistida. PUT e DELETE exigem esse ETag em `If-Match`; não há `If-None-Match` ou cache condicional.

Exemplos (substitua placeholders; use valores sintéticos em testes):

```bash
curl --fail-with-body 'http://localhost:5112/api/v1/fiscal-documents?pageNumber=1&pageSize=20&type=NFe&stateCode=SP' \
  -H 'X-Api-Key: <api-key>'

curl --fail-with-body 'http://localhost:5112/api/v1/fiscal-documents?issuedFrom=2025-01-02T10%3A30%3A00-03%3A00&issuedBefore=2025-01-03T00%3A00%3A00Z&taxId=<tax-id>' \
  -H 'X-Api-Key: <api-key>'

curl --fail-with-body -i 'http://localhost:5112/api/v1/fiscal-documents/<uuid>' \
  -H 'X-Api-Key: <api-key>'
```

Valores inválidos retornam Problem Details sanitizado sem ecoar o conteúdo recebido. A aplicação não registra query strings nos logs informativos padrão; proxies, gateways e infraestrutura externa também precisam ser configurados para não registrar identificadores fiscais ou credenciais. O filtro `taxId` não é validação fiscal e a API não declara conformidade integral com a LGPD. Os dados das consultas refletem o cadastro administrativo atual; o resumo assíncrono continua baseado no documento original.

Para operações condicionais, consulte o documento individual, copie seu ETag forte e envie-o em `If-Match` no PUT ou DELETE. Um PUT bem-sucedido retorna o novo ETag; use-o no DELETE ou consulte novamente após um `412 Precondition Failed`. A API exige uma única tag forte: ausência retorna `428`; sintaxe malformada retorna `400`; tag fraca ou versão desatualizada retorna `412`; documento inexistente retorna `404` quando ID e precondição são válidos. `*` e listas são formas válidas de HTTP, mas não são suportadas por este contrato. No `TestServer`, valor vazio é normalizado como ausente; no Kestrel real, header vazio ou somente espaços enviado por socket foi recusado com `400` sanitizado.

No Swagger de Development, use **Authorize** e informe a chave temporariamente. A autorização não é persistida pelo Swagger UI, mas permanece acessível ao contexto JavaScript da página enquanto estiver em uso. Não use Swagger em conexão HTTP não confiável. Ambientes reais exigem HTTPS, rotação e gestão segura de segredos, controles de rede e monitoramento. Um repositório público não significa que a aplicação esteja publicamente acessível: esta implementação não fornece identidade individual, não torna a API pronta para exposição irrestrita à internet e não representa declaração de conformidade integral com a LGPD.

### Atualização administrativa e exclusão — Fase 6D

`PUT /api/v1/fiscal-documents/{id}` exige perfil administrativo, policy `FiscalDocuments.Write`, `application/json` e um único ETag forte em `If-Match`, obtido pelo GET individual. É uma substituição completa: todas as propriedades devem estar presentes. `issuerTaxId` e `issuedAt` são obrigatórios; `recipientTaxId`, `stateCode`, `totalAmount` e `description` aceitam `null` explícito para remover seus valores. `reason` é obrigatório, não pode ser vazio e é persistido na auditoria. Propriedades JSON desconhecidas são rejeitadas. `issuedAt` exige timestamp ISO 8601 com offset explícito.

Exemplo sintético:

```bash
curl --fail-with-body -X PUT 'http://localhost:5112/api/v1/fiscal-documents/<uuid>' \
  -H 'X-Api-Key: <administrative-api-key>' \
  -H 'If-Match: <strong-etag-from-get>' \
  -H 'Content-Type: application/json' \
  --data '{"issuerTaxId":"00000000000000","issuedAt":"2025-01-02T10:30:00-03:00","recipientTaxId":null,"stateCode":"SP","totalAmount":125.50,"description":"Correção cadastral sintética","reason":"Chamado sintético 123"}'
```

PowerShell:

```powershell
curl.exe --fail-with-body -X PUT 'http://localhost:5112/api/v1/fiscal-documents/<uuid>' `
  -H 'X-Api-Key: <administrative-api-key>' `
  -H 'If-Match: <strong-etag-from-get>' `
  -H 'Content-Type: application/json' `
  --data '{"issuerTaxId":"00000000000000","issuedAt":"2025-01-02T10:30:00-03:00","recipientTaxId":null,"stateCode":"SP","totalAmount":125.50,"description":"Correção cadastral sintética","reason":"Chamado sintético 123"}'
```

PUT retorna `200` com a representação cadastral atualizada, novo ETag e `Cache-Control: no-store`. Um no-op não altera versão nem cria auditoria. O XML original, hash, identidade fiscal, tipo, criação, resumo derivado do XML e eventos não são alterados; a atualização não é retificação fiscal oficial, cancelamento, substituição de XML ou alteração de assinatura. Dados cadastrais atuais podem, portanto, divergir do resumo histórico produzido a partir do documento original. A persistência da correção e a auditoria existente são atômicas. O ator vem da identidade server-side (`fiscal-documents:administrative`), nunca do corpo ou de headers arbitrários; uma API Key compartilhada identifica o perfil/cliente, não uma pessoa.

`DELETE /api/v1/fiscal-documents/{id}` exige a mesma policy e `If-Match`, não recebe corpo nem exige justificativa. Sucesso retorna `204` sem corpo e `Cache-Control: no-store`; documento inexistente ou exclusão repetida retorna `404`. A comparação de versão e a exclusão são transacionais: documento, XML associado e resumo são removidos; eventos pendentes da Outbox são removidos na mesma operação. Inbox, auditorias anteriores e eventos já processados são preservados. Mensagens já publicadas, backups e cópias externas não são revogados. O Consumer trata mensagens tardias de documentos ausentes como terminais. Não existe auditoria durável específica para DELETE.

Para ambos os endpoints: `400` para UUID inválido, JSON incompleto/inválido, header malformado ou formas válidas não suportadas (wildcard/lista de ETags); `401` para credencial ausente/inválida; `403` para perfil operacional; `404` para documento inexistente; `412` para ETag fraco ou desatualizado; `428` quando `If-Match` está ausente; `500` sanitizado para falha inesperada. Header `If-Match` vazio ou composto somente por espaços chega ao Kestrel real como entrada inválida e retorna `400`; o `TestServer` normaliza o valor vazio como ausente e retorna 428. `TimestampNotIncreasing` também retorna `500` genérico, sem `Retry-After`: não há evidência suficiente para classificá-lo como indisponibilidade transitória recuperável. O controle efetivo ocorre atomicamente na persistência; a API não usa ContentHash como versão.

As respostas administrativas e fiscais usam `Cache-Control: no-store`. O sistema não registra justificativas, XML, chaves ou identificadores fiscais completos. A auditoria identifica o perfil configurado, não uma pessoa; controles adicionais de produção e avaliação LGPD continuam necessários. O Swagger de Development documenta policies, precondições, campos, imutabilidade, exemplos e respostas, mas não torna a API apropriada para exposição irrestrita à internet.

### Fluxo HTTP completo com XML sintético

Execute na raiz do repositório, com a API em `Development` e migrations aplicadas. Substitua `<base-url>`, `<operational-api-key>`, `<administrative-api-key>`, `<document-id>`, `<strong-etag-from-get>` e `<strong-etag-from-updated-get>` pelos valores do seu ambiente e pelas respostas recebidas. Copie o valor completo do ETag, incluindo as aspas, para o header `If-Match`. Os exemplos usam `samples/xml/nfe/nfe.xml`; para CTe ou NFS-e, use respectivamente `samples/xml/cte/cte.xml` ou `samples/xml/nfse/nfse-nacional.xml`. Em PowerShell, use `curl.exe` no lugar de `curl`.

```bash
curl --fail-with-body '<base-url>/health/live'
curl --fail-with-body '<base-url>/health/ready'

curl --fail-with-body -i -X POST '<base-url>/api/v1/fiscal-documents' -H 'X-Api-Key: <operational-api-key>' -F 'file=@samples/xml/nfe/nfe.xml;type=application/xml'
curl --fail-with-body -i -X POST '<base-url>/api/v1/fiscal-documents' -H 'X-Api-Key: <operational-api-key>' -F 'file=@samples/xml/nfe/nfe.xml;type=application/xml'

curl --fail-with-body '<base-url>/api/v1/fiscal-documents?pageNumber=1&pageSize=20' -H 'X-Api-Key: <operational-api-key>'
curl --fail-with-body '<base-url>/api/v1/fiscal-documents?type=NFe&stateCode=SP&taxId=00000000000000' -H 'X-Api-Key: <operational-api-key>'
curl --fail-with-body -i '<base-url>/api/v1/fiscal-documents/<document-id>' -H 'X-Api-Key: <operational-api-key>'

curl --fail-with-body -i -X PUT '<base-url>/api/v1/fiscal-documents/<document-id>' -H 'X-Api-Key: <administrative-api-key>' -H 'If-Match: <strong-etag-from-get>' -H 'Content-Type: application/json' --data '{"issuerTaxId":"00000000000000","issuedAt":"2025-01-02T10:30:00-03:00","recipientTaxId":null,"stateCode":"SP","totalAmount":125.50,"description":"Correção cadastral sintética","reason":"Chamado sintético 123"}'
curl --fail-with-body -i '<base-url>/api/v1/fiscal-documents/<document-id>' -H 'X-Api-Key: <operational-api-key>'

curl --fail-with-body -i -X DELETE '<base-url>/api/v1/fiscal-documents/<document-id>' -H 'X-Api-Key: <administrative-api-key>' -H 'If-Match: <strong-etag-from-updated-get>'
curl -sS -o /dev/null -w '%{http_code}\n' '<base-url>/api/v1/fiscal-documents/<document-id>' -H 'X-Api-Key: <operational-api-key>'
```

O primeiro POST retorna `201` e `Location`; o reenvio idêntico retorna `200` com o mesmo ID. Copie o ID e ETag da resposta GET para o PUT e o ETag novo da resposta atualizada para o DELETE. O último comando deve imprimir `404`. As chaves operacionais bastam para ingestão/leitura; PUT e DELETE exigem a chave administrativa. Os dois health checks são anônimos. A sequência equivalente foi executada por `curl` com credenciais temporárias em Kestrel e PostgreSQL descartáveis; os comandos deste bloco, com placeholders locais, não foram executados literalmente. Os testes `HttpClient` e end-to-end complementam essa execução.

### Migrations manuais pela .NET CLI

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
docker compose up -d postgres rabbitmq
docker compose ps postgres rabbitmq
```

As portas externas são configuráveis no `.env`: `API_PORT` (padrão `5112`), `POSTGRES_PORT` (padrão `5432`), `RABBITMQ_AMQP_PORT` (padrão `5672`) e `RABBITMQ_MANAGEMENT_PORT` (padrão `15672`). Se houver conflito, altere somente a variável correspondente; as portas dos containers permanecem internas e os serviços são publicados em `127.0.0.1`. Não interrompa processos de outros projetos para liberar portas. A interface de administração usa `http://127.0.0.1:<RABBITMQ_MANAGEMENT_PORT>` e as credenciais definidas localmente em `.env`.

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
dotnet test FiscalDocuments.slnx --configuration Release --filter "Category!=PostgreSql&Category!=RabbitMq&Category!=Kestrel"
dotnet test tests/FiscalDocuments.IntegrationTests --configuration Release --filter "Category=PostgreSql"
dotnet test tests/FiscalDocuments.IntegrationTests --configuration Release --filter "Category=RabbitMq"
dotnet test tests/FiscalDocuments.IntegrationTests --configuration Release --filter "Category=Dispatcher"
```

O primeiro comando executa os testes sem Docker; `PostgreSql`, `RabbitMq`, `Dispatcher` e `Kestrel` executam cenários com containers descartáveis. A categoria Kestrel inicia o assembly real da API em loopback e porta dinâmica; o teste de exemplos curl é explícito e pode ser selecionado separadamente. Os testes usam Testcontainers, credenciais sintéticas e portas dinâmicas em loopback. A suíte completa inclui as categorias não explícitas e falha caso o Docker necessário não esteja disponível; esses testes não são ignorados automaticamente.

### Modelo e migrations

O banco deve usar UTF-8. A factory de design-time gera modelo e SQL sem conexão quando nenhuma configuração de banco foi fornecida. Para operações conectadas, ela aceita `ConnectionStrings__FiscalDocuments` ou os valores `POSTGRES_DB`, `POSTGRES_USER`, `POSTGRES_PASSWORD` e `POSTGRES_PORT` resolvidos pelo Docker Compose, montando a connection string com `NpgsqlConnectionStringBuilder`. Os scripts acima usam a segunda forma; `POSTGRES_PORT` aponta para a porta local publicada em `127.0.0.1`. A ferramenta local está fixada em `10.0.16`, compatível com as dependências EF Core `10.0.16`.

Para gerar e revisar o SQL das migrations sem aplicá-las:

```text
dotnet ef migrations script --project src/FiscalDocuments.Infrastructure --startup-project src/FiscalDocuments.Infrastructure
dotnet ef migrations has-pending-model-changes --project src/FiscalDocuments.Infrastructure --startup-project src/FiscalDocuments.Infrastructure
```

Uma connection string autorizada poderá ser fornecida externamente por `ConnectionStrings__FiscalDocuments`; a aplicação .NET não carrega `.env` diretamente. Os scripts obtêm os valores efetivos usando `docker compose config --environment`, sem exibi-los, e limpam um eventual override de `ConnectionStrings__FiscalDocuments` para não desviar do banco definido pela configuração Compose local. Não inclua credenciais em arquivos versionados, argumentos registrados ou logs. A API e o Worker não aplicam migrations automaticamente; a API registra `FiscalDocumentsDbContext` e os stores scoped, enquanto o Worker registra a Infrastructure quando Dispatcher ou Consumer está habilitado. As fixtures de testes aplicam migrations somente em containers descartáveis. Antes de aplicar migrations fora do banco local pretendido, confirme o destino e revise o SQL.

O modelo, as restrições, os trade-offs de precisão, os controles de segurança e os cenários validados com PostgreSQL real estão no [ADR 0003](docs/adr/0003-postgresql-persistence-and-ef-core-modeling.md). Os testes de metadados e mapeamentos sem banco continuam distintos dos testes PostgreSQL.

Os stores fiscais da Application são registrados por `AddInfrastructure` no composition root da API e, quando Dispatcher ou Consumer está habilitado, pelo Worker. Testes PostgreSQL exercitam consultas, concorrência, rollback, integridade e idempotência nos cenários descritos nos ADRs 0003, 0006 e 0007; não demonstram comportamento sob todas as falhas ou cargas.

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

A Application exige um ator válido para excluir documentos; a API obtém esse ator da identidade autenticada atribuída pelo servidor e aplica a policy administrativa. A API Key compartilhada identifica o perfil/cliente, não uma pessoa. As auditorias de atualizações anteriores são preservadas, mas não existe auditoria durável específica de exclusão: sua ausência é uma decisão de escopo, pois o enunciado não a exige. Essa auditoria poderá ser considerada como melhoria futura.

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

A porta `5112` é somente o padrão de desenvolvimento da API e pode ser alterada no argumento `--urls`. A API usa PostgreSQL e não se conecta ao RabbitMQ; a ingestão registra documento, bytes originais e evento Outbox sem publicação síncrona. O Worker inicia sem conexões enquanto Dispatcher e Consumer permanecerem desabilitados; cada serviço requer as configurações descritas acima e uma migration aplicada previamente por processo controlado.

Para interromper os containers sem apagar os dados (Bash ou PowerShell), execute:

```text
docker compose stop
```

Também é possível executar `docker compose down`: isso remove containers e a rede do projeto, mas preserva os named volumes. Não use `docker compose down -v` se quiser manter os dados.

## Roadmap para integração local final

A Fase 5D validou o pipeline assíncrono integrado. A Fase 5D.1 comprovou a reconexão RabbitMQ e a recuperação após indisponibilidade de conectividade PostgreSQL mantendo cada Worker ativo e o endpoint estável, sem alterações de produção, schema, contratos, dependências ou topologia. O teste de PostgreSQL por trigger continua sendo evidência separada de rollback transacional injetado. Esses testes não simulam crash físico, falha de disco ou perda permanente do broker. O descarte do publisher continua sem garantia de término dentro do `ShutdownTimeout`; a limpeza não é abandonada para simular cumprimento do prazo. Com prefetch 1, uma falha persistente ao confirmar a quarentena ainda pode bloquear uma instância do Consumer.

A Fase 6A estabeleceu o composition root HTTP, Problem Details, health checks PostgreSQL, Swagger inicial e testes `WebApplicationFactory`. A Fase 6A.1 adicionou API Key, policies Read/Ingest/Write, fallback autenticado, health checks anônimos e integração Swagger. A Fase 6B implementou `POST /api/v1/fiscal-documents` com leitura multipart limitada, autorização explícita e persistência idempotente via Application. A Fase 6C implementou listagem paginada e consulta individual com filtros, ETag forte, política de leitura e resolução do `Location` da ingestão. A Fase 6D implementou PUT/DELETE administrativos com `If-Match`, policy `FiscalDocuments.Write`, auditoria de correções e exclusão transacional; foi revisada, aprovada e consolidada. A Fase 6E foi revisada, aprovada e consolidada antes do início da Fase 6F.

Na Fase 6F, 12 testes NUnit com Kestrel real passaram, incluindo limites HTTP, fluxo integrado NFe/CTe/NFS-e, idempotência concorrente, independência da ingestão em relação ao RabbitMQ, recuperação do outbox, fluxo administrativo e segurança. A sequência equivalente aos exemplos do README também foi executada por `curl` contra hosts e containers descartáveis. O relatório desta fase registra limites observados e cenários não comprovados. A Fase 6F foi revisada, aprovada e consolidada em `d2d0482`.

- **7 — Demo UI:** interface visual de ingestão revisada, aprovada e consolidada.
- **8 — Docker Compose completo:** serviço dedicado de migrations, coordenação de API/Worker com migrations, health checks e Quick Start implementados; aguardando revisão da desenvolvedora antes da consolidação.
- **9 — Testes de carga:** ingestão e consultas com métricas medidas e reproduzíveis; ainda sem benchmarks executados.
- **9.1 — Homologação manual:** gate obrigatório da desenvolvedora para interface, Swagger, Compose, fluxos fiscais, persistência, Outbox/Inbox, RabbitMQ, logs e README; ainda não iniciada.
- **10 — Entrega:** somente após aprovação manual explícita da Fase 9.1, validar clone limpo, documentação final e revisão da entrega.

### Roadmap de testes de carga

Os testes de arquitetura NUnit já estão implementados; ainda não há benchmarks ou resultados de performance. Após validar a integração completa dos hosts, planejar testes de carga opcionais e executados sob demanda, separados da suíte convencional. NBomber é candidato, sujeito à avaliação de versão, licença e compatibilidade; k6 permanece uma alternativa. Cobrir ingestão, consultas por identificador, paginação e filtros, carga mista, ingestão concorrente de documentos distintos e duplicados, processamento assíncrono e recuperação de backlog. Registrar throughput, latências P50/P95/P99, taxa de erros e características reproduzíveis do ambiente; avaliar planos de execução PostgreSQL quando pertinente. Não fabrique métricas nem declare resultados sem execução real.

## Processamento XML

O processador da Infrastructure está integrado ao caso de uso de ingestão e disponível em `AddInfrastructure`. A API usa esse caso de uso por `ISender`; o Worker também registra a Infrastructure quando Dispatcher ou Consumer está habilitado. O Consumer usa o processador para gerar o resumo do XML original; o Worker não recebe uploads nem executa o caso de uso HTTP de ingestão. Os perfis implementados são subconjuntos para extração:

| Tipo | Perfis e namespace |
|---|---|
| NFe 4.00 | `NFe` e `nfeProc`, `http://www.portalfiscal.inf.br/nfe` |
| CTe 4.00 | `CTe` e `cteProc`, `http://www.portalfiscal.inf.br/cte` |
| NFS-e nacional 1.01 | `NFSe`, `http://www.sped.fazenda.gov.br/nfse`; somente prestador com identificador |

Para NFe e CTe, somente chaves de acesso com 44 dígitos ASCII são aceitas. Os [schemas oficiais NFe](https://www.nfe.fazenda.gov.br/portal/exibirArquivo.aspx?conteudo=2ZYbFrRFKL8%3D) e [CTe](https://www.cte.fazenda.gov.br/portal/exibirArquivo.aspx?conteudo=2oAI3pZFSWk%3D) também permitem chaves alfanuméricas, cujo suporte depende de evolução futura do Domain e da persistência. Essa restrição é distinta dos identificadores fiscais administrativos, que continuam aceitando letras. Conforme o [schema nacional NFS-e 1.01](https://www.gov.br/nfse/pt-br/biblioteca/documentacao-tecnica/documentacao-atual/esquemas-xsd-v1.01-20260209.zip/@@download/file), o prestador pode ser informado somente por `cNaoNIF`; esse perfil não é suportado aqui e exige revisão futura do modelo e schema.

Os exemplos em `samples/xml/nfe/nfe.xml`, `samples/xml/cte/cte.xml` e `samples/xml/nfse/nfse-nacional.xml` são sintéticos, aceitos pelo processador atual e disponibilizados para testes da API. Demonstram apenas a estrutura mínima extraída: não são documentos completos validados por XSD, não têm assinatura digital necessariamente válida e não representam autorização ou autenticidade fiscal. Na NFS-e, `dhProc` é aproximação de `IssuedAt`. Não há suporte genérico a layouts municipais, DPS isolada, RPS ou eventos.

A leitura proíbe DTD e resolução externa, limita caracteres, profundidade e quantidade de nós e preserva os bytes originais. A Application limita a entrada a 5 MiB por padrão. O processamento valida XML bem-formado e estrutura mínima, mas não valida integralmente o XSD, regras fiscais, assinaturas ou autenticidade. Mapeamento, fontes, limites e demais restrições estão no [ADR 0004](docs/adr/0004-secure-fiscal-xml-processing.md).

Na NFS-e nacional 1.01, `IssuedAt` utiliza `infNFSe/dhProc` como aproximação aprovada: o XSD o descreve como instante de validação da DPS e geração da NFS-e, não como um campo denominado data de emissão. `infDPS/dhEmi` é a emissão da declaração, não da nota. Os filtros por emissão usam `dhProc` nesse perfil.

Os perfis suportados, erros e essa aproximação temporal estão descritos no Swagger da ingestão e no [ADR 0008](docs/adr/0008-http-api-contracts-and-error-handling.md). O processamento não depende de comunicação com a SEFAZ.

## Segurança e produção

Esta configuração de infraestrutura é destinada exclusivamente ao desenvolvimento local: credenciais de PostgreSQL/RabbitMQ e API Keys são carregadas do `.env` não versionado, portas são vinculadas ao loopback e volumes locais preservam dados entre execuções. Operadores com privilégios sobre Docker podem acessar variáveis e credenciais dos containers; `.env` e Compose não são um secret manager. A API e o Swagger usam `Development`; o transporte RabbitMQ não usa TLS. Isso não substitui controles de produção. Um ambiente produtivo requer, entre outros aspectos, gestão segura de segredos, rede e TLS apropriados, controle de acesso, backups testados, monitoramento, política de atualização e planejamento de alta disponibilidade.

Na validação Compose de 2026-12-23, o Worker registrou a ausência da biblioteca nativa opcional `libgssapi_krb5.so.2` do runtime .NET Noble ao abrir conexão PostgreSQL; as conexões, publicação e consumo foram concluídos normalmente. RabbitMQ `4.4.2-management-alpine` também registrou aviso de depreciação do recurso `management_metrics_collection`. As versões e dependências não foram alteradas nesta fase; esses avisos não foram tratados como prova de falha de processamento.
