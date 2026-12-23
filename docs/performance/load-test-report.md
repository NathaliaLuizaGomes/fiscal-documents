# Fase 9 — testes de carga e análise de performance

Data das execuções: 2026-12-23 UTC. As medições representam somente este ambiente local e não são uma meta nem uma garantia de produção.

## Decisão técnica

**GO técnico com ressalva de performance**, aprovado pela desenvolvedora em 2026-12-23, considerando o prazo do desafio. A ressalva permanece: uma das duas repetições moderadas da consulta individual descartou 16 iterações e apresentou P95 de 516,88 ms e P99 de 2.908,79 ms. A outra repetição, no mesmo perfil configurado, concluiu sem descartes e com P95 de 13,14 ms. Uma confirmação posterior a 1 req/s também foi normal. A causa da variabilidade permanece indeterminada. A investigação complementar de latência não foi realizada; o aceite não significa que o comportamento foi corrigido nem que o perfil moderado seja reproduzível. Não foi definido um SLO arbitrário para classificar os tempos como aceitáveis ou não.

Não houve erro HTTP, OOM, reinício de serviço, perda, duplicidade ou backlog persistente nas execuções relatadas. O aceite é de GO com ressalva, não uma conclusão de que a latência está resolvida. O limite de seis VUs, a variabilidade de recursos do Docker Desktop compartilhado e a execução local são hipóteses, não causas comprovadas. Não houve alteração de produção, schema, índices ou configurações. Na data dessas medições, as Fases 9.1 e 10 ainda não haviam começado. Posteriormente, a responsável encerrou a homologação manual da Fase 9.1 com escopo reduzido; o que foi e não foi verificado manualmente está discriminado em [Release Readiness](../release-readiness.md).

## Estado do Git

- Estado registrado ao concluir a execução original da Fase 9: branch `main`, HEAD `250c128fb85e6a14572fc232fb09b7f34ac12c85`, worktree e staging inicialmente limpos; ao final, alterações locais somente em documentação e `tests/FiscalDocuments.LoadTests/`. Nenhum commit ou push naquela execução.
- A composição de carga e seus dados foram descartados; nenhum arquivo `.env` real, banco ou container preexistente foi usado ou alterado.

## Ferramenta e comparação

| Alternativa | Versão, compatibilidade e licença | Avaliação |
|---|---|---|
| **k6** | 2.4.0 estável; runner local sob AGPL-3.0; imagem oficial com manifests `linux/amd64` e `linux/arm64`. Execução local não requer Grafana Cloud nem assinatura. CSV e JSON são gerados localmente. | **Adotado**, conforme aprovação. Não adiciona dependências NuGet aos projetos .NET e permite limitar rate, duração e VUs no próprio harness. A imagem usada foi `grafana/k6:2.4.0`, índice `sha256:d41bb79cd8de5a7ad619b53570e3712633e8bff0937010a5c6c57a4747e7a276`. |
| NBomber | 6.7.1 declara `netstandard2.1`, compatível com .NET 10 por .NET Standard, mas sem target nativo `net10.0`. O pacote exige aceitação de licença e inclui dependências transitivas. Seu acordo 3.2, efetivo em 2026-09-01, permite uso pessoal/acadêmico gratuito, mas exige assinatura comercial para uso por, para ou em nome de organização. | Não adotado: não satisfaz a restrição de não exigir assinatura paga em contexto organizacional. |

A AGPL do k6 não altera a licença do código deste repositório. A execução desta fase não modificou nem distribuiu uma versão modificada do k6, e não transmitiu XML, credenciais ou resultados a serviços externos. Esta avaliação de licença não é aconselhamento jurídico. O arquivo consolidado de fontes públicas está preservado no diretório de arquivos da sessão, fora do repositório.

## Ambiente e isolamento

