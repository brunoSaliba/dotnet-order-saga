# Plan: etapa 2 — pagamento e compensação

Complementa os planos aprovados em `PROJ-001` e `FEAT-001`. O que está lá e não é citado aqui continua valendo.

## Goal and acceptance criteria

Cobrar o pedido, confirmar a venda e desfazer tudo quando ela não acontece. Depois desta etapa, todo pedido termina em `Confirmed` ou `Cancelled`.

- A3 (restante): `ReleaseStock`, `ChargePayment` e `CancelPayment` repetidos, mesmo com outro id de mensagem, não devolvem, cobram nem estornam de novo.
- A5: sem saldo, com pagamento recusado ou com prazo vencido, o pedido termina `Cancelled`, com o estoque devolvido e nenhum valor retido.
- A6: se o Payments cair depois de cobrar e antes de gravar o resultado, a nova tentativa não gera segunda cobrança, e o pedido termina `Confirmed`.
- A7: cobrança e cancelamento em qualquer ordem, inclusive ao mesmo tempo, terminam sem valor retido.
- A14 (parte): o Fake gateway aprova ou recusa por configuração. Repetir uma chave já processada devolve o resultado gravado, mesmo depois de trocar o modo.
- A1 (muda): com o broker fora do ar por mais tempo que o prazo, o pedido aceito termina `Cancelled`, em vez de seguir para o pagamento. Nada se perde nem é cobrado.
- A15 (novo): a compensação não desiste. Se `ReleaseStock` ou `CancelPayment` se perder ou morrer, a saga reenvia até receber a confirmação.

**Fora do escopo, na etapa 3:** Polly completo (circuit breaker e jitter), lentidão e erro simulados no gateway, reprocessamento de mensagens mortas, métricas, traces e painel.

**Autoria.** O autor do projeto decidiu em 27/12/2026: o agente escreve o restante da saga e o consumo idempotente do Payments, e o autor revisa no PR.

## Decisions for the Plan Gate

Aprovar o plano aprova a mudança no A1 e estas três escolhas:

| Decisão | Escolha | Motivo e custo |
|---|---|---|
| Prazo do pedido | 5 minutos, em `Orders:Deadline` | O Wolverine leva mais de 1 minuto para retomar as mensagens de um processo que caiu. Um prazo curto cancelaria pedidos que ainda se recuperariam. Custo: uma queda do broker maior que isso cancela os pedidos em andamento |
| Quem pode responder ao Orders | Uma fila por remetente, no lugar de `orders.events` | Hoje o Inventory poderia forjar `PaymentApproved` e confirmar um pedido sem pagamento. Custo: uma fila a mais e uma conferência na entrada do Orders |
| Dados da etapa 1 | Recriar o ambiente: `docker compose down -v`, apagar `deploy/.secrets` e rodar o Setup de novo | Pedidos antigos em `AwaitingPayment` não têm cobrança nem prazo. As permissões das filas novas ficam em `deploy/.secrets`, que o Setup nunca altera se já existir. Os dados são fictícios, e o README avisa |

## Architecture

### Saga

Os estados novos do pedido são `Cancelling`, `Confirmed` e o uso completo de `Cancelled`.

| Estado | Mensagem | Resultado |
|---|---|---|
| `Pending` | `StockReserved` | `AwaitingPayment`; envia `ChargePayment` com o total do pedido |
| `Pending` | `StockRejected` | `Cancelled` |
| `AwaitingPayment` | `PaymentApproved` | `Confirmed` |
| `AwaitingPayment` | `PaymentDeclined` | `Cancelling`; envia `ReleaseStock` |
| `Pending`, `AwaitingPayment` | `OrderDeadline` | `Cancelling`; envia `ReleaseStock` e `CancelPayment` |
| `Cancelling` | `StockReleased`, `PaymentCancelled` | Marca a confirmação; `Cancelled` quando não faltar nenhuma |
| `Cancelling` | `CancellationReminder` | Reenvia só os comandos sem confirmação e agenda o próximo |
| Qualquer outra combinação, ou saga encerrada | | Ignora e registra no log |

