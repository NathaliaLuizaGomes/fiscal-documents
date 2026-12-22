# ADR 0008: Fundação HTTP, contratos REST e tratamento de erros

- **Status:** Aceito e implementado parcialmente nas Fases 6A e 6A.1; endpoints de negócio permanecem pendentes.
- **Data:** 2026-12-22

## Contexto

O enunciado exige uma API REST para ingestão, consulta, atualização e exclusão de documentos fiscais. A API ainda não possuía composição HTTP, controllers, documentação interativa, health checks ou tradução padronizada de erros. A Application, a Infrastructure e o Worker já implementam os casos de uso, PostgreSQL, Outbox e mensageria.

Esta decisão aprova a fundação HTTP e a autenticação antes dos endpoints de negócio. Nenhuma rota fiscal é exposta neste estágio.

## Decisões

### Composição e dependências

- A API usa ASP.NET Core Controllers com `[ApiController]`, `ISender` e DTOs HTTP próprios. Controllers futuros delegarão operações à Application; não acessam `DbContext`, regras fiscais ou RabbitMQ.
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

O método de atualização será PUT porque o Command existente recebe o conjunto completo dos campos administrativos editáveis; `null` nos opcionais significa remoção. A consulta individual fornecerá ETag baseado na versão opaca do store. Atualização e exclusão exigirão `If-Match`; versão desatualizada será 412 e ausência da precondição será 428. A implementação dos contratos HTTP de negócio está prevista nas fases 6B–6D.

Não haverá endpoint para download do XML original ou consulta do resumo nesta fase. O resumo é processado assincronamente a partir do XML original; a API não declarará sua disponibilidade imediata nem exporá estados de processamento sem contrato correspondente.

### Erros e validação

As respostas seguem RFC 9457 Problem Details. `AddProblemDetails`, `UseExceptionHandler` e `UseStatusCodePages` cobrem falhas inesperadas e respostas HTTP sem corpo. Um `IExceptionHandler` retorna 500 genérico, registra somente um evento seguro e `TraceId`, sem serializar ou registrar o objeto de exceção. Cancelamentos de requisição não são transformados em erro de negócio.

Problem Details inclui `type`, `title`, `status`, `detail`, `instance`, `traceId` e código estável. `instance` contém somente o caminho, sem query string. Model binding retorna uma mensagem genérica sem refletir chaves, valores ou mensagens recebidos.

O mapeamento de resultados da Application é explícito: entrada inválida, documento vazio, XML inválido e tipo não suportado 400; conteúdo grande demais 413; documento inexistente 404; conflito de identidade fiscal 409; conflito de versão 412; operação administrativa não autorizada 403. A ingestão nova/idempotente, consultas, atualização e exclusão seguirão os contratos HTTP aprovados. `TimestampNotIncreasing` permanece sem mapeamento: seu Handler detecta `TimeProvider.GetUtcNow()` não estritamente posterior a `UpdatedAt`. A recuperabilidade e o status apropriado não foram estabelecidos; não se presume 503. 503 é reservado a dependências indisponíveis ou resultados transitórios explicitamente classificados.

SQL, XML, stack traces, connection strings, credenciais, identificadores fiscais, valores de entrada, query strings e detalhes da Outbox/Inbox não são incluídos nos erros.

### Health checks

- `/health/live` verifica somente a capacidade básica do processo e permanece acessível sem dependências.
- `/health/ready` verifica PostgreSQL, ausência de migrations pendentes e presença das tabelas requeridas. A verificação é somente leitura, tem timeout de três segundos e respeita cancelamento. Respostas contêm somente o estado geral.
- Falhas de conexão, migrations ou schema tornam readiness indisponível sem expor exceções. RabbitMQ não é dependência de prontidão da API.

### Swagger/OpenAPI

Swagger UI é disponibilizado somente em `Development`, usando `Swashbuckle.AspNetCore` 11.0.1. O grafo restaurado inclui `Swashbuckle.AspNetCore.Swagger`, `SwaggerGen` e `SwaggerUI` 11.0.1, `Microsoft.OpenApi` 3.11.0 e `Microsoft.Extensions.ApiDescription.Server` 10.0.0; a API compila com o namespace OpenAPI correspondente. `Microsoft.AspNetCore.Mvc.Testing` 10.0.16 é dependência exclusiva de IntegrationTests para `WebApplicationFactory` e traz `Microsoft.AspNetCore.TestHost`, `Microsoft.Extensions.DependencyModel` e `Microsoft.Extensions.Hosting` 10.0.16. Os pacotes diretos e `Microsoft.OpenApi` declaram MIT nos manifests NuGet. As versões são gerenciadas por Central Package Management e a auditoria NuGet atual não encontrou vulnerabilidades conhecidas. A documentação detalhada dos endpoints será feita nas fases 6B–6E.

O documento OpenAPI declara API Key no header `X-Api-Key` e um security requirement para operações protegidas. O botão Authorize permite uso temporário no Swagger UI; `PersistAuthorization` permanece desativado. A credencial continua acessível ao contexto da página enquanto usada. Os health checks são explicitamente anônimos e não têm autenticação no endpoint; nesta fundação eles não aparecem como operações de negócio no documento OpenAPI.

### Testes e limites de segurança

NUnit e `WebApplicationFactory` exercitam configuração válida e inválida, chaves distintas, 401/403, policies, fallback, claims, `ICurrentActor`, headers de identidade forjados, cancelamento, logs, Swagger e health checks. Os endpoints de autorização usados para teste são definidos somente no assembly de IntegrationTests. Testes PostgreSQL usam somente containers descartáveis para verificar schema migrado e banco conectado sem schema; nenhum banco de desenvolvimento recebe migrations. Testes de arquitetura garantem que a API não referencia Worker nem RabbitMQ.Client.

A API autentica clientes por credenciais compartilhadas e aplica autorização, mas ainda não expõe endpoints de negócio. O filtro `Microsoft.AspNetCore.Hosting.Diagnostics` é configurado a partir de Warning para evitar que logs informativos padrão registrem caminhos com query strings; headers não são registrados pelo handler e o middleware de HTTP logging não é habilitado. O `ApiExceptionHandler` não serializa exceções. Mudanças futuras em provedores ou níveis de log precisam preservar essa revisão e os testes de ausência de credenciais em logs. Requisições nunca devem transportar chaves em URLs.

Swagger ou documentação de uso interno não substituem autorização. Ambientes reais exigem HTTPS, gestão segura e rotação de segredos e controles de rede. A API Key compartilhada não fornece identidade individual, revogação por operador ou responsabilização pessoal; não torna a API pronta para exposição irrestrita à internet nem constitui declaração de conformidade integral com a LGPD.

## Consequências

A fundação centraliza composição, erros e saúde sem mover regras da Application ou acoplar o host HTTP ao broker. O readiness evita declarar uma API utilizável quando o banco está conectado, mas as migrations/tabelas necessárias não estão disponíveis. As rotas aprovadas e o modelo de erros orientam as próximas fases sem expor endpoints incompletos.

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
