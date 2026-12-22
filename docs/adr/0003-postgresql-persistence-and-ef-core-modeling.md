# ADR 0003: Modelagem PostgreSQL e EF Core

- **Status:** Aceito para a modelagem e os stores; cenários selecionados foram validados com PostgreSQL real na fase 3C.
- **Data:** 2026-12-21

## Contexto e decisão

PostgreSQL oferece transações, restrições e índices para a identidade e os padrões de consulta do projeto. A Infrastructure usa EF Core e EF Core Relational **10.0.16**, EF Core Design **10.0.16**, provider Npgsql **10.0.4** e ferramenta local dotnet-ef **10.0.16**, fixados via Central Package Management ou manifesto de ferramentas. O provider aceita EF Core Relational 10.0.15 ou superior dentro da linha 10; a referência explícita a 10.0.16 alinha a versão também nos projetos consumidores. EF Core e ferramenta são MIT; o provider usa PostgreSQL License. Auditoria do grafo não apontou vulnerabilidades conhecidas na data desta decisão; isso não garante segurança futura.

A Infrastructure referencia Application e Domain, sem expor EF, `DbContext` ou `IQueryable` à Application. A API e o Worker ainda não registram ou usam a Infrastructure. Na fase 3A não havia stores nem transações de casos de uso implementados; a evolução da fase 3B está descrita abaixo.

## Mapeamento e invariantes

O mapeamento direto do agregado exigiria materialização de estado encapsulado e de value objects sem setters públicos; o construtor existente recebe um snapshot administrativo, não uma propriedade mapeável. Foi escolhido um modelo relacional separado e conversão explícita. A alternativa aumenta duplicação e exige manutenção dos mapeadores, mas mantém o Domain independente do ORM e permite projeções futuras sem XML.

Com aprovação explícita, `FiscalDocument.Reconstitute` preserva ID, timestamps e invariantes. O mapeador reconstrói os value objects e rejeita identidade ou dados persistidos não canônicos, em vez de normalizá-los silenciosamente. A validação também passou a rejeitar UTF-16 malformado nos componentes NFSe, identificadores e descrição, além de NUL na descrição. Na Application, ator e motivo rejeitam NUL e UTF-16 malformado; o filtro de identificador rejeita UTF-16 malformado. Essas restrições são necessárias para textos PostgreSQL em UTF-8. Ator inválido resulta em `UnauthorizedAdministrativeOperation`; motivo ou filtro inválido resulta em `InvalidInput`. O banco precisa usar encoding UTF-8.

## Modelo relacional

| Tabela | Campos e responsabilidades |
|---|---|
| `fiscal_documents` | `id` UUID PK; `document_type` inteiro; `fiscal_identity` texto canônico; `content_hash` texto; `issuer_tax_id`, `recipient_tax_id`, `state_code`; `issued_at_utc_ticks`, `issued_at_offset_minutes`; `total_amount`; `description`; `created_at_utc_ticks`, `updated_at_utc_ticks`; `version` UUID. Opcionais permanecem nulos. |
| `fiscal_document_contents` | `document_id` UUID PK/FK e `original_content` bytea não vazio. FK com cascade remove o conteúdo junto ao documento. |
| `administrative_audits` | `audit_id` UUID PK; `document_id` UUID lógico; `changed_by`; `changed_at_utc_ticks`; `changed_fields` integer[]; `reason`. Sem valores anteriores ou novos. |
| `outbox_messages` | `event_id` UUID PK; `document_id` UUID lógico; `event_type`; `event_version`; `occurred_at_utc_ticks`; `payload` jsonb; `processed_at_utc_ticks` opcional. |

Auditoria e Outbox não têm FK para o documento: seus registros não impedem exclusão física nem são removidos por cascade. Perde-se integridade referencial automática; os stores validam as relações relevantes e preparam a gravação atômica nas respectivas transações. Não há política legal de retenção definida.

CHECKs rejeitam UUID vazio nos identificadores de documento, auditoria e evento, nas referências lógicas de auditoria e Outbox e na versão. O `document_id` do conteúdo não pode ser vazio porque sua FK obrigatória aponta para um documento cujo ID não pode ser vazio. A leitura da versão e a reconstituição rejeitam versão vazia; o EF usa acesso pela propriedade para preservar essa validação na materialização. Os testes reais verificam exemplos de IDs e versão vazios, não todas as combinações possíveis.

