# ADR 0001: Modelagem inicial do domínio de documentos fiscais

- **Status:** Aceita para a modelagem inicial; decisões dependentes de layouts e infraestrutura permanecem pendentes.
- **Data:** 2026-12-21

## Contexto

O domínio precisa representar NFe, CTe e NFSe, preservar identidade e integridade do conteúdo original e permitir correções administrativas sem transformar essas correções em alterações do documento fiscal oficial. Os layouts de NFSe suportados e os detalhes da persistência ainda não foram definidos.

## Decisão

### Modelo implementado nesta etapa

- Um único Aggregate Root `FiscalDocument` representa os tipos fiscais. `FiscalDocumentType` tem valores explícitos (`NFe = 1`, `CTe = 2`, `NFSe = 3`), e o tipo da entidade é derivado de `FiscalIdentity`, evitando fontes de verdade divergentes.
- `FiscalIdentity` e `ContentHash` são Value Objects imutáveis com igualdade ordinal. A identidade de NFe/CTe exige estruturalmente 44 dígitos ASCII, preserva zeros à esquerda e não executa validação de dígito verificador ou autenticidade fiscal. A NFSe exige um escopo de origem opaco e um identificador opaco; os componentes são limitados a 128 e 512 caracteres e codificados com comprimentos, evitando ambiguidade entre fronteiras. Essa composição é técnica, não uma regra fiscal oficial.
- `ContentHash` aceita somente 64 caracteres hexadecimais ASCII e normaliza para lowercase invariável. O cálculo SHA-256 dos bytes originais será responsabilidade posterior do processamento XML.
- `FiscalDocumentAdministrativeData` é um snapshot imutável de dados cadastrais correntes. A criação e a atualização usam a mesma validação: identificadores fiscais são strings aparadas, não vazias, sem controles e limitadas a 64 caracteres; não há validação de formato CPF/CNPJ e identificadores alfanuméricos são aceitos. A UF é opcional e, quando informada, é normalizada para uppercase e validada contra as 27 unidades federativas. A descrição é opcional, aparada e limitada a 500 caracteres. `TotalAmount` é `decimal?`; não se inventam valores ausentes nem se rejeitam montantes negativos sem regra fundamentada.
- `FiscalDocument.Create` exige identidade, hash, dados cadastrais e `CreatedAt` explícitos; gera o `Guid` interno e exige timestamp de aplicação não-default em UTC. A data fiscal `IssuedAt` permanece em `DateTimeOffset` com o offset recebido e não é convertida para UTC.
- `UpdateAdministrativeData` pode corrigir `IssuerTaxId`, `RecipientTaxId`, `StateCode`, `IssuedAt`, `TotalAmount` e `Description`. O estado editável é validado no snapshot antes da chamada e o timestamp é validado antes de qualquer atribuição. `UpdatedAt` deve ser UTC e estritamente posterior a `CreatedAt` e ao update anterior. A operação retorna `false` e preserva `UpdatedAt` quando os dados normalizados não mudam; nessa situação, o timestamp fornecido não é usado. Não há garantia de thread-safety ou de concorrência entre processos.
- `Id`, `Type`, `Identity`, `ContentHash` e `CreatedAt` não têm setters. A identidade e o hash são vinculados ao conteúdo originalmente recebido e não mudam em correções administrativas.
- Representações textuais de `FiscalIdentity`, `ContentHash` e `FiscalDocumentAdministrativeData` não incluem seus valores. Erros de validação não interpolam identificadores recebidos.

### Preservação e separação dos dados originais

Os campos cadastrais armazenados no agregado são o snapshot corrente, inicialmente extraído do XML e passível de correção administrativa. Não se duplicam no agregado todos os valores cadastrais originais. A persistência futura deverá preservar o XML original imutável para recuperar esses valores, além de manter `FiscalIdentity` e `ContentHash` associados aos bytes originais. Componentes usados na identidade NFSe permanecem no próprio Value Object, fora dos campos cadastrais editáveis.

O XML não é armazenado nem lido nesta etapa. A operação administrativa não altera o XML, sua assinatura, a identidade ou o hash; não é retificação perante SEFAZ, cancelamento ou substituição do documento oficial.

## Idempotência conceitual

A ingestão futura deverá considerar identidade fiscal e hash em conjunto:

- Mesma identidade e mesmo hash: reenvio idêntico, tratado idempotentemente.
- Identidade nova: candidato a documento novo, sujeito às restrições de unicidade e validação da aplicação.
- Mesma identidade e hash divergente: conflito explícito; não substituir o original nem presumir fraude. Diferenças de serialização, envelopes ou protocolos podem alterar o hash sem provar alteração fiscal indevida.
- Mesmo hash associado a identidade diferente: inconsistência a resolver explicitamente; não associar silenciosamente o conteúdo a outra identidade.

