# ADR 0002: Casos de uso, CQRS e contratos de persistência da Application

- **Status:** Aceito para a Application, com risco de manutenção da dependência e licenciamento do código próprio pendente; a fundação HTTP foi adotada no ADR 0008 e os endpoints de negócio permanecem pendentes.
- **Data:** 2026-12-21

## Contexto e decisão

A decisão original utilizava classes de Use Case diretas, sem MediatR ou mediator próprio. Ela evoluiu para Commands, Queries e Handlers com MediatR para padronizar o encaminhamento das operações e centralizar observabilidade segura, sem alterar regras, o Domain ou as fronteiras transacionais. A aplicação continua organizada por funcionalidade, com contratos tipados e injeção por construtor, sem repositório genérico nem dependência de infraestrutura. A Application referencia Domain e as bibliotecas de composição necessárias; Domain permanece independente.

São três contratos de persistência específicos: leitura (`IFiscalDocumentReadStore`), ingestão (`IFiscalDocumentIngestionStore`) e operações administrativas (`IFiscalDocumentAdministrativeStore`). As operações transacionais são métodos orientados ao caso de uso, não uma Unit of Work genérica. Os modelos de leitura não expõem entidades nem incluem XML; detalhes incluem versão opaca e dados cadastrais atuais, mas não incluem identidade nem hash.

Os resultados esperados usam `ApplicationResult<T>` com códigos estáveis e sem mensagens que contenham dados fiscais. Falhas inesperadas e cancelamento não são convertidos em sucesso nem em erro de negócio. A fundação HTTP do ADR 0008 implementa Problem Details e o mapeamento dos resultados conhecidos: `InvalidInput`, conteúdo vazio, XML inválido e tipo não suportado 400; tamanho excedido 413; documento inexistente 404; identidade conflitante 409; conflito de versão 412; sucesso de ingestão 201; reenvio idempotente 200; consultas 200; atualização 200 e exclusão 204. Autenticação/autorização serão 401/403 quando a proposta específica for aprovada e implementada. `TimestampNotIncreasing` permanece deliberadamente sem mapeamento: o Handler retorna esse resultado quando o relógio do servidor não avança além de `UpdatedAt`; sua semântica e recuperabilidade precisam ser avaliadas antes de definir status. Os endpoints de negócio ainda não estão expostos.

## Ingestão e XML

`IngestFiscalDocumentCommandHandler` rejeita vazio e conteúdos acima do limite configurável, inicialmente 5 MiB, antes de calcular o SHA-256 ou chamar o processador. Trata-se de política da aplicação, não de limite fiscal oficial. A API futura deve impor um limite de request antes de materializar o conteúdo.

O chamador não deve mutar o buffer durante a cópia inicial. A aplicação tira uma cópia própria, calcula `SHA256.HashData` desses bytes originais e envia uma cópia independente ao processador. O store recebe a cópia original para persistência; o contrato do processador e do store proíbe mutação ou retenção indevida. `ReadOnlyMemory<byte>` por si só não torna imutável o buffer subjacente. Cópias de até duas vezes o limite, além do buffer do chamador, são um trade-off explícito para isolamento.

O contrato `IFiscalDocumentXmlProcessor` produz identidade e dados cadastrais ou erro tipado de XML inválido/tipo não suportado. Não expõe APIs XML e não está implementado. A próxima etapa deverá consultar layouts fiscais oficiais NFe, CTe e NFSe, estabelecer composição oficial da identidade NFSe, implementar limites de processamento e proteção contra DTD, XXE e expansão de entidades e criar fixtures exclusivamente sintéticas em `samples/xml`.

Busca-se primeiro por hash; um resultado existente é retornado sem alterar cadastro nem produzir evento. Caso contrário processa-se o XML, consulta-se identidade e retorna-se o existente com mesmo hash ou conflito com hash diferente. Uma identidade nova gera documento e `FiscalDocumentIngested` mínimo (ID estável do evento, ID e tipo do documento, instante e versão 1), sem XML ou dados pessoais. O contrato de criação deve gravar documento, bytes e registro de evento atomicamente; resultados de duplicata ou conflito na gravação não podem gravar evento nem substituir dados. A serialização e a persistência da Outbox estão implementadas na fase 3B; a publicação continua futura.