O payload deve conter somente os dados necessários de `FiscalDocumentIngested`, nunca o agregado ou XML. O tipo `jsonb` não impõe sozinho essa minimização. Na fase 3A a tabela não serializava contratos nem implementava a persistência transacional da Outbox. A política inicialmente deixada em aberto foi decidida na fase 3B, conforme a seção de evolução abaixo. Não há publicação ou garantia de entrega nesta fase.

## Identidade e hash

`fiscal_identity` armazena a representação canônica, com tipo em coluna separada. NFe/CTe preservam 44 dígitos e zeros iniciais; NFSe preserva componentes e comprimentos UTF-16, inclusive caracteres delimitadores nos componentes. O parser lê comprimentos, reconstrói pelo Domain e compara a representação ordinalmente. `ux_fiscal_documents_type_identity` garante unicidade do par; `ux_fiscal_documents_content_hash` garante unicidade do SHA-256 hexadecimal minúsculo, validado também por CHECK. SHA-256 identifica duplicatas exatas conforme política existente, não autenticidade fiscal. A exclusão física libera as duas chaves.

As colunas de identidade, hash, identificadores e UF usam collation PostgreSQL `C`. Com UTF-8 e texto Unicode bem formado, igualdade binária corresponde à igualdade ordinal do Domain, inclusive sensibilidade a caixa e sem normalização Unicode. Isso não afirma equivalência de ordenação UTF-8 e UTF-16.

A identidade NFSe máxima ocupa 654 unidades UTF-16 e até 1.934 bytes UTF-8, incluindo prefixos e comprimentos. No PostgreSQL com blocos padrão de 8 KiB isso cabe no limite típico de entrada B-tree, com margem para a outra coluna e o overhead. Esse limite depende da configuração e versão do servidor: instalações com outros tamanhos de bloco precisam ser avaliadas e testadas antes de uso. `varchar` limita caracteres PostgreSQL, não unidades UTF-16; validações do Domain continuam necessárias. Não se usa hash de identidade como substituto da igualdade. SQL direto pode inserir conteúdo não canônico; acesso de escrita deve ser restrito e as validações do mapeador não substituem todas as regras do Domain.

## Valores e tempo

O valor monetário é `numeric` sem escala fixa, com CHECK para escala de 0 a 28 e coeficiente absoluto até `79228162514264337593543950335`, limites explícitos de `System.Decimal`. Isso evita arredondamento automático de uma coluna com escala fixa e acomoda valores negativos, zero, nulo e todos os valores do Domain. Uma escala fixa 28 pode produzir representações que o conversor Npgsql não consegue reconstruir para números com muitos dígitos significativos. A fase 3C testa igualdade numérica no round-trip de extremos e valores representativos, inclusive entrada com zeros decimais à direita, além da rejeição de um valor fora do limite. Igualdade numérica não comprova preservação da escala decimal; a escala e a representação textual original não são requisitos nem são comprovadas por esses testes.

Todos os instantes são ticks UTC de 100 ns em `bigint`, contados desde 0001-01-01. Emissão inclui `smallint` com offset original em minutos. O par permite reconstruir instante e offset sem perda de ticks, e CHECK limita offset, intervalo UTC e data local. O Domain compara `DateTimeOffset` pelo instante: ticks UTC zero são rejeitados mesmo quando o offset é positivo. O CHECK de emissão também exige pelo menos um tick, aceita offsets de -840 a +840 minutos e exige que a data local permaneça no intervalo .NET. Criação e atualização usam ticks UTC, com atualização estritamente posterior à criação. Auditoria e eventos também usam ticks UTC. Filtros e ordenação futuros devem usar o instante UTC, não o offset.

Essa escolha evita perda da precisão de 100 ns no `timestamptz` de microssegundos e evita tornar atualizações distintas indistinguíveis, sem inventar timestamps. Em troca, SQL e ferramentas comuns não mostram datas diretamente e precisam de conversão explícita; operadores devem cuidar dos limites e da época .NET. A conversão em memória não comprova round-trip no banco.

## Concorrência, XML e índices