| Item | Valor observado |
|---|---|
| Host | macOS/Darwin, ARM64, 8 CPUs e 8 GiB de memória física |
| Docker Desktop | Linux/ARM64, 8 CPUs e 4.106.539.008 bytes (3,825 GiB) de memória disponível ao daemon |
| Compose | Docker Compose 5.7.0 |
| Serviços descartáveis | API, Worker, migrations, PostgreSQL 17.12-bookworm e RabbitMQ 4.4.2-management-alpine |
| Imagens .NET | SDK 10.0.405-noble; ASP.NET/runtime 10.0.16-noble |
| Projeto temporário | `phase9-load-b99d4e56`; rede e dois volumes com o mesmo prefixo |
| Portas publicadas | Zero; as portas internas foram acessadas somente pela rede privada do projeto |

O nome aleatório do projeto foi validado na configuração efetiva do Compose. Todos os containers, rede e volumes removidos carregavam o label `com.docker.compose.project=phase9-load-b99d4e56`; os três tags de imagens construídas também eram exclusivos desse projeto. Após a limpeza, havia zero containers, redes, volumes ou imagens de aplicação com esse identificador. Os 33 containers preexistentes mantiveram IDs e nomes; `fiscaldocuments-postgres-1` e `fiscaldocuments-rabbitmq-1` permaneceram saudáveis. A imagem compartilhada da ferramenta k6 foi mantida em cache. Não foi usado nenhum comando global de prune.

As credenciais foram aleatórias e temporárias, armazenadas fora do repositório. O arquivo `.env` real não foi lido nem alterado. O Compose não definiu limites rígidos de CPU/memória; portanto, as medições compartilharam o daemon com serviços locais preexistentes. Não houve coleta direta do uso total de CPU do host.

## Dataset e método

`prepare.js` criou 1.000 documentos sintéticos válidos, antes das medições: NFe 4.00 (334), CTe 4.00 (333) e NFS-e nacional 1.01 (333). Os corpos foram gerados a partir das fixtures sintéticas e ajustados a 1, 16 ou 64 KiB com comentários XML inofensivos; esses tamanhos testam transporte e leitura, não modelam uma distribuição real. Não foram usados documentos, CPF ou CNPJ de clientes reais, e os XMLs não são prova de validade fiscal, assinatura ou autenticidade.

O smoke funcional final exercitou cinco operações e passou em todos os checks. Durante a correção do harness ocorreram duas tentativas de smoke com erros de referência JavaScript, ambas corrigidas antes das medições: a primeira falhou antes de gravar; a segunda falhou depois de uma ingestão sintética `201`. O smoke aprovado anterior e o smoke final também fizeram uma ingestão sintética cada. Assim, o dataset tinha 1.003 documentos antes das medições formais; esse ponto de partida é preservado nos totais abaixo. O validador offline das fixtures passou em 9/9 checks.

O preparo levou 15,9 s para 1.000 uploads sequenciais e ficou fora do tempo medido. O `setup()` de cada execução enumerou o dataset e conferiu a fixture de replay; essas requisições não entram nas métricas customizadas por operação. O smoke foi o aquecimento funcional. Não foi executado um aquecimento dedicado antes de cada cenário; portanto, caches locais e JIT podem influenciar os resultados.

Perfis utilizados:

- Ingestão distinta: modelo aberto `constant-arrival-rate`, 1 iteração/s por 60 s, máximo de 2 VUs; duas repetições.
- Replay sequencial: 1 iteração/s por 30 s, máximo de 2 VUs.
- Replay concorrente: modelo fechado `constant-vus`, 5 VUs por 60 s; uma repetição.
- Detalhe, listagem, filtros e carga mista: modelo aberto a 3 iterações/s por 120 s, 4 VUs pré-alocados e máximo de 6; cenários representativos repetidos conforme a tabela.
- Confirmação de detalhe após o resultado atípico: 1 iteração/s por 60 s. O perfil elevado de 5/s não foi executado.

Cada iteração gera uma requisição medida. A carga mista usa 40% detalhe, 25% listagem, 20% filtros, 10% ingestão nova e 5% replay; é uma hipótese sintética, não uma distribuição de produção. `req/s` e latências abaixo usam métricas customizadas de carga e excluem as requisições do `setup()`. P50 é a mediana reportada pelo k6; P95/P99 são percentis de duração HTTP.

## Resultados por cenário

