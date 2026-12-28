# Plan: etapa 4 — teste de caos

Complementa os planos aprovados em `PROJ-001` e `FEAT-001` a `FEAT-003`. O que está lá e não é citado aqui continua valendo.

**Segunda versão.** A primeira foi aprovada em 27/12/2026. O teste de caos, já escrito, achou dois defeitos em `src/`, fora do escopo dela. O autor decidiu corrigi-los nesta tarefa. O que mudou: os critérios A14 e A15, a seção "Defeitos encontrados", duas decisões, a invariante C3, a tarefa 4 e `src/ServiceDefaults/` no escopo.

## Goal and acceptance criteria

Provar, com um comando e números medidos, a promessa do projeto: nenhum pedido aceito se perde e nenhum é cobrado duas vezes, mesmo com queda do Payments e do RabbitMQ.

- A12: com pedidos chegando, o teste derruba o Payments e depois o RabbitMQ, religa os dois e confere, em até 5 minutos depois da última volta:
  - todo pedido aceito existe, e nenhum pedido a mais foi criado;
  - todo pedido terminou `Confirmed` ou `Cancelled`;
  - `Confirmed` tem exatamente uma cobrança, sem estorno, com o valor do pedido, e a reserva dele está `Reserved`;
  - `Cancelled` tem saldo zero no gateway, e a reserva dele não está `Reserved`. A linha e os itens de uma reserva devolvida continuam na tabela, como registro;
  - todo lançamento novo no gateway pertence a um pedido aceito. É assim que uma segunda cobrança apareceria: o índice único do gateway impede duas na mesma chave, mas não uma com outra chave;
  - todo pedido aceito com o RabbitMQ fora teve a reserva decidida: ela tem itens ou está `Rejected`. Sem isto, uma mensagem perdida passaria despercebida, porque o prazo cancelaria o pedido;
  - para cada produto, estoque inicial = disponível + vendido;
  - nenhuma mensagem nova ficou morta, e nenhuma ficou por processar: o outbox está vazio, e no inbox só há as já tratadas, os prazos e os lembretes agendados.
  - o PostgreSQL não recusou nenhuma conexão por falta de vaga, e nenhum serviço se reiniciou sozinho. O programa lê isso no log do PostgreSQL, desde o início do teste, e no contador de reinícios do Docker, lido antes de cada religada e no fim. Sem isto, o teste passaria com o defeito 1: foi o que aconteceu numa das execuções.
- A14: em funcionamento, os quatro serviços juntos não pedem mais conexões do que o PostgreSQL aceita. O preparo e dois processos do mesmo serviço ao mesmo tempo ficam fora da conta.
- A15: se um serviço perde o banco e o RabbitMQ cai enquanto isso, ele volta a processar a fila sem ajuda de ninguém quando os dois voltam. Com o RabbitMQ ainda fora, a API do Orders continua aceitando pedidos.
- O teste falha se não provou nada. Exige pelo menos uma cobrança feita e ainda sem resultado gravado na queda do Payments, pelo menos um pedido aceito com o RabbitMQ fora, e no fim pelo menos um `Confirmed` e um `Cancelled` com estorno.
- Se a falha da `main` se repetir, o CI mostra os números do coletor e o registro do Loki (ver "Falha na main").
- O README final traz os números medidos e o comando que os reproduz.

**O que o teste não prova:** que um pedido cobrado durante a queda do Payments seja confirmado depois. O Wolverine leva cerca de 1 minuto para dar por morto o processo que caiu, e com o prazo de 1 minuto esse pedido é cancelado e estornado. O outro caso já é provado por `PaymentsCrashTests` (A6). O README diz isso.

**Fora do escopo:** corrigir o Wolverine ou avisar os autores dele, o que fica a critério do autor; derrubar Orders, Inventory ou PostgreSQL (o Orders e o Payments já têm teste de queda próprio, `OrdersCrashTests` e `PaymentsCrashTests`), Kubernetes e atualização de versão (A13, etapa 5), teste de carga. Se o teste achar outro defeito em `src/`, o trabalho volta ao planejamento.

**Autoria.** Como nas etapas anteriores: o agente escreve, e o autor revisa no PR.

## Decisions for the Plan Gate