Consultas prévias não garantem unicidade: a persistência usa restrições e transações e classifica criação, duplicata ou conflito, ainda sujeitos à validação real na fase 3C. Cancelamento após commit não prova rollback; reenvios devem recuperar a situação pela idempotência. A comparação por SHA-256 é a política inicial para conteúdo idêntico, sobre bytes exatos. Hashes diferentes da mesma identidade não provam fraude, pois envelopes e serializações podem variar.

## Consultas e paginação

Filtros operam sobre os campos cadastrais **atuais**: intervalo de emissão por instante `[IssuedFrom, IssuedBefore)`, sem presumir fuso; identificador exato, com comparação ordinal, do emitente **ou** destinatário; UF normalizada; e tipo opcional. Identificadores são strings e preservam zeros e letras. O armazenamento deverá realizar filtros, ordenação e paginação no banco: `IssuedAt` decrescente, `Id` ascendente como desempate. Páginas começam em 1, tamanho padrão 20 e máximo 100; offsets maiores que `int.MaxValue` são recusados. O total de registros é incluído para navegação; a contagem pode ser custosa e deverá ser medida futuramente.

## Atualização, auditoria e concorrência

O request contém todos os campos administrativos do PUT; `null` nos opcionais significa remoção. A futura API deverá validar presença versus `null` antes de construir o request, quando necessário. O motivo obrigatório é aparado e limitado a 500 caracteres. O responsável vem exclusivamente de `ICurrentActor`, adaptado ao principal HTTP autenticado e sem valor para requisições anônimas. Essa interface não implementa autenticação ou autorização; a API precisará da política `FiscalDocuments.Write` ou equivalente.

A leitura de detalhes expõe uma versão opaca. Atualização e exclusão exigem a versão lida pelo cliente; uma divergência detectada antes da mutação retorna conflito. A persistência deverá comparar a mesma versão atomicamente no commit, devolver uma nova versão após atualizar e retornar conflito se outra operação vencer a corrida. Não se usa `UpdatedAt` como token, nem retry automático que sobrescreva alterações alheias.

O store administrativo deve devolver um agregado destacado: a Application não pode causar escrita implicitamente por change tracking antes da operação transacional. O domínio decide se houve mudança; se não houver, não há escrita, atualização de timestamp ou auditoria. Para mudança efetiva a Application compara o snapshot anterior com o resultado normalizado, incluindo offset exato, para criar a lista explícita de campos. O store deve persistir atualização e `AdministrativeAudit` atomicamente. Auditoria contém ID, documento, responsável, instante, nomes de campos e motivo, sem valores antigos/novos. O motivo pode ser sensível e requer proteção de acesso e retenção. Auditoria de tentativas de acesso é distinta e não está implementada.

O domínio exige `UpdatedAt` estritamente posterior ao timestamp anterior. `TimeProvider.GetUtcNow()` pode repetir ou retroceder; nessa situação a Application retorna `TimestampNotIncreasing`, sem inventar instante futuro e sem gravar. PostgreSQL tem precisão temporal diferente da representação .NET; a futura persistência deve preservar uma política consistente de precisão sem gerar timestamps artificiais. Uma alteração dessa regra no Domain exige aprovação.

## Exclusão e processamento assíncrono

A política é exclusão física, sem efeito de cancelamento fiscal oficial. A Application exige um ator válido, mas autenticação e autorização concretas ainda deverão ser implementadas na API. O store remove documento, XML e eventos pendentes, preservando auditorias de atualizações anteriores; essas garantias ainda exigem validação real na fase 3C. Resumos derivados ainda não existem e sua exclusão deverá ser tratada quando forem implementados. Eventos já publicados não podem ser revogados: o consumidor futuro deverá reconhecer documento excluído como resultado terminal, sem retries infinitos ou recriação.

Não existe auditoria durável específica de exclusão: sua ausência é uma decisão de escopo, pois o enunciado não a exige. Ela poderá ser considerada como melhoria futura. O contrato de exclusão recebe somente identificador, versão esperada e token de cancelamento.

Identidade e hash são liberados após exclusão física; reingestão futura gera novo `DocumentId` e novo evento. Isso é um trade-off inicial, sujeito a requisitos legais de retenção. O consumidor deverá resumir os dados **originais** do XML preservado ou de representação imutável, nunca confiar apenas nos campos cadastrais mutáveis. Atualizações administrativas não geram eventos de ingestão nem alteram silenciosamente resumos históricos.