- Entrar em `Cancelling` sempre agenda o primeiro lembrete.
- A saga guarda quais confirmações faltam e o número do último reenvio. Um lembrete com outro número é ignorado, o que impede duas sequências ao mesmo tempo.
- `Confirmed` e `Cancelled` encerram a saga. Um prazo que vence depois encontra a saga encerrada e não faz nada.
- **Prazo.** É gravado na mesma transação do pedido, como mensagem local agendada. `Orders:Deadline` fora de 1 segundo a 1 dia impede o serviço de iniciar.
- **Reenvio.** Depois de 30 segundos, 1 minuto, 2 minutos e, daí em diante, a cada 5 minutos.
- **Prazo e lembrete não desistem.** Eles usam uma regra própria. Mensagem inválida, de origem errada ou de pedido inexistente vai para as mortas. Todo outro erro, inclusive conflito de versão, é reagendado sem limite, porque nada recriaria a sequência.
- As filas locais do Orders passam a ser duráveis, para uma queda durante o processamento não perder o prazo.

### Estoque

`ReleaseStock` cria a linha do pedido já como `Released`, com `ON CONFLICT DO NOTHING`. Se ela já existia, trava a linha e depois os produtos, na mesma ordem da reserva, o que evita deadlock.

| Reserva atual | `ReleaseStock` | `ReserveStock` |
|---|---|---|
| Não existe | Grava `Released` | Reserva ou recusa, como hoje |
| `Reserved` | Devolve os itens e grava `Released` | Repete `StockReserved` |
| `Rejected` | Não muda nada | Repete `StockRejected` |
| `Released` | Não muda nada | Responde `StockRejected`, sem reservar |

A resposta a `ReleaseStock` é sempre `StockReleased`.

### Pagamento

O Payments guarda uma linha por pedido, com valor e status. O gateway é chamado sem transação aberta:

| Passo | Cobrança | Cancelamento |
|---|---|---|
| 1. Primeira transação | Grava `Pending` | Grava `Cancelling` |
| 2. Gateway, com o id do pedido como chave | Cobra | Anula |
| 3. Segunda transação | Grava o resultado e a resposta ao Orders, só se a linha ainda estiver `Pending` | Só com a resposta `voided`, grava `Cancelled` e a resposta ao Orders |

No passo 1, a linha é criada com `INSERT ... ON CONFLICT DO NOTHING` e depois travada, para que duas mensagens do mesmo pedido não decidam ao mesmo tempo. O que fazer depende dela:

| Linha atual | `ChargePayment` | `CancelPayment` |
|---|---|---|
| Não existe | Cria `Pending` e cobra | Cria `Cancelling`, sem valor, e anula no gateway |
| `Pending` | Cobra de novo com a mesma chave | Passa a `Cancelling` e anula |
| `Approved`, `Declined` | Repete a resposta gravada | Passa a `Cancelling` e anula |
| `Cancelling` | Ignora | Anula de novo |
| `Cancelled` | Ignora | Repete `PaymentCancelled` |

- Se a linha não estiver mais em `Pending` no passo 3 da cobrança, o resultado é descartado sem resposta. Quem mudou a linha responde, e uma anulação estorna o valor.
- O status é conferido antes do valor. Uma cobrança que chega depois do cancelamento é ignorada, porque a linha criada por ele não tem valor.
- `ChargePayment` com valor diferente do gravado é inválido e vai para as mortas.
- **Resultado desconhecido não é decisão.** Timeout de 5 segundos, falha de rede, status inesperado ou corpo não reconhecido mantêm o status atual, na cobrança e no cancelamento, e geram nova tentativa, em 5, 15, 30, 60 e 120 segundos. `voided` para uma linha ainda `Pending` também é inesperado. Esgotadas as tentativas, a mensagem morre: o prazo do pedido resolve a cobrança, e o lembrete resolve o cancelamento.

### Fake gateway

