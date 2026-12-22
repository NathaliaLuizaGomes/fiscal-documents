# ADR 0006: Despacho da Transactional Outbox

- **Status:** Aceito e implementado para o despacho opt-in; integração end-to-end validada em testes com infraestrutura descartável.
- **Data:** 2026-12-22

## Contexto

A Outbox existente grava `FiscalDocumentIngested` atomicamente com documento e XML, mas inicialmente possuía somente `processed_at_utc_ticks` para distinguir eventos pendentes dos confirmados. O publisher da decisão 0005 confirma publicação e roteamento, porém não lê nem atualiza a Outbox e não repete publicações.

O despacho precisa suportar várias instâncias sem publicar o mesmo evento simultaneamente por seleção concorrente, recuperar trabalho após reinício e evitar que uma instância atrasada substitua o estado de uma reserva mais recente. PostgreSQL e RabbitMQ não participam de uma transação distribuída. A decisão é de entrega at-least-once, não exactly-once.

## Decisão

### Fronteiras e ciclo de vida

- `OutboxDispatcher` fica na Application: coordena a reserva, validação do evento, publicação, retry e finalização por contratos independentes de EF Core e RabbitMQ.
- `OutboxDispatchStore` implementa os contratos na Infrastructure, encapsulando SQL PostgreSQL parametrizado, relógio do banco e fencing das escritas.
- `RabbitMqEventPublisher` implementa o contrato de publicação da Application e continua sendo o único responsável por topologia, conexão, canal, Publisher Confirms e retorno não roteável. A política de retry não foi duplicada no publisher.
- `OutboxDispatcherHostedService` fica no Worker e cria um escopo para cada ciclo. Não há DbContext scoped injetado no singleton, ciclos sobrepostos ou publicação paralela.
- O registro do Dispatcher é opt-in. `OutboxDispatcher:Enabled` é `false` por padrão; quando desabilitado, o Worker não exige connection string nem configuração ou disponibilidade RabbitMQ. API não registra nem executa o Dispatcher.

### Evolução do schema

Uma migration forward-only adiciona:

| Coluna | Uso |
|---|---|
| `attempt_count` | Reservas contabilizadas, limitado por saturação em `Int32.MaxValue`. |
| `next_attempt_utc_ticks` | Instante mais cedo para seleção. Durante uma reserva, coincide com a expiração do lease. |
| `lease_id` | UUID distinto por evento e reserva; identifica o proprietário lógico atual. |
| `lease_expires_at_utc_ticks` | Expiração da reserva, determinada com o relógio do PostgreSQL. |
| `last_failure_code` | Código numérico seguro da última falha, sem mensagem ou payload de exceção. |
| `terminal_at_utc_ticks` | Quarentena explícita de payload/evento permanentemente inválido. |

A migration mantém os registros existentes. Tentativas iniciam em zero; eventos ainda pendentes recebem `next_attempt_utc_ticks = 1`, tornando-os elegíveis imediatamente; eventos já processados preservam `processed_at_utc_ticks` e recebem `next_attempt_utc_ticks = NULL`. Não altera payloads nem o contrato do evento. Constraints protegem as combinações de publicado, pendente, reservado e terminal; o índice parcial ordena eventos não processados e não terminais por elegibilidade, emissão e ID.

Não há FK de Outbox para documentos, nem exclusão automática de eventos. A exclusão do documento continua removendo somente eventos pendentes pela operação administrativa existente; mensagens publicadas e auditorias continuam fora desse fluxo.

### Seleção, reserva e fencing

Cada reserva é uma única instrução parametrizada no PostgreSQL: CTE seleciona um evento elegível com `FOR UPDATE SKIP LOCKED`, em ordem determinística por disponibilidade, instante de ocorrência e ID; uma CTE dependente captura o relógio do PostgreSQL depois de obter o lock e a mesma instrução atualiza a reserva, incrementa a tentativa e retorna o registro. O `UPDATE ... RETURNING` conclui em autocommit. Nenhuma transação, conexão de transação ou lock da seleção permanece aberto durante a leitura/validação JSON ou a operação de rede.