| Decisão | Escolha | Motivo e custo |
|---|---|---|
| Prazo do pedido durante o teste | 1 minuto, no lugar de 5, por uma variável nova no Compose (`ORDERS_DEADLINE`) | A queda do Payments dura mais que o prazo, o que força cancelamento com estorno. Com 5 minutos, quase todos seriam confirmados, e essa metade da promessa não seria provada. Custo: o número de cancelados é do teste, e não do uso normal; o README diz isso |
| Onde roda | No Compose, na máquina local e no CI, a cada PR | Uma regressão aparece no PR. Custo: cerca de 5 minutos a mais num job que hoje leva 4 e tem limite de 20 |
| Como conferir | Lendo os quatro bancos direto, e não pela API | A API não mostra cobrança nem reserva. Só o teste faz isso; nenhum serviço lê o banco de outro |
| Diagnóstico da falha na `main` | Dentro desta tarefa, e não num `BUGFIX` separado | Sem causa conhecida não há o que corrigir, só o que registrar, e o passo do caos roda depois daquele. Custo: o PR trata de dois assuntos |
| Limite de conexões | 10 por pool, fixo no código, para todos os serviços | Pela conta de "Defeitos encontrados", sobram conexões para o preparo e a administração. Aumentar `max_connections` só mudaria o ponto em que o banco recusa. Custo: num pico, uma requisição pode esperar por uma conexão |
| RabbitMQ volta com um consumidor pausado | O serviço se encerra, e o Compose o inicia de novo | É o instante em que os consumidores perdidos do Wolverine se religam. O sistema já foi feito para sobreviver ao fim de um processo. Custo: alguns segundos sem o serviço, nessa falha dupla. Se o banco ainda estiver fora, o serviço só volta depois dele, com até 1 minuto de espera do Docker, e as mensagens que já eram do processo antigo podem esperar mais 1 minuto. Com prazo curto, isso cancela pedidos |

## Defeitos encontrados

Medidos em 27/12/2026, com as imagens da etapa 3.

**1. O PostgreSQL fica sem conexões.** Ao recuperar o atraso, os serviços passam das 100 que ele aceita: o Npgsql permite 100 por pool, e cada serviço que usa o Wolverine abre mais de um. Aconteceu nas duas execuções do teste de caos. Na primeira, o Payments travou e o teste falhou. Na segunda, tudo terminou, mas com 719 conexões recusadas.

**Correção:** no máximo 10 conexões por pool. Orders, Inventory e Payments têm dois pools cada, o do Entity Framework e o do Wolverine, e mais uma conexão em que o Wolverine elege o líder. O gateway tem um pool. O teto é 3 × (2 × 10 + 1) + 10 = 73, e o PostgreSQL aceita 97 fora as 3 reservadas ao administrador. Numa cópia com esse limite, o teste de caos passou com pico de 54 conexões, nenhuma recusa e nenhuma espera por conexão que vencesse.

**2. Mensagens podem ficar presas até o Payments ser reiniciado.** Reproduzido fechando o banco só para ele por 30 segundos e derrubando o RabbitMQ por 12 nesse intervalo: 96 pedidos ficaram parados em `AwaitingPayment`, mesmo com o limite de conexões. Só o banco fora, com o RabbitMQ no ar, não causou isso.

A causa está no Wolverine 7.4.3, a versão mais recente, e continua no código de desenvolvimento dele:

1. O banco falha, e ele pausa o consumidor. Depois de 2 segundos tenta retomar, com esperas cada vez maiores.
2. Se o banco responde nesse instante e o RabbitMQ está fora, abrir o consumidor falha. Por isso o defeito precisa de um banco que falha e volta, e não de um fechado o tempo todo. `RabbitMqTransport.buildListener` não descarta o objeto criado, que continua registrado para voltar com a conexão. Cada tentativa deixa mais um.
3. O RabbitMQ volta, e todos se religam. Enquanto o banco continua falhando, cada um recebe 32 mensagens e não consegue gravá-las. O Wolverine tenta devolvê-las publicando uma cópia pela exchange padrão, que nossos usuários não podem usar, e desiste. Num consumidor normal, a pausa fecha o canal e o RabbitMQ entrega tudo de novo. Os perdidos ninguém fecha: as mensagens ficam com eles. No caso medido foram 3 tentativas, 3 consumidores a mais e 96 mensagens.