- `POST /charges` com `key` e `amount`: responde `approved`, `declined` ou `voided`. Mesma chave com outro valor recebe 409.
- `POST /charges/{key}/void`: estorna se houve cobrança, bloqueia a chave para sempre e responde `voided`. Funciona também para uma chave nunca usada.
- Uma operação por chave de cada vez. Cobrança e anulação começam do mesmo jeito: criam a linha única da chave com `INSERT ... ON CONFLICT DO NOTHING` e a travam com `SELECT ... FOR UPDATE`. Assim, a primeira cobrança e a primeira anulação simultâneas também esperam uma pela outra.
- Uma cobrança numa chave anulada recebe `voided`, seja qual for o valor.
- Guarda cada cobrança e cada estorno como lançamento. O valor retido de um pedido é a soma dos lançamentos. O teste de caos (A12) vai usar essa soma.
- `Gateway:Mode` aceita `Approve` (padrão) ou `Decline`. Outro valor impede o serviço de iniciar. No Compose, a variável é `GATEWAY_MODE`.

### Filas

| Antes | Depois |
|---|---|
| Inventory e Payments publicam em `orders.events` | O Inventory publica em `orders.stock-events`, e o Payments, em `orders.payment-events` |

O Orders confere a origem antes de processar: cada tipo de resposta só é aceito pela fila do seu remetente, e prazo e lembrete, só pela fila local. O que chega por outro caminho vai para as mortas.

- A origem é a fila em que a mensagem foi recebida (`Envelope.Destination`), que o Wolverine grava com ela e mantém nas novas tentativas e no reprocessamento. O campo `Source` não serve, porque vem de um cabeçalho escrito por quem envia.
- A fila é confiável porque o RabbitMQ só deixa cada serviço publicar na própria exchange.
- **Mensagem dentro de mensagem.** O Wolverine tem um tipo interno, `scheduled-envelope`, que reenvia o conteúdo para o destino escrito nele. Por ele, um serviço poderia fazer o Orders enviar comandos em seu nome. Nenhum serviço usa esse tipo pelo broker, então os três o recusam em toda fila do RabbitMQ, antes de abrir o conteúdo.

### Contratos novos

`ReleaseStock`, `StockReleased`, `ChargePayment` (com `Amount`), `PaymentApproved`, `PaymentDeclined`, `CancelPayment` e `PaymentCancelled`, todos com `OrderId`. `OrderDeadline` e `CancellationReminder` ficam no Orders, porque não saem dele.

### Viabilidade

Em 27/12/2026 testei fora do repositório, com o Wolverine 7.4.3 e PostgreSQL:

- a mensagem agendada sobrevive à morte do processo e é entregue por outro;
- a saga agenda os próprios lembretes, e o que chega depois do fim cai em `NotFound`;
- um handler com `[NonTransactional]` roda sem transação aberta, repete depois de um erro HTTP e grava resultado e mensagem juntos.

Falta provar, e é a primeira tarefa: o mesmo com código pré-gerado, como em produção; o reagendamento sem limite; a conferência da fila de origem; e a recusa do `scheduled-envelope`. Se algum não funcionar, o trabalho volta ao planejamento.

## Threat model

- **Dados:** fictícios, `Internal`. Não há cartão nem dado de pagador: a cobrança leva só o id do pedido e o valor.
- **Entradas de terceiros:** mensagens nas filas, chamadas ao gateway e respostas dele. A API de pedidos não muda.

| # | Invariante | Controle | Evidência |
|---|---|---|---|
| S3 | Mensagem inválida não altera estado nem trava a fila | Validação de id e valor em cada consumidor novo, mensagens mortas | Teste: cobrança com valor zero ou negativo, e cancelamento e devolução sem id, vão para as mortas |
| S7 | Um pedido tem no máximo uma cobrança, com o valor calculado pelo Orders | Id do pedido como chave, valor gravado e conferido no Payments e no gateway, índice único por chave e tipo de lançamento | Testes: A3 e A6; mesma chave com outro valor é recusada nos dois |
| S8 | Um pedido `Cancelled` não retém valor | Anulação permanente no gateway, uma operação por chave de cada vez; `Cancelled` só depois das confirmações pedidas | Testes: A5 e A7, somando os lançamentos |
| S9 | Um resultado desconhecido nunca confirma nem recusa um pagamento | Só 200 com resultado conhecido decide, na cobrança e na anulação | Testes: gateway fora do ar e resposta não reconhecida mantêm `Pending` ou `Cancelling`, sem resposta ao Orders |
| S10 | Um serviço não responde no lugar de outro | Uma fila por remetente, conferência da origem no Orders e recusa de `scheduled-envelope` | Testes, com o pedido em `AwaitingPayment`: `PaymentApproved` e `OrderDeadline` enviados pelo Inventory, `StockReleased` enviado pelo Payments e um `scheduled-envelope` vão para as mortas, e nada muda |