## Preparação para persistência

Na futura implementação EF Core 10/Npgsql deverão ser verificadas materialização de `FiscalDocument` sem quebrar encapsulamento, mapeamento e reconstituição de `FiscalIdentity` e `ContentHash` (em especial NFSe), preservação do offset original de emissão, mapeamento `DateTimeOffset`/PostgreSQL e precisão temporal, índices e unicidade, controle de concorrência, XML em armazenamento separado e projeções de listagem que não carreguem XML. A Application não expõe `DbContext`, `IQueryable` nem tipos de banco.

**Evolução da fase 3A:** a estrutura EF Core/Npgsql e a migration foram modeladas conforme o ADR 0003, com modelos separados, reconstituição explícita do agregado e timestamps em ticks UTC para preservar precisão e offset. Com aprovação específica, foram restringidos NUL e UTF-16 malformado nos campos documentados naquele ADR. Os contratos dos stores não mudaram nessa fase.

**Evolução das fases 3B e 3B.1:** os três contratos têm implementações na Infrastructure, com gravações transacionais e concorrência otimista projetadas conforme o ADR 0003. Foi aprovada a remoção transacional dos eventos pendentes na exclusão; eventos processados permanecem. Na 3B.1, a assinatura de exclusão foi simplificada para remover ator e instante não utilizados pela persistência, mantendo a validação do ator na Application. Os cenários PostgreSQL exercitados posteriormente estão delimitados no ADR 0003.

## Consequências e limitações

- A Application define orquestração e contratos; os stores e a persistência da Outbox estão implementados na Infrastructure. Parsing XML, publicação e consumo assíncronos foram implementados nas fases posteriores. Endpoints HTTP de negócio e autorização concreta continuam pendentes.
- Fakes verificam a reação aos contratos; não comprovam concorrência, atomicidade ou SQL em PostgreSQL. Testcontainers deverá validar integrações reais posteriormente.
- Modelos com dados sensíveis evitam representações textuais automáticas. Nenhum XML ou identificador é colocado em erros de negócio.
- A aplicação só pode garantir isolamento de buffers sob os contratos descritos; dependências devem respeitar a propriedade dos bytes.
- Ordenação, filtros, contagem, exclusão, auditoria de atualização e tratamento de eventos pendentes estão implementados nos stores, mas dependem de testes reais.

## Evolução: MediatR e CQRS

Adotar **MediatR 12.5.0**, com versão fixada no Central Package Management, e `Microsoft.Extensions.Logging` 10.0.16 para registro e observabilidade. O pacote oferece targets `net6.0` e `netstandard2.0`, compatíveis com o projeto `net10.0`, embora não tenha target nativo `net10.0`. As APIs utilizadas para requests, handlers, registro e pipeline permanecem disponíveis e a compatibilidade foi validada no projeto.

O MediatR 12.5.0 é distribuído sob **Apache License 2.0**, escolhida para simplificar o uso da dependência na avaliação pública, respeitando seus termos e avisos aplicáveis. Isso não define a licença do código próprio do repositório, que continua pendente. A versão 12.5.0 não requer chave comercial.

Esta escolha troca suporte por condições de licenciamento mais simples: a política oficial de segurança consultada cobre as linhas 15.x e 14.x, não a 12.x. A ausência de vulnerabilidades conhecidas na auditoria não garante ausência de falhas futuras ou correções pelo fornecedor. Auditar o grafo periodicamente e avaliar migração para uma versão suportada, inclusive seus termos de licenciamento, antes de uso além da finalidade do desafio.

### Histórico da decisão

A integração foi inicialmente implementada com MediatR 15.0.0, disponível sob RPL 1.5 ou licença comercial. Após revisão para a entrega pública e por solicitação do usuário, a dependência foi alterada para 12.5.0 sob Apache 2.0, aceitando explicitamente o risco de uma linha fora da política de suporte de segurança consultada. Essa migração não altera os casos de uso nem as fronteiras transacionais.

