# ADR 0008: Fundação HTTP, contratos REST e tratamento de erros

- **Status:** Aceito; fundação HTTP implementada nas Fases 6A/6A.1, ingestão na Fase 6B e consultas na Fase 6C. Atualização e exclusão permanecem pendentes.
- **Data:** 2026-12-22

## Contexto

O enunciado exige uma API REST para ingestão, consulta, atualização e exclusão de documentos fiscais. A API não possuía composição HTTP, controllers, documentação interativa, health checks ou tradução padronizada de erros. A Application, a Infrastructure e o Worker já implementam os casos de uso, PostgreSQL, Outbox e mensageria.

Esta decisão aprova a fundação HTTP e a autenticação antes dos endpoints de negócio. Ingestão e consultas foram implementadas nas Fases 6B e 6C; atualização e exclusão continuam planejadas.

## Decisões

### Composição e dependências

- A API usa ASP.NET Core Controllers com `[ApiController]`, `ISender` e DTOs HTTP próprios. Controllers delegam operações à Application; não acessam `DbContext`, regras fiscais ou RabbitMQ.
- A API é composition root e registra `AddApplication()` e `AddInfrastructure()` usando `ConnectionStrings__FiscalDocuments`. Ausência da configuração impede inicialização com mensagem genérica; a connection string não é registrada.
- O `DbContext` e os stores permanecem scoped. A Infrastructure e a API não aplicam migrations no startup.
- `ICurrentActor` é um adaptador scoped ao principal HTTP: somente uma identidade autenticada com claim `NameIdentifier` ou `sub` fornece ator; anônimo ou principal sem claim retorna `null`. A identidade da API Key é criada pelo servidor e não confia em headers de identidade enviados pelo cliente.
- A API não registra publisher, Dispatcher, Consumer ou serviços hosted do Worker. A ingestão futura dependerá da persistência transacional da Outbox, não de uma publicação RabbitMQ síncrona.
- Não são introduzidos mediadores adicionais, AutoMapper, FluentValidation ou abstrações de mensageria.

### Autenticação e autorização

- Usa-se o mecanismo nativo ASP.NET Core `AuthenticationHandler<AuthenticationSchemeOptions>`, com o esquema `ApiKey` e exclusivamente o header `X-Api-Key`. Não são aceitos cookies ou query strings. Chaves ausentes, vazias, repetidas, malformadas, desconhecidas ou maiores que o tamanho suportado resultam em autenticação não realizada; a aplicação retorna 401 com `WWW-Authenticate: ApiKey realm="FiscalDocuments"`, sem diferenciar publicamente as causas.
- `ApiKeyAuthentication:OperationalKey` e `ApiKeyAuthentication:AdministrativeKey` são opções vinculadas à configuração externa (`ApiKeyAuthentication__OperationalKey` e `ApiKeyAuthentication__AdministrativeKey` em variáveis de ambiente). Não há valores padrão. O startup falha com mensagem genérica quando faltam valores, quando não são Base64 canônico de 32 bytes ou quando são iguais. Não são incluídos nos logs ou respostas.
- Há uma chave configurada por perfil. Rotação exige substituir a configuração e reiniciar/reimplantar; não há janela de sobreposição, rotação automatizada ou revogação individual nesta fase.
- A representação recomendada é Base64 de 32 bytes aleatórios criptograficamente, totalizando 44 caracteres. A validação confirma formato e comprimento, mas não consegue provar a entropia ou a origem aleatória da chave; a geração segura e a gestão do segredo são responsabilidade do ambiente.
- A autenticação calcula digests SHA-256 de tamanho fixo e compara ambos os perfis com `CryptographicOperations.FixedTimeEquals`. A chave em si não se torna claim. Isso evita comparação textual ordinária, sem afirmar resistência absoluta a ataques de timing ou a canais laterais.
- O perfil operacional recebe claims server-side `FiscalDocuments.Read` e `FiscalDocuments.Ingest`; o administrativo recebe essas e `FiscalDocuments.Write`. Policies com os mesmos nomes exigem autenticação e a claim correspondente. A fallback policy exige usuário autenticado, de modo que novos endpoints não fiquem anônimos por omissão; endpoints públicos precisam de `[AllowAnonymous]` explícito. Os health checks usam essa exceção.
- `NameIdentifier` é um identificador estável do cliente/perfil (`fiscal-documents:operational` ou `fiscal-documents:administrative`), não o segredo. Uma credencial compartilhada identifica um cliente/perfil, não uma pessoa; responsabilização individual requer credenciais por operador ou mecanismo de identidade mais completo.
- O pipeline de autenticação/autorização é executado antes dos endpoints. Respostas 401 e 403 mantêm Problem Details sanitizado; erros não incluem credenciais, claims arbitrárias, headers ou detalhes internos.