O Worker processa os eventos sequencialmente e reserva um evento imediatamente antes de tratá-lo; `BatchSize` limita o número máximo por ciclo, não reserva um lote de leases que envelheceriam enquanto o publisher serializado trabalha. Antes de iniciar a publicação, o Dispatcher confirma com o PostgreSQL que o token ainda é o atual e não expirou. Confirmação, retry e terminalização primeiro tentam bloquear a reserva correspondente com `FOR UPDATE SKIP LOCKED`; uma CTE dependente captura o relógio do PostgreSQL somente depois desse lock. Se outra transação já mantém o lock, a atualização não espera nem altera o registro; ele continua recuperável pela expiração. Em seguida, a escrita condiciona-se a `event_id`, `lease_id` e lease ainda válido no horário capturado. Zero linhas pode significar reserva expirada, substituída ou temporariamente bloqueada e não altera o estado atual. A reserva também captura seu horário de expiração depois de bloquear o candidato.

O lease padrão é 30 segundos, com publisher timeout padrão de 10 segundos, timeout limitado de finalização de 5 segundos e margem configurável de 5 segundos. A validação exige que o lease exceda a soma desses tempos. O timeout do publisher inclui a espera pelo canal serializado. A limpeza de recursos do cliente RabbitMQ existente não tem limite temporal garantido: se ultrapassar lease, outra instância poderá recuperar e republicar o mesmo evento. O Dispatcher nunca inicia uma publicação quando já sabe que o lease expirou; fencing impede a instância antiga de confirmar, reagendar ou terminalizar depois que perdeu a propriedade. Não há renovação ilimitada.

O relógio do PostgreSQL decide elegibilidade, expiração e timestamps de estado, reduzindo divergências entre hosts. `attempt_count` é incrementado ao reservar: contabiliza tentativas de despacho, não prova que uma publicação começou no RabbitMQ. O contador satura em `Int32.MaxValue`, evitando overflow sem bloquear retries futuros.

### Publicação e resultados incertos

Após reserva e encerramento da instrução SQL:

1. O payload persistido é lido e validado; o evento não é reconstruído a partir do documento atual.
2. O token é revalidado no PostgreSQL.
3. O publisher existente é chamado uma vez, sem retry interno.
4. Somente `Confirmed` (Publisher Confirm e sem retorno não roteável) permite marcar `processed_at_utc_ticks`.
5. NACK, não roteável, topologia rejeitada, indisponibilidade, indeterminação e falha inesperada de publicação liberam a reserva com próxima tentativa persistida.
6. Falhas ao gravar a confirmação do broker são propagadas, não convertidas em sucesso nem em retry imediato. A reserva expira e o evento permanece recuperável. O resultado de commit pode ser incerto; uma gravação que efetivamente tenha sido confirmada será excluída da seleção futura.

Após uma confirmação RabbitMQ, a gravação final usa token independente limitado a `FinalizationTimeout`, inclusive se o cancelamento do host ocorrer entre a confirmação e a persistência. Se a atualização não for persistida, a expiração permite uma publicação futura com o mesmo `eventId`. Existe, portanto, uma janela de duplicidade entre a confirmação do broker e a confirmação persistida na Outbox. Leasing e fencing protegem o estado PostgreSQL; não removem essa janela nem impedem duplicatas no RabbitMQ.

### Payload e terminalização

O Dispatcher usa o serializador compartilhado e desserializa a forma camelCase já persistida, inclusive payloads anteriores ao publisher. Valida formato/campos, IDs, tipo suportado, versão 1, tipo de evento e consistência entre `eventId`, `documentId`, `eventVersion` e `occurredAt` e as colunas da Outbox. O publisher serializa novamente o mesmo contrato mínimo; não cria ID novo, não inclui XML ou identificadores fiscais e não consulta dados administrativos atuais. A tabela não armazena `documentType` separadamente, portanto não existe uma segunda fonte independente dessa informação na Outbox.

Payload malformado, tipo/versão não suportados e metadados inconsistentes são terminais e permanecem na tabela com timestamp e código seguro. Falhas de credencial, infraestrutura, configuração, topologia, NACK ou indeterminação nunca terminalizam um evento fiscal válido; são retentadas. Não há endpoint administrativo nesta fase. Recuperação de evento terminal exige procedimento operacional futuro, controlado e auditável, que valide/corrija a causa e reabra o mesmo registro sem trocar seu `eventId`; tal ferramenta não está implementada.

### Retry e recuperação eventual