| Execução | Operação | Requests | req/s | P50 ms | P95 ms | P99 ms | Erros HTTP | Status | Drops |
|---|---|---:|---:|---:|---:|---:|---:|---|---:|
| A1 | Ingestão distinta | 61 | 1,014 | 11,69 | 53,75 | 65,07 | 0 | 61 × 201 | 0 |
| A2 | Ingestão distinta | 60 | 0,999 | 16,44 | 40,13 | 46,07 | 0 | 60 × 201 | 0 |
| B-sequencial | Replay idempotente | 31 | 1,029 | 10,46 | 25,39 | 33,09 | 0 | 31 × 200 | 0 |
| B-5 VUs | Replay idempotente concorrente | 295 | 4,892 | 10,65 | 36,52 | 48,54 | 0 | 295 × 200 | 0 |
| C1 | Detalhe individual | 361 | 3,006 | 5,97 | 13,14 | 30,33 | 0 | 361 × 200 | 0 |
| C2 | Detalhe individual | 345 | 2,868 | 7,60 | 516,88 | 2.908,79 | 0 | 345 × 200 | 16 |
| C-confirmação leve | Detalhe individual | 60 | 0,999 | 6,02 | 18,51 | 23,58 | 0 | 60 × 200 | 0 |
| D | Listagem paginada | 360 | 2,995 | 8,30 | 21,77 | 60,36 | 0 | 360 × 200 | 0 |
| E | Filtros combinados | 361 | 3,004 | 7,20 | 16,45 | 32,80 | 0 | 361 × 200 | 0 |
| F1 | Detalhe | 145 | 1,207 | 4,91 | 10,64 | 18,52 | 0 | 145 × 200 | 0 |
| F1 | Listagem | 90 | 0,749 | 7,25 | 13,49 | 16,85 | 0 | 90 × 200 | 0 |
| F1 | Filtros | 72 | 0,600 | 6,72 | 13,11 | 19,82 | 0 | 72 × 200 | 0 |
| F1 | Ingestão distinta | 36 | 0,300 | 17,47 | 63,23 | 112,07 | 0 | 36 × 201 | 0 |
| F1 | Replay idempotente | 18 | 0,150 | 5,03 | 11,57 | 14,03 | 0 | 18 × 200 | 0 |
| F2 | Detalhe | 145 | 1,207 | 4,70 | 15,26 | 29,00 | 0 | 145 × 200 | 0 |
| F2 | Listagem | 90 | 0,749 | 7,66 | 13,47 | 17,19 | 0 | 90 × 200 | 0 |
| F2 | Filtros | 72 | 0,599 | 6,38 | 20,29 | 29,11 | 0 | 72 × 200 | 0 |
| F2 | Ingestão distinta | 36 | 0,300 | 14,86 | 31,10 | 41,27 | 0 | 36 × 201 | 0 |
| F2 | Replay idempotente | 18 | 0,150 | 5,72 | 26,07 | 27,53 | 0 | 18 × 200 | 0 |

As 16 iterações descartadas em C2 significam que aquela execução não alcançou a taxa oferecida de 3/s. A exportação CSV registrou 20 respostas acima de 500 ms, 11 acima de 1 s e 7 acima de 2 s; a maior observada foi 4.018,96 ms. Não houve erro HTTP ou check funcional. A repetição C1 atingiu a taxa configurada; a confirmação leve também não descartou iterações. Isso evidencia variabilidade local, mas não identifica sua causa. Não se aumentou o perfil após a ocorrência.

Os dados conservados incluem P50, P95 e P99 por operação para as execuções listadas. As repetições de A e F retornaram somente os status esperados: novos documentos `201`, replays e consultas `200`. O relatório não agrega percentis de repetições diferentes, pois percentis não podem ser combinados corretamente a partir de resumos isolados.

## Processamento assíncrono, idempotência e integridade

O amostrador local consultou PostgreSQL e RabbitMQ a cada cinco segundos durante A2, os dois replays e F1/F2. Máximos são observados por amostragem, não representam pico absoluto.

