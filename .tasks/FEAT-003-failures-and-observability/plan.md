# Plan: etapa 3 — falhas e observabilidade

Complementa os planos aprovados em `PROJ-001`, `FEAT-001` e `FEAT-002`. O que está lá e não é citado aqui continua valendo.

## Goal and acceptance criteria

O sistema aguenta um gateway lento ou instável, permite reprocessar o que morreu e mostra o que está acontecendo.

- A9 (restante): uma mensagem morta volta a ser processada por um procedimento documentado, em execução, sem parar o serviço. Se o prazo do pedido ainda não venceu, ele segue de onde parou. Depois do prazo, a mensagem é ignorada e o pedido continua cancelado.
- A10: um único trace acompanha o pedido pelos três serviços, através do RabbitMQ.
- A11: um painel no Grafana mostra pedidos por status, duração da saga, tentativas e mensagens mortas.
- A14 (restante): o Fake gateway simula lentidão e erro por configuração. No erro, ele cobra e responde com falha, que é o pior caso para quem chama.
- A16 (novo): com o gateway falhando, o Payments para de chamá-lo por um tempo, sem recusar pagamento. Se o gateway voltar pelo menos 2 minutos e meio antes do prazo do pedido, ele é cobrado, uma única vez. Vale para a pausa padrão do circuito e sem fila acumulada.

**Fora do escopo:** alertas, retenção longa de telemetria, painel com login, interface para mensagens mortas, teste de caos (etapa 4) e várias instâncias por serviço (etapa 5).

**Autoria.** Como na etapa 2: o agente escreve, e o autor revisa no PR.

## Decisions for the Plan Gate

| Decisão | Escolha | Motivo e custo |
|---|---|---|
| Pacote do Polly | `Polly.Core`, no lugar do `Microsoft.Extensions.Http.Resilience` previsto em `PROJ-001` | O pacote previsto depende do `AddHttpClient`, que o gerador de código do Wolverine recusa. O `Polly.Core` 8.6.5 já vem com o Wolverine; passa a ser referência direta do Payments |
| Como reprocessar | O comando `storage replay` do Wolverine, dentro do contêiner do serviço | Não abre endpoint nem porta. Custo: o filtro é só por tipo de erro, sem escolher uma mensagem |
| Até quando tentar cobrar | `ChargePayment` é tentada até o pedido ser cancelado, no lugar das 5 tentativas da etapa 2 | Com a lista fixa, uma cobrança podia esgotar as tentativas com o gateway já de volta. O cancelamento por prazo muda a linha do pagamento, e a tentativa seguinte para. Custo: a cobrança depende do Orders para parar |
| Métricas de pedido | Lidas do banco a cada 15 segundos, e não contadas a cada mudança | O número bate com o banco mesmo depois de queda ou transação desfeita. Custo: uma consulta periódica por serviço |

## Architecture

### Chamada ao gateway

As proteções em volta de cada chamada, de fora para dentro:

| Proteção | Regra |
|---|---|
| Nova tentativa imediata | Até 2, depois de cerca de 200 e 400 ms, com variação aleatória. Só para erro de rede ou status 5xx, e só nos primeiros 3 segundos da mensagem |
| Circuit breaker | Com metade das chamadas falhando em 30 segundos, e pelo menos 10 chamadas, para de chamar por 15 segundos. Contam erro de rede, 5xx e timeout |
| Timeout | 5 segundos por chamada, agora do Polly. O do `HttpClient` é desligado, porque chegaria como cancelamento, que o circuito não conta |