`version` é UUID opaco, gerado pela aplicação e configurado como concurrency token não gerado pelo banco. O store compara a versão anterior na atualização/exclusão e cria nova versão em cada mutação efetiva. UUID evita dependência de `UpdatedAt`, limita acoplamento a `xmin` e não tem overflow numérico; colisões são extremamente improváveis, não impossíveis. Não há retry automático de atualizações; cenários concorrentes com contextos independentes são testados no PostgreSQL real.

O XML é `bytea` separado dos campos administrativos, sem conversão de encoding ou normalização. O relacionamento permite exclusão em cascata e não inclui o conteúdo automaticamente em projeções futuras. O limite de ingestão configurável é aplicado pela Application, atualmente 5 MiB por padrão; não há limite fixo novo no banco. A tabela, sozinha, não garante que o store grave documento, XML e evento na mesma transação.

Além das PKs, os índices são: par único tipo/identidade (também prefixo para tipo), hash único, emissão descendente/ID ascendente, UF, emitente, destinatário, auditoria por documento/instante e eventos pendentes por instante/ID com filtro parcial. Atendem aos filtros previstos sem criar todas as combinações; custos de escrita, seletividade e planos de execução ainda não foram medidos.

## Migrations, configuração e proteção

A migration inicial e o snapshot são gerados por dotnet-ef local; `has-pending-model-changes` verifica divergências do modelo. A ferramenta local está fixada em `10.0.16`, compatível com EF Core `10.0.16`. O factory de design-time prioriza `ConnectionStrings__FiscalDocuments`; para o banco local, aceita `POSTGRES_DB`, `POSTGRES_USER`, `POSTGRES_PASSWORD` e `POSTGRES_PORT`, resolvidos pelos scripts a partir do ambiente efetivo do Docker Compose e convertidos com `NpgsqlConnectionStringBuilder`. Sem qualquer configuração de conexão, continua permitindo gerar modelo e SQL sem conectar. Os scripts usam `dotnet ef database update`, que aplica somente migrations pendentes, e são seguros para repetição; não há aplicação automática na inicialização da API ou do Worker. SQL deve ser revisado antes de aplicação controlada em outro banco autorizado. O caminho `Down` remove as tabelas e seus dados; não executá-lo inadvertidamente.

A revisão da fase 3A atualizou a migration inicial mantendo seu identificador. Se alguma cópia anterior já tiver sido aplicada em um banco, o histórico do EF não aplicará automaticamente os novos CHECKs: será necessária uma migration corretiva revisada, ou recriação de banco descartável expressamente autorizada. Nenhum banco foi alterado nesta revisão.

`AddInfrastructure` recebe a connection string externa, registra `DbContext` com lifetime scoped e rejeita `Include Error Detail` ou `Log Parameters` habilitados. `EnableSensitiveDataLogging` não é habilitado. Esses controles não substituem configuração segura de logging de EF/Npgsql: não registrar parâmetros, exceções contendo dados, XML, hash, identificadores, motivos ou credenciais. A tradução implementada de erros usa SQLSTATE e nomes de constraints, não mensagens que possam conter valores.

O Compose local limita portas a loopback, mas não implementa criptografia dos dados no volume nem TLS. Em produção são necessários criptografia em repouso e backups, TLS e validação de certificados em trânsito, segredos gerenciados, privilégios mínimos e controle de acesso/auditoria apropriados. Nenhuma criptografia própria foi adicionada.

## Limitações e próximos passos

Os testes sem banco usam o provider Npgsql para metadados, SQL gerado, classificação e mapeamentos em memória e não comprovam comportamento relacional. A fase 3C acrescenta testes PostgreSQL real isolados por Testcontainers, descritos abaixo. Publicação da Outbox e mensageria continuam futuras.

O plano original da fase 3C previa os cenários abaixo. A validação efetivamente realizada está descrita na seção de evolução; nem todas as combinações originalmente previstas foram testadas:

- Round-trip efetivo pelo Npgsql de `decimal.MaxValue`, `decimal.MinValue`, menor decimal positivo, valores negativos, zeros decimais à direita e nulo; rejeição de valores não representáveis por `decimal` e verificação do CHECK.
- Identidade NFSe com tamanho máximo em bytes UTF-8; caracteres suplementares; diferença de caixa; formas Unicode canonicamente equivalentes, porém ordinalmente distintas; zeros à esquerda; e rejeição de duplicidades reais.
- Timestamps no mínimo e máximo, ticks UTC zero, offsets extremos e combinações de instante/offset fora do intervalo local; rejeição de UUIDs vazios, concorrência e atomicidade.