| Execução | Outbox pendente máximo amostrado | Eventos terminais | RabbitMQ ready/unacked máximos | Inbox = resumos nas amostras | Drenagem observada |
|---|---:|---:|---:|---|---:|
| A2 | 1 | 0 | 0 / 0 | Sim | 0 s, já drenado na primeira verificação |
| B-sequencial | 0 | 0 | 0 / 0 | Sim | 2 s |
| B-5 VUs | 0 | 0 | 0 / 0 | Sim | 1 s |
| F1 | 2 | 0 | 0 / 0 | Sim | 0 s, já drenado na primeira verificação |
| F2 | 1 | 0 | 0 / 0 | Sim | 1 s |

O limite de drenagem foi 300 s em todas as verificações; nenhuma o excedeu. Após as cargas, o banco descartável continha 1.196 documentos, 1.196 conteúdos XML originais, 1.196 eventos Outbox publicados, 1.196 registros Inbox e 1.196 resumos. Havia zero eventos pendentes ou terminais. As verificações encontraram zero documentos sem XML, evento, Inbox ou resumo; zero identidades fiscais duplicadas; zero hashes duplicados.

O replay sequencial e o replay com 5 VUs enviaram os mesmos bytes sintéticos preparados. Foram observados 326 `200` nos cenários B e nenhum crescimento entre documentos, conteúdos, Outbox, Inbox ou resumos; o harness também conferiu que o ID retornado era o ID original. A carga mista adicionou 72 documentos distintos, todos drenados. Esses resultados comprovam somente os cenários e cargas executados, não entrega exactly-once nem todas as falhas possíveis.

## Filtros e planos PostgreSQL

No dataset final de 1.196 documentos sintéticos, as seletividades observadas foram: `taxId=LOAD-ISSUER-01`: 46; `stateCode=SP`: 211; `type=NFe`: 402; intervalo de emissão usado: 38; combinação dos cinco filtros: 4. Não foram criados índices nem migrations.

`EXPLAIN (ANALYZE, BUFFERS)` foi executado somente no banco descartável, com cache aquecido e tabela pequena. Valores em milissegundos:

| Consulta | Plano/nó observado | Linhas reais | Execução | Buffers/observação |
|---|---|---:|---:|---|
| Detalhe por ID | `Index Scan` em `pk_fiscal_documents` | 1 | 0,039 ms | 3 buffers hit |
| Primeira página, 20 itens | `Index Scan` em `ix_fiscal_documents_issued_id` | 20 | 0,095 ms | 22 buffers hit |
| Página profunda, offset 900 | Mesmo índice; leu 920 linhas e retornou 20 | 20 | 1,147 ms | 913 buffers hit |
| Primeira página, 100 itens | Mesmo índice | 100 | 0,052 ms | 101 buffers hit |
| Intervalo de emissão | Bitmap index/heap scan e quicksort | 38 | 0,444 ms | 36 buffers hit |
| `taxId` (emissor ou destinatário) | Bitmap scans nos índices de emissor/destinatário e sort | 46 | 0,660 ms | 39 buffers hit |
| UF `SP` | Bitmap scan em `ix_fiscal_documents_state` e top-N sort | 100 de 211 | 0,281 ms | 33 buffers hit |
| Tipo NFe | Index scan por emissão; 239 linhas removidas pelo filtro | 100 de 334 | 0,346 ms | 334 buffers hit |
| Filtros combinados | BitmapAnd por data/UF; 15 linhas removidas por filtros restantes | 4 | 0,149 ms | 21 buffers hit |
| Contagem total | `Seq Scan` | 1.196 | 0,361 ms | 40 buffers hit |
| Reserva da Outbox | `EXPLAIN VERBOSE`, sem execução; usa índice pending e chave primária | Não executada | Não medido | A instrução é mutável; não foi usado `ANALYZE` |

O custo do offset profundo cresceu em linhas visitadas, como esperado pela paginação por offset, mas estes dados pequenos e quentes não demonstram comportamento em produção nem justificam mudança de estratégia. O `Seq Scan` da contagem não é tratado como defeito. Não houve leitura de buffers de disco indicada nos planos capturados.

## Recursos observados

`docker stats` foi coletado em janelas de carga com amostras aproximadas de 5–7 s. Os valores abaixo são máximos amostrados, não picos absolutos; médias não foram preservadas. Percentuais de CPU Docker podem exceder 100% por usar mais de um núcleo.

