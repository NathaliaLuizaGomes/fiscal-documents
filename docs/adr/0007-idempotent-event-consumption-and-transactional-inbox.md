# ADR 0007: Consumo idempotente e Transactional Inbox

- **Status:** Aceito e implementado no Worker; fluxo end-to-end validado com PostgreSQL e RabbitMQ descartáveis.
- **Data:** 2026-12-22

## Contexto

O publisher e o Dispatcher da Outbox entregam mensagens RabbitMQ com semântica at-least-once. Uma publicação confirmada pode ser repetida se a confirmação PostgreSQL do Dispatcher falhar; uma entrega não confirmada pode ser redeliverada pelo broker. O processamento não pode repetir efeitos persistidos, nem confirmar uma mensagem antes de concluir sua transação.

O evento versionado `fiscal_document_ingested` contém somente `eventId`, `documentId`, `documentType`, `occurredAt` e `eventVersion`. O enunciado demanda uma ação útil de processamento assíncrono, mas não define um resumo específico. O ADR 0002 já determina que resumos futuros reflitam o XML fiscal original imutável, e não correções administrativas posteriores. Foi aprovada a extração de tipo, instante original com offset, total e UF, sem XML ou identificadores fiscais.

## Decisão

### Fronteiras e lifetimes

- O Handler `ProcessFiscalDocumentIngestedCommandHandler` fica na Application. Ele busca o conteúdo original por contrato, valida hash, identidade e tipo, processa o XML pelo processador existente e coordena a gravação do efeito de negócio.
- `FiscalDocumentEventProcessingStore` fica na Infrastructure e implementa Inbox, fingerprint e resumo em uma única transação PostgreSQL. SQL, EF Core e Npgsql não atravessam a fronteira da Application.
- `RabbitMqFiscalDocumentConsumer` fica na Infrastructure para reutilizar o transporte RabbitMQ.Client existente, mas mantém conexão e canais próprios, sem compartilhar o canal serializado do publisher.
- `FiscalDocumentConsumerHostedService` fica no Worker e só administra o ciclo de vida do Consumer. O Worker continua sendo o composition root; a API não registra nem executa o Consumer.
- Consumer, conexão e canais vivem durante a execução hospedada; cada mensagem cria um escopo DI independente, com `DbContext` scoped e Handler da Application. O Consumer não mantém um `DbContext` entre mensagens.
- O registro é opt-in por `FiscalDocumentConsumer:Enabled`; por padrão, Consumer e Dispatcher estão desabilitados e o Worker inicia sem conexões.

### Efeito de negócio e dados persistidos

Para cada evento compatível, o Handler consulta o XML original armazenado, recalcula SHA-256 e verifica o hash persistido, então usa o processador XML já existente. O resumo persiste:

- Tipo documental.
- Instante extraído do original, incluindo offset original.
- Valor total.
- UF, quando existente.

O resumo não contém XML, CPF/CNPJ, identidade fiscal ou dados cadastrais mutáveis. Não são feitas chamadas externas. XML inválido, perfil original não suportado, hash/identidade/tipo inconsistentes e total ausente são falhas permanentes, encaminhadas à quarentena. Documento removido antes do consumo gera resultado terminal na Inbox, sem recriação do documento e sem retry permanente.

Para NFS-e nacional 1.01, o processador existente usa `dhProc` como aproximação temporal, conforme o ADR 0004; isso não significa que o XSD defina `dhProc` como campo oficial de data de emissão. `dhEmi` permanece a data de emissão da DPS. O resumo mantém o offset encontrado em `dhProc` e a UF fica nula quando o perfil não fornece UF. NFe, CTe e NFS-e nacional usam suas estratégias XML existentes.

### Modelo da Inbox e unicidade

A migration forward-only `20261222184134_TransactionalEventInboxAndDocumentSummary` adiciona:

| Tabela | Chave e conteúdo |
|---|---|
| `fiscal_document_inbox` | `event_id` como PK global para o único fluxo consumidor implementado; document ID, tipo/versão/timestamp do evento, SHA-256 do payload canônico, instante de processamento e resultado terminal. Não guarda XML nem identificadores fiscais. Não tem FK para o documento, para sobreviver à sua exclusão. |
| `fiscal_document_summaries` | `document_id` como PK e FK cascade ao documento; resumo derivado do original. |

Não há estados intermediários, expiração ou exclusão automática da Inbox. A retenção é indefinida nesta fase; qualquer política futura deverá considerar idempotência de mensagens antigas, auditoria, retenção legal, volume e LGPD. A identidade é somente `eventId`, pois existe um único consumidor lógico e a mensagem/evento é única nesse fluxo. Se surgirem consumidores independentes, a chave deverá incluir identidade lógica do consumidor antes de compartilhar o armazenamento.

### Atomicidade, idempotência e conflitos