### Rotas e versionamento

As rotas de negócio aprovadas são:

- `POST /api/v1/fiscal-documents`
- `GET /api/v1/fiscal-documents`
- `GET /api/v1/fiscal-documents/{id}`
- `PUT /api/v1/fiscal-documents/{id}`
- `DELETE /api/v1/fiscal-documents/{id}`

As rotas de saúde são `GET /health/live` e `GET /health/ready`, sem versionamento. A rota versionada `/api/v1/fiscal-documents/{id}` substitui a antecipação histórica de `/api/documents/{id}` no ADR 0001; o ADR 0001 permanece preservado como registro histórico.

O método de atualização será PUT porque o Command existente recebe o conjunto completo dos campos administrativos editáveis; `null` nos opcionais significa remoção. A consulta individual fornece ETag forte baseado na versão opaca do store. Atualização e exclusão exigirão `If-Match`; versão desatualizada será 412 e ausência da precondição será 428. A implementação HTTP de atualização e exclusão permanece prevista na Fase 6D.

Não haverá endpoint para download do XML original ou consulta do resumo nesta fase. O resumo é processado assincronamente a partir do XML original; a API não declarará sua disponibilidade imediata nem exporá estados de processamento sem contrato correspondente.

### Ingestão HTTP — Fase 6B

- `POST /api/v1/fiscal-documents` recebe `multipart/form-data` e exige exatamente uma seção de arquivo chamada `file`. Campos, seções ou arquivos adicionais são rejeitados. A policy `FiscalDocuments.Ingest` é aplicada explicitamente, sem depender apenas da fallback policy.
- O controller usa `ISender` para encaminhar `IngestFiscalDocumentCommand`; não acessa `DbContext`, publica no RabbitMQ nem executa regras fiscais. A Application existente mantém parsing, SHA-256, idempotência e gravação transacional de documento, bytes originais e Outbox. A API não registra publisher, Dispatcher ou Consumer.
- `MultipartReader` lê o body em streaming. Um filtro de recurso remove `FormValueProviderFactory`, `FormFileValueProviderFactory` e `JQueryFormValueProviderFactory`, evitando o consumo antecipado/buffering do model binding. Não se usa `IFormFile`, `Request.Form`, nome de arquivo em caminhos ou MIME da parte para determinar o tipo fiscal.
- O conteúdo XML é limitado a 5 MiB (5.242.880 bytes), e o overhead multipart a 64 KiB; o limite total é 5 MiB + 64 KiB. Comprimento informado é pré-validado, mas leitura limitada e sondagem de um byte adicional também protegem requests sem `Content-Length`. Boundary fica limitado a 70 caracteres, seção a 16 headers e 16 KiB de headers. A leitura do request é limitada no servidor quando a feature permite e novamente por stream na aplicação.
- O controller mantém um buffer integral em memória para encaminhar os bytes originais. A `ReadOnlyMemory<byte>` evita uma cópia adicional no controller; Application e processador realizam cópias/allocações conforme os contratos existentes. Portanto, o limite do arquivo não limita o consumo total de memória da requisição a 5 MiB. Não há buffering temporário em disco implementado pelo endpoint.
- O tipo é identificado pelo processador existente, que aceita NFe 4.00, CTe 4.00 e NFS-e nacional 1.01 e preserva as proteções XML do ADR 0004. Não há validação integral de XSD, assinatura digital ou autenticidade fiscal; na NFS-e, `dhProc` é aproximação de `IssuedAt`.
- Documento novo retorna `201 Created` e ID; o `Location` é gerado pela rota nomeada de consulta individual, mantendo URI relativa `/api/v1/fiscal-documents/{id}`. Reenvio idêntico retorna `200 OK` com o ID original. Identidade fiscal existente com conteúdo divergente retorna `409`; entrada/multipart/XML inválido ou tipo não suportado retorna `400`; Content-Type HTTP incompatível retorna `415`; tamanho acima dos limites retorna `413`. A parte pode usar MIME genérico como `application/octet-stream`.
- Erros inesperados continuam tratados pelo `ApiExceptionHandler` sanitizado. Indisponibilidade de PostgreSQL não é mapeada automaticamente a `503`. Requisições canceladas não são transformadas em erro de validação; cancelamento após commit ou falha ao entregar a resposta não desfaz persistência já confirmada. O cliente pode reenviar o XML idêntico para obter o ID.
- Swagger registra request body multipart explícito com `file` binário obrigatório, limite, autenticação, perfis, idempotência, processamento assíncrono e respostas. Swagger UI permanece somente em `Development`.
- Testes HTTP com `WebApplicationFactory` e PostgreSQL descartável exercitam autorização, os três perfis sintéticos, bytes/hash/Outbox, limites, idempotência concorrente, conflito, ausência de RabbitMQ e sanitização. Esses testes não comprovam todos os limites de transporte, desconexão física ou comportamento do Kestrel; tais evidências dependem de host HTTP real.