O log mostra essa ordem: três aberturas que falham e, na volta da conexão, três canais abertos de uma vez. O reinício do processo devolve as mensagens à fila.

**Correção:** `ListenerWatchdog`, um serviço em segundo plano de `ServiceDefaults`. A cada segundo ele vê se algum consumidor está pausado e quantas vezes a conexão com o RabbitMQ voltou, número que o Wolverine publica (`IBrokerHealthProbe`). Se ela voltou durante uma pausa, registra o motivo e encerra o serviço com código 1. `ServiceCommands` passa a devolver esse código. Como o Wolverine espera 2 segundos antes de cada tentativa, a pausa é vista antes de a primeira falhar. Ela é lembrada por 5 segundos, para o caso de o consumidor voltar um instante antes de o contador subir. Se o encerramento passar de 30 segundos, o processo é cortado; o inbox e o outbox guardam o que faltou.

Encerrar já na pausa, sem olhar o RabbitMQ, foi testado e descartado: o serviço não inicia com o RabbitMQ fora, e uma falha curta do banco deixaria a API parada durante toda a queda dele.

Testado numa cópia com as duas correções:

- a falha dupla, duas vezes: o Payments se encerrou uma vez em cada, e os 400 pedidos de cada uma chegaram ao fim sem ajuda. Na segunda ele reiniciou mais uma vez, porque o banco ainda recusava conexões quando ele voltou;
- o Orders sem banco por cerca de 10 segundos, com o RabbitMQ fora: aceitou 4 de 5 pedidos assim que o banco voltou, ainda sem o RabbitMQ, e não se reiniciou. O consumidor dele não chegou a ser pausado; o caso com pausa fica para o teste do A15;
- o teste de caos completo: passou, sem nenhuma conexão recusada e sem nenhum serviço se encerrar.

**Alternativas descartadas:** permitir que os serviços escrevam na exchange padrão do RabbitMQ, o que evitaria as mensagens presas, mas deixaria cada um publicar em qualquer fila e quebraria o isolamento entre eles; reduzir o `consumer_timeout` do broker, porque os consumidores perdidos voltariam a pegar mensagens; e uma cópia corrigida do Wolverine, que o projeto teria de manter.

## Architecture

`chaos/ChaosRunner`, um console .NET sem pacotes novos. Usa `HttpClient` para os pedidos e o comando `docker compose` para o resto.

| Parte | Papel |
|---|---|
| `Program` | O roteiro, o resumo e o código de saída |
| `ComposeEnvironment` | Derrubar, religar e consultar. É a parte que a etapa 5 troca por uma do Kubernetes; sem interface até lá |
| `Load` | Envia pedidos e guarda os aceitos. Falha de rede, timeout e 5xx são repetidos com a mesma chave. Uma chave que ficar sem resposta faz o teste falhar com essa explicação, porque o pedido dela pode existir |
| `Snapshot` e `Verification` | Os dados lidos e a função pura que devolve a lista de problemas |

### Roteiro