- **Falha lenta não é repetida na hora.** Ela vai direto para a tentativa agendada, para não prender o consumidor: uma mensagem ocupa no máximo cerca de 9 segundos. O limite de 3 segundos só decide se outra repetição começa. Se cortasse uma chamada em curso, o circuito contaria o corte como sucesso.
- **Um circuito só** para cobrança e anulação: é o mesmo gateway. Ele vale por processo e fica em memória.
- **Circuito aberto e timeout do Polly são resultado desconhecido** (S9), como qualquer outra falha: viram `UnknownGatewayResultException`, o pagamento mantém o status, e a mensagem é reagendada.
- `Gateway:CircuitPause` (15 segundos; de 1 segundo a 5 minutos) e `Gateway:CircuitMinimumCalls` (10; de 2 a 10.000) são configuráveis, o que os testes também usam. Valor fora da faixa impede o serviço de iniciar.
- Repetir é seguro porque toda chamada leva o id do pedido como chave (ADR 3).

**Tentativas agendadas**, depois de um resultado desconhecido:

| Mensagem | Esperas | Quando para |
|---|---|---|
| `ChargePayment` | 5, 15 e 30 segundos, e daí em diante a cada 30 | Quando há resultado, ou quando o cancelamento do pedido muda a linha para `Cancelling` |
| `CancelPayment` | 5, 15, 30, 60 e 120 segundos, como hoje | Esgotada a lista, morre, e o lembrete da saga envia outra |

- As duas ganham até 25% de variação aleatória. Sem isso, os pedidos parados durante uma queda voltariam todos no mesmo instante.
- **De onde vêm os 2 minutos e meio do A16.** No pior caso, uma chamada em curso falha logo depois da volta (5 segundos) e abre o circuito (15). Uma tentativa é recusada pouco antes de ele fechar, e a seguinte encontra a chamada de teste em curso: são duas esperas de 37,5 segundos, cada uma com até 5 para o Wolverine buscar a mensagem agendada. A última chamada leva até 9. Total: 114 segundos, e o resto é folga.
- O Wolverine tem um só contador de tentativas por mensagem, somando todos os tipos de erro. Depois de alguns minutos sem gateway, uma falha temporária do banco já encontraria a lista geral esgotada e mataria a cobrança. Por isso, em `ChargePayment`, falha temporária do banco e conflito de versão também são tentados sem limite.
- Conteúdo inválido vai direto para as mortas. Os demais erros seguem a regra geral.

O circuit breaker do próprio Wolverine foi descartado: ele pausa a fila inteira, e a escolha do projeto é o Polly.

### Fake gateway

| Opção | Efeito | Valores | Compose |
|---|---|---|---|
| `Gateway:Latency` | Espera antes de responder, depois de gravar | 0 (padrão) a 1 minuto | `GATEWAY_LATENCY` |
| `Gateway:ErrorRate` | Fração das chamadas que gravam e respondem 503 | 0 (padrão) a 1 | `GATEWAY_ERROR_RATE` |

Valem para cobrança e anulação. Valor fora da faixa impede o serviço de iniciar. Não há endpoint para mudar isso em execução.

### Reprocessamento

Procedimento no README, com quatro passos por serviço:

1. **Ver** o que morreu e por quê: uma consulta à tabela de mortas, sem o corpo da mensagem. Roda com o `psql` do contêiner do PostgreSQL, como administrador local.
2. **Corrigir a causa.** Reprocessar sem isso só devolve a mensagem às mortas, como um novo registro.
3. **Reprocessar:** `docker compose exec <serviço> dotnet <serviço>.dll storage replay -t <tipo do erro>`, com o tipo copiado do passo 1. A mensagem volta ao inbox em segundos, com o id e a fila de origem gravados.
4. **Conferir** com a consulta do passo 1. O comando diz que deu certo mesmo quando nenhuma mensagem combina com o tipo.

- Reprocessar é seguro porque os consumidores são idempotentes pelo pedido (ADR 3), e a saga ignora o que não se aplica mais.
- A origem gravada continua sendo conferida: uma resposta forjada volta para as mortas (S10).
- O README avisa que, sem `-t`, voltam todas, inclusive as inválidas; que `storage clear` e `storage rebuild` apagam mensagens; e que as mortas são apagadas depois de 30 dias.