## Evolução: stores da fase 3B

`FiscalDocumentIngestionStore`, `FiscalDocumentReadStore` e `FiscalDocumentAdministrativeStore` implementam os contratos específicos da Application e são registrados como scoped por `AddInfrastructure`. A partir da fase 6A, a API registra `AddApplication()` e `AddInfrastructure()` em seu composition root, sem aplicar migrations automaticamente. A API ainda não expõe os endpoints fiscais; parser, publisher e consumer são executados nos componentes e hosts descritos nos ADRs 0004–0007.

### Ingestão e Outbox

As buscas por hash e por tipo/identidade filtram no banco, sem tracking ou XML. A criação copia os bytes recebidos e grava documento, conteúdo e evento por um único `SaveChangesAsync`, usando a atomicidade transacional oferecida pelo EF Core/PostgreSQL. A composição deve manter habilitadas as transações automáticas do EF Core para essas gravações. Não há chamada externa na transação. Após sucesso ou falha, somente as três entidades criadas pela operação são destacadas, sem limpar indiscriminadamente o contexto.

Somente `UniqueViolation` dos índices `ux_fiscal_documents_content_hash` e `ux_fiscal_documents_type_identity` é classificada. Após a falha e rollback automático, uma consulta sem tracking obtém ambos os possíveis conflitos em um único snapshot de consulta: hash encontrado retorna o documento existente; caso contrário, identidade encontrada retorna conflito. Isso preserva a precedência de hash da Application mesmo se ambos os índices estiverem envolvidos. Se a linha conflitante desapareceu por exclusão concorrente, é feita no máximo uma nova tentativa de gravação; sem evidência após a segunda falha, a exceção é propagada. Uma exclusão posterior à consulta pode alterar o estado novamente; o resultado descreve o estado observado, não uma reserva do documento.

O evento usa `event_type` estável `fiscal_document_ingested`. O JSON contém somente `eventId`, `documentId`, `documentType` (valor numérico explícito do enum), `occurredAt` (ISO 8601 UTC) e `eventVersion`. O evento produzido atualmente é versão 1; versões positivas são preservadas, e qualquer mudança futura de formato exige evolução deliberada do contrato e dos consumidores. A tabela armazena o evento com o documento, mas não publica, faz polling nem confirma entrega.

### Leituras e atualizações

Detalhes e listagem projetam apenas os campos necessários, sem XML, auditoria ou Outbox. Filtros são aplicados no banco, com igualdade exata de emitente **ou** destinatário e intervalo de emissão `[início, fim)` em ticks UTC. A ordenação é emissão descendente e ID ascendente; `Skip`/`Take` também ocorrem no banco. A contagem e a página são consultas separadas, sem isolamento adicional: escritas concorrentes podem fazer a contagem diferir da página observada.

`GetForChangeAsync` usa `AsNoTracking` e reconstitui o agregado destacado. A versão opaca é UUID não vazio em formato `D` minúsculo; variantes textuais diferentes não são equivalentes ordinalmente. A Application chama `UpdateAsync` somente após o Domain indicar alteração efetiva; o store não compara novamente os valores antigos. A atualização marca apenas os campos administrativos, `UpdatedAt` e a nova versão como modificados, usando a versão esperada como `OriginalValue` do concurrency token. O UUID novo é candidato antes da gravação e só é devolvido em caso de sucesso. A auditoria recebida, sem valores anteriores/novos, é inserida no mesmo `SaveChangesAsync`; seu documento e instante são verificados contra o agregado.

Após `DbUpdateConcurrencyException`, documento e auditoria da operação são destacados e uma consulta sem tracking classifica ausência ou conflito. Exclusões concorrentes podem alterar o resultado depois dessa consulta; ele reflete o estado observado. Não há retry de atualização que substitua a versão do cliente.

### Exclusão

Com aprovação explícita, a exclusão executa `DELETE` do documento condicionado por ID e versão e remove apenas eventos pendentes (`processed_at_utc_ticks IS NULL`) na mesma transação explícita. A FK remove o XML; auditorias e eventos processados permanecem. Versão obsoleta ou ausência não remove eventos. A identidade e o hash ficam disponíveis para reingestão com novo documento e evento.