A política final de conflito, persistência atômica, unicidade e reingestão após exclusão depende dos casos de uso e do PostgreSQL. Ela não é implementada pelo agregado.

## Atualização administrativa futura

O contrato REST será definido em outra etapa. O endpoint planejado é `PUT /api/documents/{id}`.

- **Summary:** “Atualiza os dados cadastrais de um documento fiscal.”
- **Description:** “Operação administrativa destinada ao uso interno por equipes autorizadas de suporte e manutenção. Permite corrigir informações cadastrais associadas ao documento fiscal, preservando o XML original, a identidade fiscal e o hash de integridade. Esta operação não constitui uma retificação fiscal oficial.”

A futura documentação Swagger/OpenAPI deve explicitar propósito, campos editáveis e imutáveis, autorização, exemplos de request, respostas de sucesso, validação, documento inexistente e conflito de concorrência, além das limitações fiscais. “Uso interno” na documentação não substitui autenticação ou autorização.

A API deverá exigir autenticação e uma política administrativa específica, considerada provisoriamente como `FiscalDocuments.Write`. A nomenclatura final será aprovada na fase de segurança. A identidade do operador virá do contexto autenticado, nunca de um identificador arbitrário no corpo.

## Auditoria, concorrência e segurança futuras

As alterações administrativas deverão ser rastreáveis por um registro confiável que considere `AuditId`, `DocumentId`, `ChangedBy`, `ChangedAt`, `ChangedFields` e `Reason`. O motivo deverá ser obrigatório no futuro contrato; `ChangedBy` virá do usuário autenticado. A retenção de valores anteriores/posteriores deve ser decidida considerando minimização, LGPD, controle de acesso e retenção. Logs comuns não substituem auditoria; XML, identificadores completos e dados financeiros não devem ser registrados indiscriminadamente.

A persistência futura deverá avaliar optimistic concurrency e tratamento explícito de conflito. A atualização e o registro de auditoria deverão ser persistidos atomicamente. Não há tokens de concorrência, tabelas, serviços ou mecanismos de auditoria implementados no domínio atual.

## Alternativas consideradas

1. **Hierarquia de entidade por tipo fiscal:** rejeitada por duplicar comportamento sem layouts concretos que justifiquem diferenças no agregado.
2. **Tipo armazenado separadamente da identidade:** rejeitada porque os dois valores poderiam divergir; `Type` é derivado.
3. **Uma chave NFSe global baseada apenas no número da nota:** rejeitada por não distinguir origens municipais/nacionais.
4. **Composição oficial NFSe presumida:** rejeitada porque os layouts suportados ainda não foram selecionados. O escopo opaco é apenas um namespace técnico; a regra fiscal de composição depende do parsing futuro.
5. **Duplicar no agregado todos os campos originais e corrigidos:** rejeitada nesta etapa para evitar estado redundante. O XML original preservado será a fonte de recuperação dos valores recebidos.
6. **Atualização apenas da descrição ou de metadados simples:** rejeitada porque o requisito exige correção controlada de todos os campos cadastrais enumerados.
7. **Infraestrutura de eventos, Result Pattern ou classes base genéricas:** rejeitada por não haver casos de uso concretos que justifiquem abstrações nesta etapa.

## Consequências e limitações

- A modelagem oferece validação estrutural, não validação cadastral ou fiscal completa, autenticidade, assinatura digital ou regras específicas de layouts XML.
- Os limites de 64 caracteres para identificadores fiscais e 500 para descrição são limites estruturais do domínio inicial; devem ser reavaliados diante de layouts suportados, sem ampliar regras fiscais por especulação.
- Os limites de 128/512 caracteres e a codificação da identidade NFSe evitam ambiguidades dadas as entradas recebidas, mas não determinam quais componentes de origem são oficiais ou suficientes. Essa decisão depende dos layouts nacionais e municipais efetivamente suportados.
- Correções administrativas mudam o snapshot corrente, não o original recuperável do XML. A retenção do XML e o histórico de auditoria ainda precisam ser implementados.
- Atualizações em memória não garantem concorrência segura. Unicidade, transações, auditoria atômica e optimistic concurrency pertencem às fases de aplicação e persistência.
- A exclusão e a política de retenção de chaves de idempotência ainda precisam ser especificadas.
- Nenhum endpoint, Swagger, autorização, auditoria, persistência, XML ou mensageria foi implementado nesta decisão.