1. Espera os pedidos em aberto terminarem, por até 6 minutos, para a conta do estoque fechar. Confere se há estoque para uma execução, sem contar a régua, que acaba logo na primeira. Guarda o estoque, os pedidos, os lançamentos e as mensagens mortas que já existiam, e a hora de início, para ler o log do PostgreSQL só a partir dela.
2. Recria Orders e gateway com prazo de 1 minuto, `GATEWAY_MODE=Approve`, resposta do gateway em 0,5 segundo e 10% de erros em que ele cobra e responde 503.
3. Envia 3 pedidos por segundo. Um em cada 25 pede a régua, que tem 5 unidades, para haver falta de estoque.
4. Depois de 20 segundos, envia 60 pedidos de uma vez, para o Payments estar no meio de cobranças. Assim que houver pagamento `Pending`, `docker compose kill payments` (SIGKILL). Conta as cobranças que o gateway fez e o Payments não gravou. Se não houver nenhuma, religa e repete, até 3 vezes.
5. Religa o Payments depois de 75 segundos: mais que o prazo do pedido e que o minuto que o Wolverine leva para dar por morto o processo que caiu.
6. Depois de 15 segundos, `docker compose kill rabbitmq`, por 20 segundos: bem menos que o prazo, para nenhum pedido vencer antes de a reserva ser decidida. A API continua aceitando pedidos.
7. Religa o RabbitMQ, envia pedidos por mais 20 segundos, espera todos os envios, todos os pedidos terminarem e não sobrar mensagem por processar. Isso exige duas leituras iguais, com alguns segundos entre elas, porque uma mensagem pode estar no RabbitMQ, fora das tabelas. O limite é de 5 minutos.
8. Confere os bancos, as conexões recusadas e os reinícios, e imprime o resumo. Em caso de falha, imprime também o id, o status e a linha do tempo dos pedidos com problema, e as últimas linhas de log de Orders e gateway, que se perdem ao recriá-los. O resumo mostra também quanto o RabbitMQ levou para voltar a aceitar conexão: se demorar mais que uns 35 segundos, o prazo pode vencer antes da reserva.
9. Devolve o ambiente ao normal, também em caso de erro ou Ctrl+C.

- Religar é `docker start` no contêiner, com o id dado pelo Compose. `docker compose start` também rodaria de novo o passo de preparação.
- Uma execução usa cerca de 550 pedidos. A partir da terceira, alguns produtos acabam, e o README manda recriar o ambiente.
- As leituras trazem as tabelas inteiras e filtram em memória. Centenas de ids não cabem na linha de comando do Windows.
- O resumo traz: pedidos aceitos, total e durante cada queda; tentativas da API que falharam; cobranças em curso na queda; confirmados; cancelados, com e sem estorno; mensagens mortas; conexões recusadas; tempo da volta até o último pedido terminar.
- Os tempos e o ritmo podem ser ajustados na implementação, se a máquina do CI exigir. Os critérios do A12 e o limite de 5 minutos, não.

### Viabilidade

Testado em 27/12/2026 com um protótipo descartável e as imagens de produção da etapa 3, sem mudar código. A última coluna usa os parâmetros deste plano e 2 CPUs, como as do CI. As outras duas usavam gateway em 1 segundo, RabbitMQ fora por 30 e rajada menor ou nenhuma:

| | 16 CPUs, 5 pedidos/s | 4 CPUs, 3 pedidos/s | 2 CPUs, plano |
|---|---|---|---|
| Aceitos, sem nenhuma falha da API | 832 | 516 | 532 |
| Cobranças em curso na queda | 4 | 4 | 5 |
| `Confirmed`, com uma cobrança | 439 | 110 | 276 |
| `Cancelled` com cobrança e estorno | 362 | 332 | 213 |
| `Cancelled` sem cobrança | 31 | 74 | 43 |
| Mensagens mortas | 0 | 0 | 0 |
| Aceitos sem RabbitMQ, com a reserva decidida | não medido | não medido | 64 de 64 |
| Da volta do RabbitMQ até o último pedido terminar | 47 s | 127 s | 48 s |

O limite de 5 minutos tem folga sobre o pior caso medido. Um pedido que dependesse do terceiro lembrete de cancelamento chegaria perto do limite, uns 4 minutos e 50 segundos; nenhuma execução precisou disso.

Logo depois do último pedido, nas execuções com 16 e 4 CPUs, o outbox estava vazio e no inbox só havia mensagens tratadas e prazos agendados. Com 2 CPUs, essa leitura só foi feita minutos depois.

**O que o protótipo mostrou e o README vai dizer:** depois de uma queda maior que o prazo, os pedidos vencidos são cobrados e estornados em seguida, porque a cobrança está na frente do cancelamento na fila. O valor retido termina em zero, mas o cliente veria os dois lançamentos.

## Threat model

- **Dados:** fictícios, `Internal`. O programa lê pedidos, reservas e lançamentos; não lê chaves de idempotência, corpos de mensagens nem `deploy/.secrets`.
- **O que muda:** o limite de conexões e o encerramento automático nos serviços; um programa que derruba contêineres e lê os bancos como administrador local, uma variável no Compose, um passo no CI e o registro do Loki e do coletor impresso quando o CI falha.