### Traces

O trace já atravessa os três serviços: ver "Viabilidade". Esta etapa acrescenta a prova automática, para uma mudança no `ContractMessageMapper` não o quebrar em silêncio.

O gateway continua fora do trace, porque simula um sistema externo.

### Métricas

O Wolverine já publica falhas, mortas, inbox, outbox e agendadas. Faltam estas, num medidor `OrderSaga`:

| Métrica | Tipo | Serviço | Origem |
|---|---|---|---|
| `order_saga.orders` | Quantidade por status | Orders | Banco |
| `order_saga.orders.oldest_in_status` | Há quantos segundos o pedido aberto mais antigo está no status atual | Orders | Banco |
| `order_saga.order.duration` | Histograma, em segundos, do aceite ao fim, por status final | Orders | Registrada quando a saga termina |
| `order_saga.dead_letters` | Mortas guardadas agora | Os três | Banco |
| `order_saga.gateway.circuit_open` | 0 ou 1 | Payments | Polly |

- **Tempo no status.** `orders` ganha a coluna `status_changed_at`, preenchida na migration a partir da linha do tempo, e um índice em `(status, status_changed_at)`. A idade desde a criação não serve: um pedido cancelado por prazo já entra em `Cancelling` com 5 minutos.
- Todo status é publicado, com 0 quando não há pedido. Sem isso, o painel repetiria o último valor por alguns minutos.
- O histograma tem faixas próprias, de 0,1 a 600 segundos. Nas faixas padrão, quase todo pedido cairia na primeira, e os percentis seriam inventados.
- Se a consulta falhar, as métricas do banco somem até a próxima, em vez de repetir um número antigo. A falha vai para o log e não afeta o serviço.
- A duração é registrada antes de a transação confirmar. Se ela for desfeita e repetida, pode contar duas vezes. É aceitável para um gráfico, e o código diz isso.
- Nenhuma métrica leva id de pedido, o que criaria uma série por pedido.
- Com várias instâncias (etapa 5), todas publicam a mesma contagem do banco. O painel usa o máximo, e não a soma.
- O Compose exporta a cada 15 segundos, no lugar de 60.

### Painel

Um arquivo JSON em `deploy/grafana/`, montado somente para leitura e carregado pelo Grafana ao iniciar:

- pedidos por status e finalizados por minuto;
- duração da saga, mediana e percentil 95;
- cancelamento parado há mais tempo, com cor de aviso a partir de 1 minuto;
- tentativas: falhas de processamento por serviço e tipo de erro, e chamadas ao gateway por resultado, que incluem as repetições imediatas;
- mortas guardadas agora e novas por minuto, por serviço;
- circuito do gateway e tempo de resposta dele. O painel explica que, sem pedidos novos, o circuito continua aberto até a próxima chamada;
- mensagens agendadas e no outbox, por serviço.

### Viabilidade

Testado em 27/12/2026, com as imagens de produção da etapa 2 no Compose, sem mudar código:

- **Reprocessamento.** Um gatilho no banco fez dois `ReserveStock` morrerem. Sem o gatilho, `storage replay` rodou no contêiner do Inventory com o usuário `_app` e disco somente leitura, em menos de 2 segundos. O pedido conferido terminou `Confirmed`.
- **Trace.** Os dois pedidos apareceram no Tempo com um trace cada, do `POST /orders` ao `PaymentApproved`, com Orders, Inventory e Payments, inclusive passando pelas mortas e pelo reprocessamento.
- **Métricas.** As do Wolverine chegaram ao Prometheus, com serviço, tipo de mensagem e tipo de erro.
- **Dados sensíveis.** Os atributos dos spans trazem SQL com parâmetros no lugar dos valores, sem senha nem chave de idempotência.