### Consultas HTTP — Fase 6C

- `GET /api/v1/fiscal-documents` e `GET /api/v1/fiscal-documents/{id}` usam `ISender` para reutilizar `ListFiscalDocumentsQuery` e `GetFiscalDocumentByIdQuery`. Ambos declaram explicitamente `FiscalDocuments.Read`; os perfis operacional e administrativo têm essa permissão. A API não acessa diretamente stores ou `DbContext`.
- A listagem recebe `pageNumber` (padrão 1), `pageSize` (padrão 20, máximo 100), `issuedFrom`, `issuedBefore`, `taxId`, `stateCode` e `type`. Valores inválidos retornam 400 sanitizado; valores numéricos malformados ou fora do tipo inteiro são rejeitados pelo model binding, sem defaults silenciosos. O limite do offset é validado pela Application antes de chegar ao store. Página válida sem resultados retorna 200 com `items` vazio e metadados; `totalPages` é zero sem registros.
- `issuedFrom` é inclusivo e `issuedBefore` exclusivo. A fronteira HTTP aceita timestamp ISO 8601 com ou sem segundos e `Z` ou offset `+/-HH:mm` explícito; valores são comparados por instante UTC, sem interpretar timestamp sem offset no fuso local. A Application rejeita início maior ou igual ao limite superior. Projeções da Infrastructure preservam o offset original da emissão.
- `taxId` é tratado como string, aparado e comparado exatamente com emitente ou destinatário; respeita zeros à esquerda e limite de comprimento existente. Não valida CNPJ, não converte para número e não normaliza pontuação. `stateCode` reutiliza normalização e validação das 27 UFs; documentos com UF nula, incluindo o perfil atual de NFS-e, não correspondem a filtro de UF. Tipos públicos são `NFe`, `CTe` e `NFSe`, aceitos sem distinção entre maiúsculas e minúsculas; números, valores desconhecidos e parâmetros repetidos são recusados.
- A ordenação é emissão descendente e ID ascendente. Filtros, contagem, ordenação e paginação permanecem no banco; store usa `AsNoTracking`, projeções e não materializa conteúdo XML. Contagem e página são consultas separadas, podendo divergir sob concorrência. Não se promete snapshot único ou ordenação arbitrária.
- DTOs HTTP são próprios. Listagem contém ID, tipo público textual, UF, emissão e valor total, omitindo tax IDs por minimização. Detalhe retorna dados cadastrais atuais (incluindo `issuerTaxId` e `recipientTaxId`), data de criação e atualização; omite XML, hash, identidade fiscal interna, versão, auditoria, Outbox e Inbox. A ausência de identificadores da persistência no DTO não altera o modelo interno.
- O GET individual aceita UUID na rota sem constraint de tipo para que valor malformado chegue ao Controller e resulte em 400; UUID vazio também é 400 pelo Handler; UUID válido inexistente é 404. Os erros usam o mapeamento Problem Details existente e não ecoam valores de entrada.
- O GET individual define um ETag forte com o UUID opaco de concorrência já retornado pela Application/Infrastructure, em representação canônica lowercase `D` entre aspas. Não usa `ContentHash`, que identifica o XML imutável, nem cria versão ou coluna nova. A estabilidade e a mudança após atualização são cobertas por teste que invoca o Handler administrativo existente e a persistência PostgreSQL real. Respostas individuais e listas incluem `Cache-Control: no-store`; não há `If-Match`, `If-None-Match` ou cache condicional nesta fase.
- O POST usa `LinkGenerator.GetPathByName` para construir o `Location` pela rota real de detalhe, preservando a URI relativa contratual. Teste HTTP integrado envia XML sintético, recebe 201, extrai ID/Location e consulta a URL com 200 e ETag.
- Swagger documenta os dois GETs, policy/API Key, parâmetros, defaults/limites, nomes públicos dos tipos, semântica de filtros, DTOs, metadados, status e headers. A documentação informa que taxId não valida CNPJ, que UF pode ser nula em NFS-e, que dados são cadastrais atuais, que contagem e página podem divergir, e que upstreams precisam evitar logs de query strings sensíveis.
- Testes HTTP usam `WebApplicationFactory`, Testcontainers PostgreSQL descartável e XMLs sintéticos. Cobrem perfis, autorização, paginação incluindo overflow, filtros, Problem Details, DTOs, offset, ETag, Swagger e resolução do Location. Não comprovam transporte no Kestrel real; limites HTTP, desconexão e comportamento direto do servidor permanecem na Fase 6F.

