# ADR 0005: Publicação confiável de eventos no RabbitMQ

- **Status:** Aceito. Publisher decidido neste ADR; Dispatcher e Consumer foram implementados posteriormente conforme os ADRs 0006 e 0007.
- **Data:** 2026-12-22

Este ADR preserva a decisão original do publisher. As afirmações sobre Dispatcher e Consumer como componentes futuros descrevem o estado da decisão inicial; a situação atual e as validações posteriores estão registradas nos ADRs 0006 e 0007.

## Decisão e dependências

Usar `RabbitMQ.Client` **7.3.1**, cliente oficial com APIs assíncronas AMQP 0-9-1, fixado no Central Package Management. Seu target `net8.0` é compatível com o projeto .NET 10; a linha 7.x é suportada. O cliente é dual-licensed; foi aprovada a opção **Apache 2.0**. RabbitMQ 4.4 suporta o protocolo e Publisher Confirms usados aqui; os cenários descritos foram testados com `rabbitmq:4.4.2-management-alpine`.

O protocolo foi escolhido por atender à topologia de exchange, binding e confirmação solicitada, não por ser universalmente superior ao AMQP 1.0. A documentação RabbitMQ recomenda avaliar AMQP 1.0 para aplicações novas. Não foi introduzido framework adicional de mensageria.

Testes reais usam `Testcontainers.RabbitMq` **4.17.0**, MIT, apenas no projeto de testes; a versão acompanha o módulo PostgreSQL. A ausência de vulnerabilidades conhecidas na auditoria não garante ausência de falhas futuras.

## Responsabilidades e contrato

`RabbitMqEventPublisher` pertence à Infrastructure e publica explicitamente `FiscalDocumentIngested`; não expõe tipos RabbitMQ à Application ou ao Domain. A Application não recebeu uma abstração RabbitMQ: o Dispatcher usa seus contratos de Outbox e a implementação concreta do publisher. O registro opt-in `AddRabbitMqPublishing` valida e copia as opções, mas não abre conexão; o Worker o configura somente quando o Dispatcher está habilitado. A API não o registra.

O serializador é compartilhado com o mapper da Outbox para preservar o contrato `fiscal_document_ingested`: `eventId` e `documentId` UUID, `documentType` numérico, `occurredAt` ISO 8601 UTC e `eventVersion` inteiro. O `eventId` original também é o `message-id` AMQP. A mensagem tem `type`, `content-type: application/json`, `content-encoding: utf-8` e delivery mode persistente. O cliente acrescenta um header de sequência para rastrear confirmações e retornos. O payload não inclui XML ou identificadores fiscais. O Dispatcher lê o evento persistido e mantém esse contrato, conforme detalhado no ADR 0006.

Testes usam payloads sintéticos e desserialização explícita compatível com camelCase para verificar a preservação dos campos; testes com broker descartável publicam o evento convertido. Os testes do Dispatcher e do fluxo integrado Outbox/RabbitMQ estão descritos nos ADRs 0006 e 0007.

## Topologia e configuração

Por padrão, a exchange `fiscal.documents` é direta e durável; a fila `fiscal.documents.ingested` é durável, não exclusiva e não autoexcluível; o binding usa `fiscal_document_ingested`. As declarações são idempotentes para propriedades compatíveis e falham se houver topologia incompatível; não removem recursos. A fila usa o tipo padrão definido pelo broker ou por suas políticas, sem garantia de replicação.

`RabbitMqOptions` aceita host, porta, virtual host, usuário, senha, nomes e timeout. Usuário, senha e virtual host são obrigatórios ao habilitar a mensageria; a senha não é serializada pelo `System.Text.Json`. Nenhuma credencial é fornecida pelo código. O timeout de dez segundos padrão cobre espera pelo canal, conexão, declarações e confirmação; o descarte dos recursos pode levar tempo adicional.