- `IngestFiscalDocumentCommand`, `UpdateFiscalDocumentCommand` e `DeleteFiscalDocumentCommand` representam operações de escrita; `GetFiscalDocumentByIdQuery` e `ListFiscalDocumentsQuery` representam leituras.
- Um Handler por operação implementa diretamente a lógica, sem Use Cases intermediários, preservando as validações, resultados e fronteiras de persistência anteriores. Os arquivos permanecem organizados por funcionalidade; requests potencialmente sensíveis possuem `ToString()` seguro, o que não impede serialização de propriedades.
- `AddApplication()` registra o MediatR, descobre os Handlers no assembly, registra `ObservabilityBehavior<,>`, logging e o `TimeProvider.System` padrão, sem substituir um `TimeProvider` já registrado. O composition root da API registra `AddApplication()` e `AddInfrastructure()`; endpoints futuros enviarão operações por `ISender`. A API registra `ICurrentActor` como adaptador scoped ao principal HTTP autenticado; sem autenticação configurada ou identidade autenticada, `ActorId` é nulo. O gate para autenticação permanece separado.
- O behavior chama o próximo elemento uma vez, mede tempo monotônico e registra nome do tipo, duração e categoria de resultado. Falhas esperadas são reconhecidas por `IApplicationResult`; exceções e cancelamentos são propagados. Não registra objetos, conteúdo, identificadores, mensagens ou exceções.
- Domain permanece independente do MediatR. `FiscalDocumentIngested` permanece um contrato separado, e o contrato de ingestão continua exigindo gravação atômica de documento, XML e evento.
- Os testes de lógica chamam Handlers diretamente. Testes de integração em memória verificam resolução, envio e comportamento do pipeline com doubles, sem alegar garantias do banco. Testes de arquitetura verificam referências dos assemblies e a independência do evento em relação a `INotification`.

### Alternativas consideradas

1. **Use Cases diretos:** solução simples e com menos indireção, mas o encaminhamento e comportamentos transversais exigiriam composição explícita em cada ponto de entrada.
2. **MediatR:** escolhido pela padronização do dispatch e do pipeline, com integração conhecida à injeção de dependência. Sua licença e dependências exigem acompanhamento.
3. **Mediator próprio:** evitaria a biblioteca, mas adicionaria código, manutenção e riscos para recursos já disponibilizados por uma implementação existente.

CQRS e Clean Architecture não exigem MediatR; a decisão é contextual, não uma regra geral.

### Consequências e trade-offs

A organização por operação padroniza os casos de uso, facilita sua extensão, desacopla os futuros endpoints dos Handlers concretos e permite testar Handlers isoladamente. O pipeline centraliza observabilidade.

Em contrapartida, há dependência externa, indireção e navegação adicional, descoberta e resolução em runtime, custo de execução não medido e necessidade de manutenção, auditoria de dependências e acompanhamento do licenciamento. A linha 12.x não está coberta pela política de correções de segurança consultada; o código próprio do projeto ainda requer uma decisão de licenciamento para a entrega.

### Limites

CQRS não exige bancos separados, e MediatR não implementa CQRS automaticamente. MediatR fornece comunicação **dentro do processo**, não entrega durável: não substitui RabbitMQ, um broker ou Transactional Outbox, nem garante atomicidade. A persistência da Outbox existe na Infrastructure, mas sua publicação é futura. Unicidade, idempotência definitiva, concorrência, transações e auditoria persistida dependem da Infrastructure e de validação real. Invariantes do Domain não foram alterados.

### Referências

- [MediatR 12.5.0 no NuGet](https://www.nuget.org/packages/MediatR/12.5.0)
- [Licença do MediatR 12.5.0](https://github.com/LuckyPennySoftware/MediatR/blob/v12.5.0/LICENSE)
- [APIs de pipeline da versão 12.5.0](https://github.com/LuckyPennySoftware/MediatR/blob/v12.5.0/src/MediatR/IPipelineBehavior.cs)
- [Registro e configuração da versão 12.5.0](https://github.com/LuckyPennySoftware/MediatR/blob/v12.5.0/src/MediatR/MicrosoftExtensionsDI/MediatrServiceConfiguration.cs)
- [Política de suporte informada no guia oficial de migração para 15.0](https://docs.mediatr.io/en/latest/Migration-Guide-14.x-to-15.0.html)
- [Licença do MediatR 15.0.0, para contexto histórico](https://github.com/LuckyPennySoftware/MediatR/blob/v15.0.0/LICENSE.md)