| Serviço | CPU máxima amostrada | Memória máxima amostrada |
|---|---:|---:|
| API | 220,60% | 158,8 MiB |
| Worker | 20,88% | 102,1 MiB |
| PostgreSQL descartável | 96,78% | 47,3 MiB |
| RabbitMQ descartável | 193,07% | 171,0 MiB |

O gerador foi amostrado durante a confirmação leve, mas os valores não foram preservados para este relatório. Não houve amostragem direta da CPU total do host nem coleta contínua simultânea de todos os containers durante o pico de C2; portanto, não é possível atribuir o pico de latência à aplicação, ao gerador ou à contenção externa.

## Riscos, limitações e próximos passos

- O resultado C2 é a principal ressalva: taxa oferecida não alcançada e cauda atípica em uma repetição; nenhuma meta de produção foi definida.
- A confirmação leve não reproduziu o pico, mas não substitui reprodução independente em daemon isolado com telemetria simultânea do host, todos os containers e gerador.
- Os testes usaram até 1.196 documentos sintéticos, uma única máquina ARM64, cache aquecido e baixa taxa de chegada. Não medem escalabilidade, múltiplos hosts, disco sob pressão, produção, segurança contra DoS ou documentos reais.
- O amostrador de backlog pode perder picos menores que cinco segundos. Os tempos de drenagem são arredondados à resolução do timer e à primeira verificação bem-sucedida.
- CSV/JSON brutos, logs de execução, credenciais e banco temporário foram mantidos fora do repositório e os dados/recursos descartáveis foram removidos.
- Scripts PowerShell foram escritos para portabilidade, mas não foram executados porque `pwsh` não estava disponível neste host. As rotas Bash/macOS foram executadas.

Não foram feitas otimizações especulativas, e a investigação complementar de latência (Fase 9A) não foi executada. Como possível melhoria futura, caso haja tempo e autorização, pode-se repetir o cenário C em ambiente isolado, coletando CPU/memória do host, API, Worker, PostgreSQL, RabbitMQ e gerador durante a mesma janela e preservando a taxa oferecida e as iterações descartadas. Isso não foi requisito para o aceite atual. Qualquer ajuste de VUs, limites, configuração de produção, aplicação, consulta ou índice requer revisão e aprovação antes de alterar o sistema.

## Validações e arquivos

| Verificação | Resultado |
|---|---|
| Restore e `dotnet tool restore` | Concluídos |
| Build Release | Sucesso, 0 warnings e 0 errors |
| Suíte completa NUnit convencional | 483 aprovados: 222 unitários, 257 integração, 4 arquitetura; 0 falhas. O teste de curl explicitamente marcado foi executado separadamente |
| Suíte sem Docker | 316 aprovados: 222 unitários, 90 integração, 4 arquitetura; 0 falhas |
| Categoria PostgreSQL | 147 aprovados |
| Categoria RabbitMQ | 30 aprovados |
| Categoria Dispatcher | 16 aprovados |
| Categoria Kestrel | 12 aprovados |
| Fluxo explícito de exemplos curl | 1 aprovado |
| `dotnet format --verify-no-changes` | Sucesso |
| Auditoria NuGet transitiva | Nenhum pacote vulnerável reportado pelas fontes consultadas |
| EF Core `has-pending-model-changes` | Nenhuma alteração pendente |
| Validação offline de XML sintético | 9/9 checks |
| Smoke k6 final | Checks aprovados; tráfego apenas no Compose descartável |
| Whitespace e sintaxe Bash | Sem whitespace final; scripts Bash válidos |
| PowerShell | Não executado; PowerShell indisponível neste host |

As categorias Testcontainers foram executadas após remover o projeto de benchmark; elas criaram e descartaram seus próprios containers de teste. Os totais por categoria se sobrepõem à suíte convencional e não devem ser somados aos 483.

Arquivos versionáveis desta fase: `README.md`, `tests/FiscalDocuments.LoadTests/` e este relatório em `docs/performance/load-test-report.md`. O consolidado de fontes públicas foi mantido fora do repositório, conforme indicado acima. Nenhum commit ou push foi realizado.