O Dispatcher calcula exponential backoff a partir da tentativa reservada, com atraso inicial de 5 segundos, jitter positivo de até 20% e teto de 5 minutos. O algoritmo limita a exponenciação antes de multiplicar, evitando overflow. Falhas recuperáveis são retentadas indefinidamente no teto; nenhum limite descarta eventos. `next_attempt_utc_ticks` é persistido pelo relógio do PostgreSQL, sobrevivendo a reinícios. O publisher não realiza retries automáticos.

A entrega eventual depende de o Worker permanecer habilitado e voltar a executar, PostgreSQL e RabbitMQ tornarem-se disponíveis, a topologia/configuração permitir o roteamento e o evento não ser permanentemente inválido ou excluído. Não há garantia incondicional diante de falhas permanentes. Falhas inesperadas de persistência propagam para o ciclo hospedado; indisponibilidade temporária do PostgreSQL é registrada sem payload ou detalhes sensíveis e a próxima tentativa ocorre após o polling.

### Cancelamento, configuração e observabilidade

O Worker usa escopos por ciclo, polling padrão de 1 segundo, lote padrão de 10 e processamento serial. Cancelamento interrompe novas reservas; uma publicação cancelada sem confirmação não marca o evento como publicado. Reservas ainda não finalizadas ficam recuperáveis pela expiração. O encerramento do host tem timeout configurável, padrão 30 segundos.

As opções validam lote de 1 a 100, tempos positivos, relação de lease com timeout/finalização/margem, backoff e jitter. As opções RabbitMQ permanecem únicas e não contêm credenciais hardcoded. Quando desabilitado, o Worker não abre conexão com PostgreSQL ou RabbitMQ. `ShutdownTimeout` limita o encerramento do host, mas não garante duração máxima para `DisposeAsync` do publisher existente; uma limpeza RabbitMQ travada pode prolongar o encerramento além desse valor.

Logs estruturados incluem IDs de evento/documento, instância, token de reserva, tentativa, categoria de falha/resultado e próxima tentativa. Não registram payload, XML, identificadores fiscais, connection strings, credenciais, mensagens ou objetos de exceção.

## Consequências e limites

- A semântica é **at-least-once**; duplicatas são possíveis e são tratadas pela Inbox transacional descrita no ADR 0007.
- `SKIP LOCKED`, backoff e retries impedem bloqueios entre instâncias, mas não oferecem ordenação global estrita.
- Falhas transitórias são retentadas indefinidamente; serviço indisponível por longos períodos pode manter backlog. Não há DLQ, fila de retry, endpoint operacional ou métrica externa.
- Eventos inválidos permanecem preservados e isolados, mas recuperação exige procedimento controlado futuro.
- A limpeza do cliente RabbitMQ pode exceder timeout configurado. Fencing preserva o estado, mas publicação simultânea duplicada ainda pode ocorrer nesse cenário.
- Testes end-to-end com PostgreSQL e RabbitMQ descartáveis percorrem ingestão, Outbox, Dispatcher, publicação, Consumer, Inbox e resumo para NFe, CTe e NFS-e sintéticas. Também cobrem duplicidade e concorrência, republicação idempotente, conflito de fingerprint/quarentena, evento tardio após exclusão, restart de Workers e dois consumidores. Para reconexão RabbitMQ, o teste para e reinicia a aplicação RabbitMQ com `rabbitmqctl stop_app/start_app` dentro do container descartável; porta, configuração e `IHost` permanecem iguais. O teste verifica falha de publicação, sessão Consumer reconectada, subscription única e processamento após a recuperação. Para PostgreSQL, a pausa/restauração do container descartável mantém o endpoint e o mesmo Consumer host; a mensagem permanece não confirmada até o servidor voltar. Um teste separado injeta falha transacional com trigger; isso não equivale a queda física do servidor.
- O teste de ausência de lock durante espera usa publisher bloqueado por barreira e depois publica no broker real; não mede latência sob carga.
- A migration é aplicada automaticamente somente pelos testes em container descartável. Ambientes externos exigem revisão e aplicação controlada; o Worker não aplica migrations.
- A integração validada não oferece exactly-once, ordenação global estrita, autenticação, TLS ou garantia de entrega diante de falhas permanentes. A recuperação de eventos terminais continua exigindo procedimento futuro e controlado.