### Erros e validação

As respostas seguem RFC 9457 Problem Details. `AddProblemDetails`, `UseExceptionHandler` e `UseStatusCodePages` cobrem falhas inesperadas e respostas HTTP sem corpo. Um `IExceptionHandler` retorna 500 genérico, registra somente um evento seguro e `TraceId`, sem serializar ou registrar o objeto de exceção. Cancelamentos de requisição não são transformados em erro de negócio.

Problem Details inclui `type`, `title`, `status`, `detail`, `instance`, `traceId` e código estável. `instance` contém somente o caminho, sem query string. Model binding retorna uma mensagem genérica sem refletir chaves, valores ou mensagens recebidos.

O mapeamento de resultados da Application é explícito: entrada inválida, documento vazio, XML inválido e tipo não suportado 400; conteúdo grande demais 413; documento inexistente 404; conflito de identidade fiscal 409; conflito de versão 412; operação administrativa não autorizada 403. A ingestão e as consultas usam os contratos aprovados; atualização e exclusão continuam pendentes. `TimestampNotIncreasing` permanece sem mapeamento: seu Handler detecta `TimeProvider.GetUtcNow()` não estritamente posterior a `UpdatedAt`. A recuperabilidade e o status apropriado não foram estabelecidos; não se presume 503. 503 é reservado a dependências indisponíveis ou resultados transitórios explicitamente classificados.

SQL, XML, stack traces, connection strings, credenciais, identificadores fiscais, valores de entrada, query strings e detalhes da Outbox/Inbox não são incluídos nos erros.

### Health checks

- `/health/live` verifica somente a capacidade básica do processo e permanece acessível sem dependências.
- `/health/ready` verifica PostgreSQL, ausência de migrations pendentes e presença das tabelas requeridas. A verificação é somente leitura, tem timeout de três segundos e respeita cancelamento. Respostas contêm somente o estado geral.
- Falhas de conexão, migrations ou schema tornam readiness indisponível sem expor exceções. RabbitMQ não é dependência de prontidão da API.

### Swagger/OpenAPI

Swagger UI é disponibilizado somente em `Development`, usando `Swashbuckle.AspNetCore` 11.0.1. O grafo restaurado inclui `Swashbuckle.AspNetCore.Swagger`, `SwaggerGen` e `SwaggerUI` 11.0.1, `Microsoft.OpenApi` 3.11.0 e `Microsoft.Extensions.ApiDescription.Server` 10.0.0; a API compila com o namespace OpenAPI correspondente. `Microsoft.AspNetCore.Mvc.Testing` 10.0.16 é dependência exclusiva de IntegrationTests para `WebApplicationFactory` e traz `Microsoft.AspNetCore.TestHost`, `Microsoft.Extensions.DependencyModel` e `Microsoft.Extensions.Hosting` 10.0.16. Os pacotes diretos e `Microsoft.OpenApi` declaram MIT nos manifests NuGet. As versões são gerenciadas por Central Package Management e a auditoria NuGet atual não encontrou vulnerabilidades conhecidas. Filtros de operação descrevem ingestão e consultas; os contratos de atualização e exclusão serão documentados quando implementados nas fases 6D–6E.

O documento OpenAPI declara API Key no header `X-Api-Key` e um security requirement para operações protegidas. O botão Authorize permite uso temporário no Swagger UI; `PersistAuthorization` permanece desativado. A credencial continua acessível ao contexto da página enquanto usada. Os filtros de operação documentam multipart de ingestão, parâmetros de consulta, semântica, status, ETag e `Cache-Control: no-store`. Os health checks são explicitamente anônimos e não têm autenticação no endpoint; nesta fundação eles não aparecem como operações de negócio no documento OpenAPI.

