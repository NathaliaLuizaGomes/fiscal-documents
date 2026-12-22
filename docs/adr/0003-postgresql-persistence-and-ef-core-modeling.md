# ADR 0003: Modelagem PostgreSQL e EF Core

- **Status:** Aceito para a estrutura da fase 3A; operações concretas e validação em PostgreSQL permanecem pendentes.
- **Data:** 2026-12-21

## Contexto e decisão

PostgreSQL oferece transações, restrições e índices para a identidade e os padrões de consulta do projeto. A Infrastructure usa EF Core e EF Core Relational **10.0.16**, EF Core Design **10.0.16**, provider Npgsql **10.0.4** e ferramenta local dotnet-ef **10.0.16**, fixados via Central Package Management ou manifesto de ferramentas. O provider aceita EF Core Relational 10.0.15 ou superior dentro da linha 10; a referência explícita a 10.0.16 alinha a versão também nos projetos consumidores. EF Core e ferramenta são MIT; o provider usa PostgreSQL License. Auditoria do grafo não apontou vulnerabilidades conhecidas na data desta decisão; isso não garante segurança futura.

A Infrastructure referencia Application e Domain, sem expor EF, `DbContext` ou `IQueryable` à Application. A API e o Worker ainda não registram ou usam a Infrastructure. Não há stores nem transações de casos de uso implementados.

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

Auditoria e Outbox não têm FK para o documento: seus registros não impedem exclusão física nem são removidos por cascade. Perde-se integridade referencial automática; os stores futuros devem validar e gravar esses registros atomicamente nas respectivas transações. Não há política legal de retenção definida.

CHECKs rejeitam UUID vazio nos identificadores de documento, auditoria e evento, nas referências lógicas de auditoria e Outbox e na versão. O `document_id` do conteúdo não pode ser vazio porque sua FK obrigatória aponta para um documento cujo ID não pode ser vazio. A leitura da versão e a reconstituição rejeitam versão vazia; o EF usa acesso pela propriedade para preservar essa validação na materialização. Essas regras ainda precisam de verificação com PostgreSQL real.

O payload futuro deve conter somente os dados necessários de `FiscalDocumentIngested`, nunca o agregado ou XML. O tipo `jsonb` não impõe sozinho essa minimização. A tabela não publica eventos, não serializa contratos nem implementa Transactional Outbox. Eventos pendentes podem permanecer após exclusão: a fase posterior deve decidir como cancelá-los ou preservá-los, garantindo que consumidores tratem documentos ausentes como resultado terminal. Não há garantia de entrega nesta fase.

## Identidade e hash

`fiscal_identity` armazena a representação canônica, com tipo em coluna separada. NFe/CTe preservam 44 dígitos e zeros iniciais; NFSe preserva componentes e comprimentos UTF-16, inclusive caracteres delimitadores nos componentes. O parser lê comprimentos, reconstrói pelo Domain e compara a representação ordinalmente. `ux_fiscal_documents_type_identity` garante unicidade do par; `ux_fiscal_documents_content_hash` garante unicidade do SHA-256 hexadecimal minúsculo, validado também por CHECK. SHA-256 identifica duplicatas exatas conforme política existente, não autenticidade fiscal. A exclusão física libera as duas chaves.

As colunas de identidade, hash, identificadores e UF usam collation PostgreSQL `C`. Com UTF-8 e texto Unicode bem formado, igualdade binária corresponde à igualdade ordinal do Domain, inclusive sensibilidade a caixa e sem normalização Unicode. Isso não afirma equivalência de ordenação UTF-8 e UTF-16.

A identidade NFSe máxima ocupa 654 unidades UTF-16 e até 1.934 bytes UTF-8, incluindo prefixos e comprimentos. No PostgreSQL com blocos padrão de 8 KiB isso cabe no limite típico de entrada B-tree, com margem para a outra coluna e o overhead. Esse limite depende da configuração e versão do servidor: instalações com outros tamanhos de bloco precisam ser avaliadas e testadas antes de uso. `varchar` limita caracteres PostgreSQL, não unidades UTF-16; validações do Domain continuam necessárias. Não se usa hash de identidade como substituto da igualdade. SQL direto pode inserir conteúdo não canônico; acesso de escrita deve ser restrito e as validações do mapeador não substituem todas as regras do Domain.

## Valores e tempo

O valor monetário é `numeric` sem escala fixa, com CHECK para escala de 0 a 28 e coeficiente absoluto até `79228162514264337593543950335`, limites explícitos de `System.Decimal`. Isso evita arredondamento automático de uma coluna com escala fixa e acomoda valores negativos, zero, nulo e todos os valores do Domain. Uma escala fixa 28 pode produzir representações que o conversor Npgsql não consegue reconstruir para números com muitos dígitos significativos. Round-trip e CHECK reais, inclusive extremos, precisam ser testados no PostgreSQL na fase 3C.

Todos os instantes são ticks UTC de 100 ns em `bigint`, contados desde 0001-01-01. Emissão inclui `smallint` com offset original em minutos. O par permite reconstruir instante e offset sem perda de ticks, e CHECK limita offset, intervalo UTC e data local. O Domain compara `DateTimeOffset` pelo instante: ticks UTC zero são rejeitados mesmo quando o offset é positivo. O CHECK de emissão também exige pelo menos um tick, aceita offsets de -840 a +840 minutos e exige que a data local permaneça no intervalo .NET. Criação e atualização usam ticks UTC, com atualização estritamente posterior à criação. Auditoria e eventos também usam ticks UTC. Filtros e ordenação futuros devem usar o instante UTC, não o offset.