- **S4 e S6.** O teste de isolamento passa a cobrir as filas novas. O gateway continua sem porta no host e acessível só pelo Payments.
- **Chamada HTTP.** Endereço só por configuração, chave no formato de id, sem seguir redirecionamento. Mensagem nenhuma define o endereço.
- **Log.** Id do pedido e status. Nunca o corpo das mensagens.
- **Risco residual:**
  - Um Payments comprometido pode dizer que cobrou sem ter cobrado, e um Orders comprometido pode cobrar o que quiser: são os donos dessas decisões.
  - O gateway não autentica quem chama; a proteção é a rede. Um gateway real exigiria credencial.
  - Mensagens mortas de cancelamento se acumulam enquanto o gateway estiver fora do ar, até uma a cada 5 minutos por pedido.
  - O painel que avisa de cancelamentos demorados só chega na etapa 3.

## Repository write scope

`src/`, `tests/`, `deploy/`, `docs/`, `.memory-bank/`, `README.md`, `SECURITY.md`, `Dockerfile`, `docker-compose.yml`, `.github/workflows/ci.yml`

Ação externa: abrir e atualizar o PR desta tarefa.

## Ordered tasks and tests

Cada teste do pagamento confere os lançamentos no banco do gateway, e não só o status do pedido.

1. **Provar os quatro pontos de "Viabilidade"** e trocar as filas. Testes: S10 e isolamento das filas novas.
2. **Contratos e saga.** Testes unitários: um por linha nova da tabela de estados, mais evento fora de hora. Integração: `StockReleased` e `PaymentCancelled` ao mesmo tempo terminam em `Cancelled`, o que cobre o conflito de versão que a etapa 1 deixou sem teste.
3. **Devolução de estoque.** Testes: A3 (8 cópias simultâneas) e devolução antes da reserva.
4. **Fake gateway.** Testes: A14, reiniciando em modo `Decline`, e mesma chave com outro valor.
5. **Payments.** Testes: A3, A7, S3, S7 e S9. Um proxy no processo de teste fica entre o Payments e o gateway, repassa a chamada e pode segurar ou trocar a resposta.
   - A7 ao mesmo tempo: a resposta da cobrança fica presa enquanto o cancelamento termina. O teste confere lançamentos com soma zero, linha `Cancelled` e nenhum `PaymentApproved`.
   - Primeira cobrança e primeira anulação simultâneas direto no gateway, em várias chaves: soma zero em todas.
6. **A6.** O proxy segura a resposta da cobrança, e o teste mata o Payments antes do timeout de 5 segundos e inicia outro. Confere duas chamadas com a mesma chave, um só lançamento e o pedido `Confirmed`.
7. **Prazo e compensação.** Testes do A5: recusado, prazo vencido com o Inventory parado e prazo vencido com o Payments parado. Teste do A15: um gatilho no banco faz `ReleaseStock` morrer e só sai depois do primeiro lembrete; o pedido termina `Cancelled` pelo segundo. O reenvio de `CancelPayment` é coberto pelo teste unitário.
8. **Modo de produção e documentos.** O CI espera `Confirmed` e, com o gateway em `Decline`, `Cancelled`. README, `SECURITY.md`, ADR 3 (status), ADR 5 (cobrança em duas transações e resultado desconhecido) e Memory Bank.

Os testes da etapa 1 que esperam `AwaitingPayment` rodam sem o Payments, então o status continua parado ali. O que insere pedidos por SQL é ajustado às colunas novas.

## Dependency / supply-chain changes

Nenhuma. O `HttpClient` vem com o .NET.

## Artifact review

Revisão independente em 27/12/2026: `CHANGES_REQUESTED`, com 3 achados altos, 5 médios e 5 baixos. Todos foram tratados neste plano pelo autor. As correções não passaram por uma segunda revisão independente.