| # | Invariante | Controle | Evidência |
|---|---|---|---|
| C1 | O teste só derruba serviços deste projeto | Todo comando leva `-p order-saga -f <raiz>/docker-compose.yml`, que vence uma variável `COMPOSE_PROJECT_NAME` do shell. Os alvos são fixos no código, e o id usado para religar vem desse mesmo comando | Teste unitário dos argumentos montados |
| C2 | O teste não altera os bancos nem consegue esconder uma falha corrigindo um dado | Uma única função de leitura, que liga `default_transaction_read_only` em cada chamada. As consultas são fixas no código | Teste unitário dos argumentos montados; ao iniciar, o programa confere `transaction_read_only = on` por essa função |
| C3 | Um cliente da API não consegue fazer um serviço se reiniciar | O encerramento exige que a conexão com o RabbitMQ caia e volte, o que nenhuma chamada à API provoca diretamente. Esgotar o pool pode pausar um consumidor, e só isso não encerra | Teste de integração: consumidor pausado com o RabbitMQ no ar, e o serviço segue de pé. Medido também: 300 pedidos simultâneos, 900 no total, todos aceitos, sem reinício |
| S5 | Nenhum segredo na saída | O `psql` roda dentro do contêiner, pelo socket local, sem senha. O resumo só tem contagens e ids de pedido. Os logs impressos numa falha são os mesmos que o CI já imprime. O registro do Loki e do coletor não traz o conteúdo da telemetria | Leitura na revisão, com uma amostra desse registro |
| S6 | Nenhuma porta nova | Bancos lidos por `docker compose exec` | `ExposureTests`, já existente |
| S7, S8 | No máximo uma cobrança; cancelado não retém valor | Já implementados | O próprio teste de caos, com o sistema inteiro |

- **CI:** mesmas permissões, `contents: read`. O passo novo não usa nenhuma entrada do PR em shell.
- **`ORDERS_DEADLINE`:** quem a define já controla o Compose. O Orders recusa iniciar fora da faixa de 1 segundo a 1 dia.
- **Risco residual da sobrecarga:** pedidos demais podem sobrecarregar o RabbitMQ, que derruba conexões, e não há limite de requisições (já em `SECURITY.md`). Se um consumidor estiver pausado nesse momento, o serviço se reinicia.
- **Risco residual do Wolverine:** o defeito continua nele. A proteção cobre a forma encontrada; outra combinação de falhas pode prender mensagens até um reinício. A conta das conexões vale para uma cópia de cada serviço, e a etapa 5, com réplicas, precisa refazê-la.
- **Risco residual:** `DOCKER_HOST` ou `DOCKER_CONTEXT` apontando para outra máquina levam o teste para lá, onde ele só atingiria um projeto chamado `order-saga`. Se o processo for morto à força, um serviço pode ficar parado ou com o prazo curto. `docker compose up -d` devolve ao normal, e o README diz isso.

## Falha na main

O CI da `main` falhou depois do merge da etapa 3: `check_observability.py` não achou nenhum log no Loki. O mesmo código passou no PR, 11 minutos antes. O passo do caos vem depois e não rodaria.

- **O que se sabe:** traces e métricas chegaram; os logs, de nenhum serviço. O registro interno do Loki fica desligado, então o CI não guardou a causa.
- **Não reproduzido:** 4 contêineres isolados, 9 inicializações e 6 execuções do roteiro do CI com 2 CPUs passaram.
- **Decisão:** sem causa, não há correção honesta, e repetir às cegas esconderia um defeito. O script passa a dizer, na falha, quantos logs o coletor recebeu, enviou e recusou, números que o Prometheus já guarda, e o CI liga o registro do Loki e do coletor e o imprime com `docker compose logs` quando o job falha, sem action nova. O job que falhou é rodado de novo. Se a falha se repetir no PR, o caos não roda, o fato fica registrado no `review.md`, e o job é repetido. Se a causa aparecer, a correção vira uma tarefa `BUGFIX`.

## Repository write scope

`src/ServiceDefaults/`, `chaos/`, `tests/`, `docs/`, `.memory-bank/`, `README.md`, `SECURITY.md`, `docker-compose.yml`, `OrderSaga.slnx`, `.github/workflows/ci.yml`