Inbox e resumo são gravados pela mesma transação PostgreSQL. A leitura da existência do documento usa `FOR KEY SHARE`, coordenando a decisão de documento ausente com sua exclusão. A inserção da Inbox usa `ON CONFLICT (event_id) DO NOTHING`; a constraint do banco, e não uma verificação prévia, arbitra concorrência entre instâncias.

O fingerprint é SHA-256 dos bytes UTF-8 da representação canônica compartilhada do evento, que contém todos os campos versionados na ordem definida pelo serializador. A desserialização primeiro valida o conjunto exato de propriedades e reconstrói o contrato; whitespace e ordem de propriedades no JSON recebido não afetam o fingerprint. A validação exige timestamp UTC, e a serialização JSON do contrato não depende da cultura ou timezone do processo. Em conflito na PK, o store lê o fingerprint existente:

- Fingerprint igual: duplicidade legítima; nenhum efeito é repetido e a transação pode ser confirmada.
- Fingerprint diferente: conflito permanente de identidade; não é tratado como duplicidade nem sobrescreve o resultado previamente confirmado.

Falha antes do commit reverte Inbox e resumo. Se o commit ocorrer e a conexão for perdida antes do ACK, a redelivery encontra o fingerprint e confirma duplicidade sem regravar o resumo. A garantia cobre estes efeitos PostgreSQL; não estabelece exactly-once delivery nem cobre efeitos externos arbitrários.

### Validação do contrato

O Consumer limita o tamanho do corpo antes de desserializar; padrão de 64 KiB, máximo configurável de 5 MiB. A validação exige `Type=fiscal_document_ingested`, `ContentType=application/json`, `ContentEncoding=utf-8`, UTF-8 válido, payload com o formato/versão suportados, IDs não vazios, tipo documental conhecido, timestamp UTC e `MessageId` AMQP igual ao `eventId` canônico em formato `D`. Mensagens inválidas não geram uma Inbox de sucesso. Nenhum novo ID é criado em reentregas e o evento não é reconstruído do estado administrativo atual.

### ACK, retry e quarentena

- Auto ACK está desabilitado. Prefetch é 1 e cada instância processa serialmente.
- Sucesso, documento excluído e duplicidade idêntica são reconhecidos somente depois do commit/comprovação de duplicidade.
- Falhas transitórias de persistência ou processamento não recebem ACK; a instância mantém a entrega e aplica backoff exponencial com jitter, começando em 1 segundo e limitado a 30 segundos por padrão. As tentativas não têm limite. Cancelamento interrompe o retry e fechamento do canal torna a mensagem recuperável pelo broker.
- Falhas permanentes e mensagens incompatíveis são publicadas, preservando corpo e propriedades relevantes e adicionando um código seguro em header, na exchange direta durável `fiscal.documents.dead`, fila durável `fiscal.documents.rejected` e routing key `fiscal_document_ingested.rejected`. A publicação usa mensagens persistentes, `mandatory` e Publisher Confirms em canal dedicado; somente depois de confirmação do roteamento o Consumer envia ACK à original.
- Se a quarentena não puder ser confirmada, a mensagem original não é reconhecida; a operação é retentada com backoff. Não há descarte silencioso ou ciclo imediato de NACK/requeue.
- Essa quarentena é roteamento explícito pelo aplicativo, não política RabbitMQ de DLX. A durabilidade da topologia e confirmação do broker não garantem sobrevivência a perda de disco, falha permanente, configuração inadequada ou perda física do broker; não há replicação garantida nesta topologia.
- Existe uma janela de duplicidade entre o confirm da publicação na quarentena e o ACK da mensagem original. Se o processo/canal falhar nesse intervalo, a original pode ser redeliverada e gerar outra cópia na fila rejeitada.

O Consumer registra desconexões como falhas da sessão e reconecta com backoff exponencial, jitter e teto de 30 segundos. Não há reconexão automática do cliente, evitando duplicação implícita de subscriptions. O canal de consumo e o canal de quarentena são distintos; delivery tags são usadas somente no canal de consumo. O corpo da entrega é copiado quando está dentro do limite e não é registrado em logs. A quarentena preserva o corpo, `MessageId` quando presente e propriedades de formato necessárias, mas descarta headers, `CorrelationId` e `AppId` arbitrários; adiciona somente o código seguro `fiscal-failure-code`.

A fila de quarentena pode conter corpo arbitrário e potencialmente sensível, inclusive mensagem malformada e propriedades de origem. O acesso deve ser limitado por permissões RabbitMQ e pela segurança operacional do ambiente; esta fase não configura autorização, retenção ou limpeza automática da fila.

Mensagens maiores que `MaximumMessageBytes` não são desserializadas nem truncadas; o Consumer tenta encaminhar o corpo integral. Se essa publicação falhar permanentemente — por exemplo, por indisponibilidade, rejeição de topologia ou limites operacionais configurados no broker — a mensagem original permanece sem ACK e será retentada indefinidamente. Com prefetch 1, ela bloqueia o progresso daquela instância; com apenas uma instância ativa, pode bloquear o avanço da fila inteira. Não há política de descarte ou armazenamento alternativo aprovada. O mesmo bloqueio se aplica a falhas transitórias persistentes enquanto uma mensagem válida é retentada.