A Application exige um ator válido antes da exclusão; autenticação e autorização concretas ainda deverão ser implementadas na API. O contrato do store recebe ID, versão esperada e token de cancelamento, sem ator ou instante. Não existe auditoria durável específica de exclusão: sua ausência é decisão de escopo, pois o enunciado não a exige; ela poderá ser considerada como melhoria futura. Auditorias de atualizações anteriores permanecem preservadas. Eventos já publicados ou em publicação não podem ser revogados: o consumidor futuro deve tratar documento inexistente como terminal e nunca recriá-lo.

A necessidade de um índice da Outbox por `document_id` para a remoção de eventos pendentes poderá ser avaliada futuramente com planos e medições reais; nenhum índice foi adicionado nesta fase.

### Fronteiras e segurança

Escritas exigem contexto sem alterações pendentes e sem transação EF ou ambiente preexistente: isso evita gravar alterações alheias ou retornar sucesso antes do commit de um chamador externo. O contexto scoped não é thread-safe. Em cancelamento ou falha, a exceção é propagada; a transação explícita é descartada, permitindo rollback sem depender do token já cancelado. Falha durante commit pode deixar o resultado desconhecido; reenvio deve consultar a idempotência. Não se afirma exactly-once.

Os stores não adicionam logs nem analisam mensagens textuais de erros. A composição definitiva deve configurar logging de EF Core/Npgsql e tratamento centralizado para não registrar parâmetros, objetos ou exceções que contenham dados sensíveis. Desabilitar `EnableSensitiveDataLogging`, `Include Error Detail` e `Log Parameters` é necessário, mas não garante por si só a segurança de todas as mensagens ou provedores de log.

### Validação da fase 3C

A fixture NUnit `PostgreSql` inicia um container descartável `postgres:17.12-bookworm` com Testcontainers.PostgreSql 4.17.0 (MIT), porta dinâmica em loopback e senha aleatória. Aplica a migration existente em banco vazio; o container é compartilhado por uma fixture não paralela, que limpa as tabelas entre testes. Contextos independentes e barreiras assíncronas permitem concorrência dentro dos testes. Em falha normal, a fixture descarta o container; o resource reaper do Testcontainers cobre interrupções do processo. O padrão do módulo desativa durabilidade; a fixture reabilita `fsync`, `full_page_writes` e `synchronous_commit`, sem simular falhas de energia ou de disco.

Os testes verificam catálogo e migration, índices únicos, constraints representativas, ingestão de três tipos, bytes e payload, duplicidade e conflito concorrentes, precedência do hash, consultas e projeções, atualização concorrente, auditoria, exclusão concorrente e reingestão. Falhas reais de documento, conteúdo, Outbox e auditoria verificam rollback; uma trigger temporária no banco descartável verifica rollback da exclusão. Também são exercitados reuso do contexto após falhas conhecidas, proteção contra transações preexistentes, limites decimais, Unicode, offset e ticks. Logs EF/Npgsql capturados em uma falha real não apresentaram os marcadores sintéticos testados.

Esses resultados não comprovam segurança de todas as configurações de logging, falhas de commit com resultado desconhecido, recuperação após crash, desempenho ou comportamento de um publisher ou consumidor ainda inexistentes. Após uma exceção não conhecida ou falha durante commit, o contexto e o resultado da operação não devem ser presumidos seguros: descarte o contexto e reconcilie o estado persistido. Autenticação, autorização e tratamento HTTP seguem pendentes. Docker é exigido para esses testes, não para executar a aplicação final com serviços fornecidos por outros meios.

## Referências

- [EF Core 10](https://learn.microsoft.com/ef/core/what-is-new/ef-core-10.0/whatsnew)
- [Provider PostgreSQL para EF Core](https://www.npgsql.org/efcore/)
- [Licença do EF Core](https://github.com/dotnet/efcore/blob/main/LICENSE.txt)
- [Licença do Npgsql](https://github.com/npgsql/npgsql/blob/main/LICENSE.txt)
- [Tipos numéricos PostgreSQL](https://www.postgresql.org/docs/17/datatype-numeric.html)
- [Índices B-tree PostgreSQL](https://www.postgresql.org/docs/17/btree.html)
- [Conversão numérica Npgsql 10.0.4](https://github.com/npgsql/npgsql/blob/v10.0.4/src/Npgsql/Internal/Converters/Primitive/PgNumeric.cs)