A implementação atual usa TCP sem TLS e não oferece configuração TLS: serve somente a desenvolvimento local controlado. Um ambiente produtivo requer suporte a TLS com validação de certificados, segredos gerenciados, privilégios mínimos e políticas operacionais adequadas.

## Confirmação, falhas e ciclo de vida

Uma conexão e um canal são mantidos enquanto abertos; um semáforo assíncrono serializa as publicações no canal. Confirms e rastreamento do cliente estão habilitados e cada publicação usa `mandatory: true`. `BasicPublishAsync` só conclui com sucesso após a confirmação; `PublishException.IsReturn` identifica `basic.return` e uma confirmação negativa recebe classificação distinta. Sucesso significa confirmação do broker e ausência de retorno como não roteável, não processamento pelo consumidor.

Falha de topologia é rejeitada; falha antes do envio é indisponibilidade. Timeout ou perda de conexão após iniciar o envio é **indeterminado**, nunca sucesso. Cancelamento é propagado; se ocorrer depois do início do envio, também pode haver entrega. Uma confirmação negativa não deve ser interpretada como prova de que nenhuma fila recebeu a mensagem em todas as topologias.

A recuperação automática do cliente está desabilitada. Recursos são descartados em falhas e nova conexão e topologia são criadas na próxima chamada; a implementação não republica nem tenta novamente automaticamente. Um timeout limita a operação, não garante que o broker deixou de receber uma publicação iniciada.

Se o descarte de canal ou conexão falhar, um aviso sem detalhes da exceção é registrado e a referência é mantida para nova tentativa de limpeza. Uma falha de limpeza não mascara cancelamento nem resultado indeterminado; antes de publicar novamente, a limpeza pendente deve ser concluída. A liberação efetiva não pode ser garantida enquanto o descarte continuar falhando.

O Dispatcher coordena a Outbox, retries e resultados indeterminados conforme o ADR 0006. A confirmação seguida de falha antes da atualização da Outbox ainda pode causar duplicatas: a entrega é **at-least-once**, não exactly-once. O Consumer usa Inbox transacional para idempotência conforme o ADR 0007. Essas implementações posteriores não alteram a decisão original do publisher nem garantem processamento exactly-once.

## Validação e limites

Testes isolados usam um broker real descartável, credenciais sintéticas, porta dinâmica em loopback e nomes exclusivos. Verificam declarações repetidas, confirms, metadados, conteúdo, persistência sinalizada, concorrência, republicação, retorno não roteável e rejeição de topologia incompatível. Autenticação inválida exercita indisponibilidade; um socket local controlado exercita timeout e cancelamento durante a conexão.

Não foram reproduzidos deterministicamente um `basic.nack` real ou a perda/timeout após o início de uma publicação. Os testes não demonstram sobrevivência a reinício, falha de disco, entrega ao consumidor ou comportamento sob carga. A política futura de retry e DLQ exigirá decisão específica.

Testes separados com doubles das interfaces do cliente exercitam a classificação de NACK, retorno, perda, timeout e cancelamento após início do envio, além de falhas de descarte e concorrência. Esses doubles não comprovam o comportamento do broker real.

## Referências

- [RabbitMQ.Client 7.3.1 no NuGet](https://www.nuget.org/packages/RabbitMQ.Client/7.3.1)
- [Cliente .NET RabbitMQ e licenciamento](https://www.rabbitmq.com/client-libraries/dotnet)
- [Guia da API .NET](https://www.rabbitmq.com/client-libraries/dotnet-api-guide)
- [Publisher Confirms no cliente .NET](https://www.rabbitmq.com/tutorials/tutorial-seven-dotnet)
- [Confirmações no RabbitMQ](https://www.rabbitmq.com/docs/confirms)
- [Testcontainers RabbitMQ](https://dotnet.testcontainers.org/modules/rabbitmq/)
- [Licença Testcontainers](https://github.com/testcontainers/testcontainers-dotnet/blob/4.17.0/LICENSE)