Falta provar, na primeira tarefa: o `Polly.Core` com código pré-gerado, a regra própria de `ChargePayment` com variação aleatória e sem limite de tentativas, e o painel carregado do arquivo. Se algum não funcionar, o trabalho volta ao planejamento.

## Threat model

- **Dados:** fictícios, `Internal`. A telemetria recebe ids de pedido, SQL sem valores e mensagens de erro.
- **O que muda:** uma operação administrativa documentada (reprocessar), mais tentativas numa chamada que cobra, dados novos no Grafana, um arquivo montado nele e uma dependência direta.

| # | Invariante | Controle | Evidência |
|---|---|---|---|
| S5 | Senha e chave de idempotência não aparecem na telemetria | SQL com parâmetros; nenhum atributo ou métrica novo leva dado do cliente | Verificação no Compose: depois de confirmar que o trace e os logs do pedido chegaram, nem a chave dele nem as senhas de `deploy/.secrets` aparecem neles. O script não imprime as senhas |
| S6 | Nenhuma porta nova | Reprocessamento por comando no contêiner; painel por arquivo | `ExposureTests`, que já compara as portas do Compose |
| S7 | Um pedido tem no máximo uma cobrança | Mesma chave em toda tentativa, imediata, agendada ou reprocessada | Testes: gateway que cobra e responde erro até ser corrigido termina com um lançamento; `ChargePayment` que cobrou, morreu e foi reprocessada também |
| S9 | Resultado desconhecido nunca confirma nem recusa | Circuito aberto, timeout do Polly e esgotamento das tentativas imediatas viram `UnknownGatewayResultException` | Teste: com o circuito aberto, o pagamento fica `Pending` e o Orders não recebe resposta |
| S10 | Um serviço não responde no lugar de outro, nem por reprocessamento | A fila de origem é gravada com a mensagem e conferida de novo | Teste: `PaymentApproved` enviada pelo Inventory e reprocessada morre de novo, com `replay_count` 1, e o pedido não muda |

- **Quem pode consultar e reprocessar:** quem controla o Docker da máquina, que já tem acesso ao banco. A consulta roda como administrador do PostgreSQL, por dentro do contêiner dele. O reprocessamento usa a credencial `_app` do próprio serviço.
- **Dependência:** `Polly.Core` 8.6.5, licença BSD-3, já presente nos lock files. A auditoria de pacotes do CI a cobre.
- **Risco residual:**
  - Mensagens de erro vão para o trace e para o log, e um erro de leitura de JSON cita nomes de campo escritos por quem enviou.
  - Quem chama a API escolhe o id do trace pelo cabeçalho `traceparent`, e pode misturar pedidos ou desligar a amostragem do seu.
  - O Grafana segue sem login e alcançável pelos serviços do `backend`, que podem publicar métrica falsa.
  - Se o inbox já tiver uma mensagem com o id de uma morta, o Wolverine não consegue devolver nenhuma do lote e tenta de novo até a linha sair, minutos depois. O README diz como reconhecer.
  - O comando de reprocessar abre um segundo processo dentro do limite de memória do serviço, 384 MB. O serviço usa cerca de 110 MB parado; sob carga, não foi medido.
  - Uma cobrança só para de ser tentada com resultado ou cancelamento. Se o Orders nunca cancelar, ela tenta a cada 30 segundos.
  - Com o Grafana fora do ar, a telemetria do período se perde. Os pedidos não são afetados.

## Repository write scope

`src/`, `tests/`, `deploy/`, `docs/`, `.memory-bank/`, `README.md`, `SECURITY.md`, `docker-compose.yml`, `Directory.Packages.props`, `.github/workflows/ci.yml`

Ação externa: abrir e atualizar o PR desta tarefa.

## Ordered tasks and tests