Essa escolha evita perda da precisão de 100 ns no `timestamptz` de microssegundos e evita tornar atualizações distintas indistinguíveis, sem inventar timestamps. Em troca, SQL e ferramentas comuns não mostram datas diretamente e precisam de conversão explícita; operadores devem cuidar dos limites e da época .NET. A conversão em memória não comprova round-trip no banco.

## Concorrência, XML e índices

`version` é UUID opaco, gerado pela aplicação e configurado como concurrency token não gerado pelo banco. O futuro store deve comparar a versão anterior atomicamente na atualização/exclusão e criar nova versão em cada mutação efetiva. UUID evita dependência de `UpdatedAt`, limita acoplamento a `xmin` e não tem overflow numérico; colisões são extremamente improváveis, não impossíveis. Não há retry automático, nem comparação atômica implementada nesta fase.

O XML é `bytea` separado dos campos administrativos, sem conversão de encoding ou normalização. O relacionamento permite exclusão em cascata e não inclui o conteúdo automaticamente em projeções futuras. O limite de ingestão configurável é aplicado pela Application, atualmente 5 MiB por padrão; não há limite fixo novo no banco. A tabela, sozinha, não garante que o store grave documento, XML e evento na mesma transação.

Além das PKs, os índices são: par único tipo/identidade (também prefixo para tipo), hash único, emissão descendente/ID ascendente, UF, emitente, destinatário, auditoria por documento/instante e eventos pendentes por instante/ID com filtro parcial. Atendem aos filtros previstos sem criar todas as combinações; custos de escrita, seletividade e planos de execução ainda não foram medidos.

## Migrations, configuração e proteção

A migration inicial e o snapshot são gerados por dotnet-ef local; `has-pending-model-changes` verifica divergências do modelo. O factory de design-time usa `ConnectionStrings__FiscalDocuments` quando fornecida; sem ela permite gerar modelo e SQL sem conexão. Não aplica migration automaticamente. SQL deve ser revisado antes de aplicação controlada em um banco autorizado. O caminho `Down` remove as tabelas e seus dados; não executá-lo inadvertidamente.

A revisão da fase 3A atualizou a migration inicial mantendo seu identificador. Se alguma cópia anterior já tiver sido aplicada em um banco, o histórico do EF não aplicará automaticamente os novos CHECKs: será necessária uma migration corretiva revisada, ou recriação de banco descartável expressamente autorizada. Nenhum banco foi alterado nesta revisão.

`AddInfrastructure` recebe a connection string externa, registra `DbContext` com lifetime scoped e rejeita `Include Error Detail` ou `Log Parameters` habilitados. `EnableSensitiveDataLogging` não é habilitado. Esses controles não substituem configuração segura de logging de EF/Npgsql: não registrar parâmetros, exceções contendo dados, XML, hash, identificadores, motivos ou credenciais. A futura tradução de erros deve usar SQLSTATE e nomes de constraints, não mensagens que possam conter valores.

O Compose local limita portas a loopback, mas não implementa criptografia dos dados no volume nem TLS. Em produção são necessários criptografia em repouso e backups, TLS e validação de certificados em trânsito, segredos gerenciados, privilégios mínimos e controle de acesso/auditoria apropriados. Nenhuma criptografia própria foi adicionada.

## Limitações e próximos passos

Stores, consultas/projeções, transações, concorrência efetiva, tradução de conflitos, Outbox funcional e mensageria são futuras. Os testes atuais usam o provider Npgsql para metadados, SQL gerado e mapeamentos em memória, sem conexão; não comprovam execução SQL, unicidade, constraints, round-trip temporal/monetário, atomicidade ou desempenho. A fase 3C deve usar PostgreSQL real isolado por Testcontainers, incluindo identidades NFSe máximas, valores decimais extremos, ticks submicrossegundo, concorrência, exclusão e reingestão.

São cenários obrigatórios da fase 3C:

- Round-trip efetivo pelo Npgsql de `decimal.MaxValue`, `decimal.MinValue`, menor decimal positivo, valores negativos, zeros decimais à direita e nulo; rejeição de valores não representáveis por `decimal` e verificação do CHECK.
- Identidade NFSe com tamanho máximo em bytes UTF-8; caracteres suplementares; diferença de caixa; formas Unicode canonicamente equivalentes, porém ordinalmente distintas; zeros à esquerda; e rejeição de duplicidades reais.
- Timestamps no mínimo e máximo, ticks UTC zero, offsets extremos e combinações de instante/offset fora do intervalo local; rejeição de UUIDs vazios, concorrência e atomicidade.

## Referências

- [EF Core 10](https://learn.microsoft.com/ef/core/what-is-new/ef-core-10.0/whatsnew)
- [Provider PostgreSQL para EF Core](https://www.npgsql.org/efcore/)
- [Licença do EF Core](https://github.com/dotnet/efcore/blob/main/LICENSE.txt)
- [Licença do Npgsql](https://github.com/npgsql/npgsql/blob/main/LICENSE.txt)
- [Tipos numéricos PostgreSQL](https://www.postgresql.org/docs/17/datatype-numeric.html)
- [Índices B-tree PostgreSQL](https://www.postgresql.org/docs/17/btree.html)
- [Conversão numérica Npgsql 10.0.4](https://github.com/npgsql/npgsql/blob/v10.0.4/src/Npgsql/Internal/Converters/Primitive/PgNumeric.cs)