### Testes e limites de segurança

NUnit e `WebApplicationFactory` exercitam configuração válida e inválida, chaves distintas, 401/403, policies, fallback, claims, `ICurrentActor`, headers de identidade forjados, cancelamento, logs, Swagger e health checks. Os testes de ingestão também verificam upload multipart, perfis fiscais sintéticos, limites de arquivo/body, preservação, Outbox, concorrência idempotente, ausência de dependência do RabbitMQ e erros sanitizados. Os endpoints de autorização usados para teste são definidos somente no assembly de IntegrationTests. Testes PostgreSQL usam somente containers descartáveis para verificar persistência; nenhum banco de desenvolvimento recebe migrations. Testes de arquitetura garantem que a API não referencia Worker nem RabbitMQ.Client.

A API autentica clientes por credenciais compartilhadas e aplica autorização, mas ainda não expõe endpoints de negócio. O filtro `Microsoft.AspNetCore.Hosting.Diagnostics` é configurado a partir de Warning para evitar que logs informativos padrão registrem caminhos com query strings; headers não são registrados pelo handler e o middleware de HTTP logging não é habilitado. O `ApiExceptionHandler` não serializa exceções. Mudanças futuras em provedores ou níveis de log precisam preservar essa revisão e os testes de ausência de credenciais em logs. Requisições nunca devem transportar chaves em URLs.

Swagger ou documentação de uso interno não substituem autorização. Ambientes reais exigem HTTPS, gestão segura e rotação de segredos e controles de rede. A API Key compartilhada não fornece identidade individual, revogação por operador ou responsabilização pessoal; não torna a API pronta para exposição irrestrita à internet nem constitui declaração de conformidade integral com a LGPD.

## Consequências

A fundação centraliza composição, erros e saúde sem mover regras da Application ou acoplar o host HTTP ao broker. A ingestão mantém o multipart limitado e a Outbox transacional sem publicar na requisição. O readiness evita declarar uma API utilizável quando o banco está conectado, mas as migrations/tabelas necessárias não estão disponíveis. As rotas aprovadas e o modelo de erros orientam as próximas fases sem expor endpoints incompletos.

O processo da API requer conexão PostgreSQL e duas chaves distintas desde a inicialização. O Swagger inicial documenta o mecanismo de autenticação, mas não endpoints fiscais ainda inexistentes. A ausência de TLS configurado, identidade individual e endpoints de negócio limita a API a desenvolvimento controlado.

## Histórico

O ADR 0001 antecipava `PUT /api/documents/{id}`. Nesta decisão foi aprovada a adoção de `/api/v1/fiscal-documents/{id}` e versionamento por rota; o contexto anterior permanece no ADR 0001.

## Referências

- [RFC 9457 — Problem Details for HTTP APIs](https://www.rfc-editor.org/rfc/rfc9457.html)
- [ASP.NET Core: tratamento de erros de API](https://learn.microsoft.com/aspnet/core/fundamentals/error-handling-api)
- [ASP.NET Core: health checks](https://learn.microsoft.com/aspnet/core/host-and-deploy/health-checks)
- [ASP.NET Core: Authentication](https://learn.microsoft.com/aspnet/core/security/authentication/)
- [AuthenticationHandler<TOptions>](https://learn.microsoft.com/dotnet/api/microsoft.aspnetcore.authentication.authenticationhandler-1)
- [CryptographicOperations.FixedTimeEquals](https://learn.microsoft.com/dotnet/api/system.security.cryptography.cryptographicoperations.fixedtimeequals)
- [Swashbuckle.AspNetCore 11.0.1 no NuGet](https://www.nuget.org/packages/Swashbuckle.AspNetCore/11.0.1)
- [Licença MIT do Swashbuckle](https://github.com/domaindrivendev/Swashbuckle.AspNetCore/blob/v11.0.1/LICENSE)
- [Microsoft.AspNetCore.Mvc.Testing 10.0.16 no NuGet](https://www.nuget.org/packages/Microsoft.AspNetCore.Mvc.Testing/10.0.16)
- [Licença MIT do ASP.NET Core](https://github.com/dotnet/aspnetcore/blob/v10.0.16/LICENSE.txt)