1. **Provar os três pontos de "Viabilidade".**
2. **Fake gateway com lentidão e erro.** Testes: com `ErrorRate` 1, a cobrança responde 503 e o lançamento existe; com `Latency` curta, a resposta demora pelo menos isso; valor fora da faixa impede o início.
3. **Polly no Payments.** Testes com o `GatewayProxy`, conferindo os lançamentos no banco do gateway. Os do circuito usam um Payments só deles, para um circuito aberto não afetar outros testes:
   - uma falha de rede seguida de sucesso é resolvida sem reagendar a mensagem;
   - **abertura**, com pausa de 5 minutos, para não haver corrida com o relógio: as mensagens seguintes não chegam ao gateway, e os pagamentos ficam `Pending`, sem resposta (S9);
   - **volta**, com pausa de 1 segundo: o gateway cobra e responde erro, é corrigido, e cada pedido termina com uma cobrança (A16, S7);
   - depois da sexta tentativa, uma falha temporária do banco reagenda a cobrança, e não a mata;
   - uma cobrança em nova tentativa para quando chega o cancelamento, com soma zero.
   - `PaymentTests.Unknown_result_decides_nothing_until_the_gateway_answers` já envia 16 falhas juntas. Ele passa a contar as repetições imediatas e usa um mínimo de chamadas alto, para o circuito não abrir.
4. **Reprocessamento.** Testes, chamando o comando do próprio serviço:
   - `ReserveStock` morta volta, e o pedido chega a `AwaitingPayment` com uma só baixa de estoque (A9);
   - um gatilho faz falhar a gravação do resultado depois da cobrança, e `ChargePayment` morre em segundos; reprocessada, não cobra de novo (S7);
   - resposta forjada volta para as mortas, com `replay_count` 1, o que prova que foi reprocessada (S10).
5. **Falha temporária do banco**, que a etapa 1 deixou sem teste: um gatilho com um erro temporário do PostgreSQL faz a mensagem ser agendada, e ela conclui depois.
6. **Métricas.** Testes: contagem por status, zeros e tempo no status batem com o banco; um pedido cancelado por prazo entra em `Cancelling` com tempo perto de zero; a duração é registrada uma vez por pedido encerrado.
7. **Painel e trace no Compose.** Um script em `tests/compose/`, em Python sem dependências, usado também pelo CI. Ele envia pedidos em dois momentos, porque o Prometheus só calcula taxa entre duas leituras, faz uma mensagem morrer e depois a reprocessa. Confere pela API do Grafana:
   - um trace com id conhecido passa pelos três serviços, sem trecho solto (A10);
   - toda consulta do painel é aceita, e as de pedidos, duração, tentativas e mortas devolvem números; os de pedidos e mortas batem com o banco (A11);
   - a mensagem reprocessada conclui, e nenhum serviço reinicia (A9 em modo de produção);
   - S5, como na tabela acima.
8. **Documentos.** README (procedimento, painel com imagem, opções do gateway), `SECURITY.md`, ADR 6 (tentativas em camadas e circuit breaker) e Memory Bank. O README só recebe números medidos.

## Dependency / supply-chain changes

`Polly.Core` 8.6.5 passa de transitiva a direta no Payments. Nenhuma versão muda.

## Artifact review

Revisão independente em 27/12/2026: `CHANGES_REQUESTED`, com 4 achados altos, 8 médios e 5 baixos, além de 4 suspeitas. Todos foram tratados neste plano pelo autor. Na segunda rodada, o revisor confirmou os altos e médios e apontou mais 2 médios e 3 baixos, aplicados como ele sugeriu, sem terceira rodada. Os que mudaram o desenho:

- a conta das tentativas passava do prazo do pedido, e uma cobrança podia morrer com o gateway já de volta. Agora ela é tentada até o cancelamento;
- a idade do pedido no painel deixaria todo cancelamento por prazo em alerta. Agora é o tempo no status;
- o contador único do Wolverine mataria uma cobrança antiga na primeira falha do banco, e o limite de tempo por mensagem enganaria o circuito;
- dois testes passariam sem provar nada, e outros dois dependeriam da velocidade da máquina.