Ações externas: abrir e atualizar o PR desta tarefa; rodar de novo os jobs que falharam no CI deste repositório.

## Ordered tasks and tests

1. **Diagnóstico da falha na main**, como descrito acima. Evidência: a mensagem com o Loki parado de propósito.
2. **`Verification` e `Snapshot`.** Testes unitários: um retrato correto não gera problema; e um `Theory` em que cada defeito é apontado: pedido perdido, a mais ou sem fim; confirmado sem cobrança, com valor errado, estornado ou sem reserva; cancelado com saldo ou com reserva; lançamento sem pedido; reserva não decidida; mensagem morta; estoque que não fecha; conexão recusada; e serviço reiniciado. Sem eles, o teste de caos poderia passar por não conferir nada.
3. **`ChaosRunner` e `ORDERS_DEADLINE`.** Um teste unitário para os argumentos de C1 e C2. Evidência: duas execuções locais seguidas, a primeira em ambiente novo, e outra com 2 CPUs.
4. **Correções em `src/ServiceDefaults/`.** O limite em `DatabaseExtensions`; `ListenerWatchdog`, registrado em `MessagingExtensions`; e o código de saída em `ServiceCommands`. As medições da tarefa 3 são feitas depois desta. Testes:
   - A14: a conta das conexões, com o `max_connections` da imagem e o limite do código. Ele não percebe um terceiro pool; quem percebe é o teste de caos, pelas recusas.
   - A15, na integração: com o Payments limitado a uma conexão, derrubada a cada segundo, o RabbitMQ para e volta, e só depois o banco volta. O RabbitMQ só volta depois de o log mostrar a pausa e a abertura que falhou, com mensagens na fila, e até aí o processo tem de seguir de pé. O banco segue falhando até aparecer um erro de gravação depois da volta. Com o banco normal, o teste inicia o serviço de novo só se ele tiver saído, e todos os pedidos precisam terminar. É visto falhando sem a correção, com pedidos parados.
   - C3, no mesmo arquivo: a mesma falha do banco, sem derrubar o RabbitMQ. Exige ver a pausa no log, e o serviço não se encerra.
5. **CI.** Um passo depois da verificação do painel. Evidência: o PR.
6. **Documentos.** README: seção do teste de caos com roteiro, tabela de resultados, máquina usada, o que não é provado e a etapa marcada; resumo em inglês. `SECURITY.md` e Memory Bank, no que mudar.

Rodam localmente os testes unitários, `ExposureTests`, o teste novo de integração e os que derrubam o RabbitMQ ou um serviço, que passam pelo código alterado. A suíte inteira, no CI.

## Dependency / supply-chain changes

Nenhuma.

## Artifact review

**Primeira versão.** Revisão independente em 27/12/2026: `CHANGES_REQUESTED`, com 4 achados altos, 7 médios e 3 baixos. Todos foram tratados neste plano pelo autor. Os que mudaram o desenho:

- uma cobrança dupla com outra chave não seria vista, e uma mensagem perdida ficaria escondida pelo prazo;
- uma variável do shell poderia desviar o teste para outro projeto da máquina;
- o cenário não tinha sido medido com as 2 CPUs do CI nem com os parâmetros finais;
- a `main` estava vermelha.

Na segunda rodada, o revisor confirmou as correções e pediu 3 ajustes de texto, aplicados como ele descreveu, sem terceira rodada.

**Segunda versão.** Revisão independente em 27/12/2026: `CHANGES_REQUESTED`, com 3 achados altos, 6 médios e 3 baixos. Todos foram tratados pelo autor. Os que mudaram o desenho:

- encerrar o serviço em qualquer pausa deixaria a API fora durante a queda do RabbitMQ, e um pico de uso poderia provocá-la. O gatilho passou a exigir a volta da conexão durante a pausa;
- a explicação de como as mensagens ficam presas estava errada;
- o teste do A15 poderia passar sem reproduzir o defeito, e o código de saída seria 0.

Na segunda rodada, o revisor aprovou, com 3 achados médios e 3 baixos, de texto e de teste. Todos foram aplicados, sem nova rodada.