### Configuração, logs e encerramento

`FiscalDocumentConsumer:Enabled` é `false` por padrão. Configurações próprias incluem máximo de bytes, backoff de retry/reconexão, jitter e timeout do host; credenciais e endpoint RabbitMQ reutilizam a configuração única `RabbitMq`. Habilitar apenas Consumer ou apenas Dispatcher registra somente o serviço opt-in correspondente; ambos podem coexistir. O Worker usa o maior `ShutdownTimeout` dos serviços ativos.

Logs estruturados contêm IDs do evento/documento quando validados, tipo, versão, resultado, código de falha seguro, tentativa e atraso. Não registram payload, XML, CPF/CNPJ, credenciais, connection strings, conteúdo integral de exceções ou mensagens de erro do banco. Mensagens malformadas podem não ter IDs confiáveis.

Durante shutdown, novas entregas param; uma mensagem sem ACK permanece recuperável. O teste combinado injeta uma barreira depois de commit confirmado e antes do ACK, encerra o canal e verifica a redelivery idempotente. Isso verifica a semântica de retry, mas não reproduz perda física de rede nesse exato intervalo.

O timeout do Worker é configurado conforme o maior prazo dos serviços hospedados. A revisão da Fase 5D confirmou que `ShutdownTimeout` limita o encerramento do host, mas não cancela nem limita o `DisposeAsync` assíncrono da conexão/canal do publisher. O descarte aguarda a exclusão mútua com uma publicação e aguarda a limpeza do transporte; não foi encontrada correção localizada que imponha um prazo sem abandonar limpeza ou enfraquecer a classificação de publicação indeterminada. Portanto, nenhuma alteração foi feita e o encerramento ainda pode exceder o timeout configurado. Fencing e expiração do lease preservam a recuperabilidade, mas duplicatas seguem possíveis.

Com prefetch 1, se uma entrega permanente não puder ser confirmada na quarentena, o Consumer mantém a mensagem original sem ACK e aplica retry com backoff. Isso pode bloquear o avanço daquela instância; a desconexão do canal permite que a sessão reconecte, mas não remove bloqueio causado por uma rota continuamente indisponível. A política foi mantida: não há descarte silencioso, alteração de topologia, TTL, retenção ou endpoint administrativo.

## Validação e limites

Testes unitários verificam o Handler e a integração do pipeline. Testes end-to-end com PostgreSQL e RabbitMQ reais via Testcontainers percorrem a ingestão real dos XML sintéticos NFe 4.00, CTe 4.00 e NFS-e nacional 1.01, persistência de documento/bytes/Outbox, reserva e publicação, Consumer, validação do contrato, Inbox/resumo atômicos e ACK. Conferem identidade, hash, evento, offset original, total, UF, ausência de duplicação e preservação do resumo/XML após atualização administrativa; cobrem exclusão com Inbox preservada e evento tardio que registra `DocumentDeleted` sem recriar o documento. Ingestão duplicada sequencial e concorrente, republicação idempotente, fingerprint conflitante/quarentena e dois Workers com dois consumidores também são exercitados. A reconexão RabbitMQ é testada parando e reiniciando a aplicação do broker com `rabbitmqctl stop_app/start_app` dentro do container descartável, preservando o mesmo endpoint, porta, `IHost` e configuração: o teste observa a falha de publicação, a sessão Consumer reconectada, uma subscription e o processamento após a recuperação. A conectividade PostgreSQL é interrompida pausando o container descartável, mantendo endpoint e Consumer host; duas tentativas transitórias são observadas, a entrega permanece não confirmada no broker e, após restaurar o banco, Inbox e resumo são persistidos uma vez. Separadamente, permanece o teste com trigger que injeta falha transacional e comprova rollback/reentrega após reinício; não o tratamos como evidência de indisponibilidade real. Esses cenários não simulam crash físico, falha de disco ou perda permanente do broker.

Os cenários de concorrência PostgreSQL não provam comportamento sob toda carga, configuração ou falha. Os testes RabbitMQ não simulam crash físico do broker ou falha de disco. Uma mensagem problemática com prefetch 1 pode atrasar mensagens subsequentes na instância. Os testes de ciclo de vida usam o registro de composição real do Worker em hosts `IHost`; eles não iniciam o executável publicado nem exercitam encerramento de processo do sistema operacional. A limpeza do publisher aguarda o transporte e não tem garantia de prazo pelo `ShutdownTimeout`.

O sistema não implementa limpeza da Inbox, endpoint de reprocessamento, autenticação/autorização do Worker, TLS, exactly-once delivery, publicação de quarentena após indisponibilidade permanente, garantia de recuperação de falhas físicas ou métrica/observabilidade externa.
