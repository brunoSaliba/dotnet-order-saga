# Plan: etapa 1 — pedido e reserva de estoque

Complementa o plano aprovado em `.tasks/PROJ-001-init/plan.md`. O que está lá e não é citado aqui continua valendo.

## Goal and acceptance criteria

Criar um pedido pela API, reservar o estoque pelo RabbitMQ e consultar o resultado. O pagamento entra na etapa 2: até lá, um pedido com estoque termina em `AwaitingPayment`.

- A1: pedido aceito com o RabbitMQ fora do ar segue o fluxo quando ele volta, mesmo que o Orders reinicie nesse intervalo. **Mudou, ver abaixo.**
- A2: repetir `POST /orders` com a mesma chave e o mesmo conteúdo devolve o mesmo pedido, inclusive em chamadas simultâneas. Conteúdo diferente recebe 422; sem a chave, 400.
- A3 (reserva): `ReserveStock` repetido, mesmo com outro id de mensagem, não reserva de novo e recebe a mesma resposta.
- A4: pedidos simultâneos pelo último item não deixam o estoque negativo, e só um deles reserva.
- A5 (parte): sem saldo, o pedido termina `Cancelled`, sem reserva parcial.
- A8: `GET /orders/{id}` mostra status, itens, total e linha do tempo.
- A9 (parte): mensagem que esgota as tentativas fica guardada como morta no banco do serviço.

### Mudança no critério A1

Esta seção substitui o A1 de `PROJ-001`. O plano geral pedia que o Orders aceitasse pedidos mesmo **iniciado** com o broker fora do ar. O Wolverine 7.4 não permite: sem broker, ele não termina de iniciar. Em 26/12/2026 testei a opção `ContinueOnFailures`, sozinha e com os consumidores desligados. Nos dois casos o processo encerra, porque não consegue abrir a fila que lê nem o canal por onde envia.

| Opção | Resultado | Custo |
|---|---|---|
| **1. Ajustar o critério (recomendada)** | Iniciado sem broker, o Orders não atende, nem para consulta. Ele espera até 2 minutos e encerra, e o Docker o reinicia até o broker voltar. Nenhum pedido se perde: os aceitos antes estão no banco, e nenhum novo é aceito nesse intervalo | A API fica fora do ar se reiniciar durante uma queda do broker |
| 2. Separar API e processamento | A API grava o pedido e outro processo conversa com o broker | Mais um contêiner e uma tabela de saída própria, que repete o que o Wolverine já faz |
| 3. Trocar o Wolverine | Cliente RabbitMQ puro | Outbox, inbox e tentativas escritos à mão |

Aprovar este plano aprova a opção 1. A limitação continua no README, e os testes de caos (A12 e A13) precisam contar com essa espera.

### Falhas do gateway (complemento ao plano geral)

O `PROJ-001` não dizia quais falhas o gateway simula. Esta seção acrescenta o critério A14, que não é entregue nesta tarefa:

- A14: o Fake gateway simula, por configuração e sem mudar código, aprovação, recusa, lentidão e erro. Repetir uma chave já processada devolve o resultado gravado, qualquer que seja o modo ativo.

| Etapa | O que entrega do A14 |
|---|---|
| 2. Pagamento e compensação | Aprovação, recusa e chave de idempotência |
| 3. Falhas e observabilidade | Lentidão e erro, usados para testar timeout, retry com jitter e circuit breaker |

O plano de cada etapa define os nomes das configurações e os testes.

### Autoria da saga

O início da saga entra nesta etapa, antes da pergunta que o `PROJ-001` prevê para a etapa 2. O autor do projeto decidiu em 26/12/2026: o agente escreve as transições desta etapa (`StockReserved` e `StockRejected`), e o autor revisa no PR.

A pergunta continua valendo antes da etapa 2, para o restante da saga (prazo, compensação e estorno) e para o consumo idempotente do Payments.

**Fora do escopo.** Pagamento, Fake gateway, prazo do pedido, devolução de estoque, reprocessamento de mensagens mortas, métricas e painel.

## Architecture

### API

- `POST /orders` com o cabeçalho `Idempotency-Key` (1 a 64 letras, números, `-` ou `_`) e o corpo `{ "items": [{ "sku": "...", "quantity": 1 }] }`. Responde 202 com `Location`, id, status e total.
- Limites: 1 a 20 itens, quantidade de 1 a 100, SKU sem repetição, corpo de até 16 KB (acima disso, 413), campo desconhecido recusado. SKU fora do catálogo recebe 400. Erros em `ProblemDetails`, sem detalhes internos.
- `GET /orders/{id}`: 200 ou 404.

### Dados

- **Orders:** `products` (SKU, nome, preço), `orders`, `order_items` (com o preço do momento da compra), `order_timeline`, `order_sagas` (com `version`), `idempotency_keys` (chave única, hash, id do pedido).
- **Inventory:** `stock_items` (SKU, disponível, restrição `>= 0`), `reservations` (uma por `OrderId`, com o resultado), `reservation_items`.
- Produtos e estoque fictícios de papelaria entram pela migration. Os SKUs ficam no README.

### Regras

- **Criação.** Pedido, linha do tempo, chave, saga e `ReserveStock` são gravados numa transação. O endpoint usa `IDbContextOutbox<OrdersDbContext>`, que só envia depois do commit. Quando duas chamadas usam a mesma chave ao mesmo tempo, a restrição única deixa passar uma. A outra reconhece a violação pelo nome da restrição, desfaz tudo sem enviar nada, lê o pedido vencedor com um contexto novo e compara o hash.
- **Hash.** Calculado dos itens já validados e ordenados por SKU. Espaços e ordem no JSON não mudam o resultado.
- **Reserva.** O Inventory insere a linha do `OrderId` com `ON CONFLICT DO NOTHING`. Se nada foi inserido, lê o resultado gravado e o reenvia, sem olhar o novo conteúdo. Se inseriu, trava os SKUs com um único `SELECT ... ORDER BY sku FOR UPDATE`, confere todos e só então baixa. SKU inexistente conta como sem saldo.
- **Saga.** `Pending` + `StockReserved` → `AwaitingPayment`. `Pending` + `StockRejected` → `Cancelled`. Outra combinação, ou resposta para uma saga que já terminou (`NotFound`), é ignorada e registrada no log. `Cancelled` encerra a saga, e o Wolverine a apaga; o pedido e a linha do tempo ficam. A `Version` da saga é token de concorrência. Pedido, linha do tempo e saga mudam na mesma transação.
- **Envio.** Cada serviço publica só na própria exchange, com a fila de destino como chave de roteamento, por regras explícitas para cada mensagem.
- **Falhas.** Conflito de versão: novas tentativas imediatas e curtas. Erro temporário de banco: tentativas agendadas por alguns minutos. Esgotadas, a mensagem vai para as mortas, guardadas por um prazo definido em configuração. JSON malformado, tipo desconhecido e conteúdo inválido vão direto para as mortas; para o tipo desconhecido, isso exige trocar o padrão do Wolverine, que é descartar.
- **Reinício.** Se o Orders cair de repente, outra instância assume as mensagens dele depois de pouco mais de um minuto, o tempo que o Wolverine leva para dar o processo antigo como morto.
- `ReserveStock`, `StockReserved` e `StockRejected` ficam em `Contracts` e só ganham campos opcionais daqui em diante.

## Threat model

- **Dados:** fictícios, `Internal`.
- **Entradas de terceiros:** corpo, cabeçalho `Idempotency-Key`, id na URL e mensagens nas filas.

| # | Invariante | Controle | Evidência |
|---|---|---|---|
| S1 | A chave nunca devolve o resultado de outro conteúdo | Hash gravado com a chave, restrição única, tamanho e caracteres limitados | Teste: mesma chave com outro conteúdo recebe 422 e não cria pedido |
| S2 | O cliente não define preço, total nem status | Preço lido do catálogo, campo desconhecido recusado, limites | Teste: corpo com `price` recebe 400; total bate com o catálogo |
| S3 | Mensagem inválida não altera estado nem trava a fila | Validação no consumidor, mensagens mortas | Teste: JSON malformado, tipo desconhecido e quantidade negativa vão para as mortas, e a seguinte é processada |

- S4 a S6 continuam cobertos pelos testes da base.
- **Log:** só id do pedido, SKU e status. Nunca a chave de idempotência nem o corpo.
- **Risco residual:** sem login, a chave de idempotência vale para todos os clientes, e quem acessa a máquina local vê qualquer pedido cujo id conheça. Sem limite de requisições. Se uma mensagem morrer nesta etapa, o pedido fica parado até o prazo (etapa 2) ou o reprocessamento (etapa 3). Aceitável só para uso local.

## Repository write scope

`src/`, `tests/`, `deploy/`, `docs/`, `.memory-bank/`, `.config/`, `README.md`, `SECURITY.md`, `CHANGELOG.md`, `Directory.Packages.props`, `OrderSaga.slnx`, `Dockerfile`, `docker-compose.yml`, `.github/workflows/ci.yml`

Ação externa: abrir e atualizar o PR desta tarefa.

## Ordered tasks and tests

1. Contratos, modelos e migrations com os dados iniciais. Evidência: o comando `prepare` nos testes de integração.
2. Saga como código puro, conforme "Autoria da saga". Testes unitários: um por linha da tabela de estados desta etapa um para evento fora de hora e um para resposta a saga já encerrada.
3. `POST /orders` e `GET /orders/{id}`. Testes: A2 (repetida e simultânea, com um só pedido, uma saga e uma mensagem), A8, S1, S2.
4. Reserva no Inventory. Testes: A3 (em sequência e simultâneo), A4, A5 (parte).
5. Tentativas e mensagens mortas. Testes: S3 e A9.
6. Fluxo completo. Teste do A1: broker fora do ar, pedido aceito, Orders derrubado à força, broker de volta, Orders reiniciado, pedido chega a `AwaitingPayment` em até 3 minutos.
7. O CI cria um pedido no ambiente em modo de produção e espera `AwaitingPayment`. README, `SECURITY.md`, ADR sobre a mudança do A1 e Memory Bank.

A integração usa PostgreSQL e RabbitMQ reais. Um teste por critério e um negativo por invariante.

## Dependency / supply-chain changes

- Ferramenta local `dotnet-ef` em `.config/dotnet-tools.json`, na versão do EF Core já usada, só para gerar migrations.
- Nenhum pacote novo em execução. O projeto `UnitTests` usa o xUnit que já está na solução.

## Artifact review

Revisão independente em 26/12/2026: `CHANGES_REQUESTED`, com 2 achados altos, 5 médios e 4 baixos. Todos foram tratados neste plano pelo autor. As correções não passaram por uma segunda revisão independente. As seções "Falhas do gateway" e "Autoria da saga" entraram depois dessa revisão, a pedido do autor do projeto.
