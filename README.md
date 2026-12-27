# dotnet-order-saga

Pedidos de uma loja online fictícia, em três serviços .NET que conversam por RabbitMQ. O objetivo é que nenhum pedido aceito se perca e nenhum pedido seja cobrado duas vezes, mesmo quando um serviço ou o broker cai.

> **Em construção.** O fluxo do pedido, o painel e o reprocessamento de mensagens estão prontos. Faltam o teste de caos e o Kubernetes local. O andamento está em [Etapas](#etapas).

**Stack:** .NET 10, ASP.NET Core, EF Core, PostgreSQL, RabbitMQ, Wolverine, Polly, OpenTelemetry, Grafana, Testcontainers, Docker Compose e GitHub Actions.

## Arquitetura

```mermaid
flowchart LR
  C[Cliente] -->|HTTP| O[Orders: API e saga]
  O <-->|RabbitMQ| I[Inventory]
  O <-->|RabbitMQ| P[Payments]
  P -->|HTTP| G[Fake gateway]
  O --- DO[(orders)]
  I --- DI[(inventory)]
  P --- DP[(payments)]
  G --- DG[(gateway)]
```

| Serviço | Responsabilidade |
|---|---|
| Orders | Recebe o pedido, coordena as etapas e mostra o status |
| Inventory | Reserva e devolve itens |
| Payments | Cobra e estorna no gateway |
| Fake gateway | Simula um meio de pagamento, que aprova, recusa, demora ou falha conforme a configuração |

O caminho de um pedido:

```mermaid
stateDiagram-v2
  [*] --> Pending
  Pending --> AwaitingPayment: estoque reservado
  Pending --> Cancelled: sem estoque
  Pending --> Cancelling: prazo vencido
  AwaitingPayment --> Confirmed: pagamento aprovado
  AwaitingPayment --> Cancelling: pagamento recusado ou prazo vencido
  Cancelling --> Cancelled: devoluções confirmadas
  Confirmed --> [*]
  Cancelled --> [*]
```

Em `Cancelling`, o Orders pede a devolução do estoque e, se preciso, do pagamento, e repete o pedido até receber as confirmações. O prazo é de 5 minutos e pode ser mudado em `Orders:Deadline`.

## Como rodar

Você precisa do Docker e do SDK do .NET 10.

```bash
dotnet run --project deploy/Setup   # gera as senhas locais, uma única vez
docker compose up --build
```

- API de pedidos: <http://localhost:8080/health/ready>
- Grafana: <http://localhost:3000>

Para criar um pedido e consultar o resultado (em Bash; no Windows, use o Git Bash):

```bash
curl -i http://localhost:8080/orders \
  -H 'Idempotency-Key: meu-pedido-1' -H 'Content-Type: application/json' \
  -d '{"items":[{"sku":"CADERNO-96","quantity":2},{"sku":"LAPIS-HB","quantity":10}]}'

curl http://localhost:8080/orders/ID_DO_PEDIDO
```

A resposta é 202 com o id do pedido. Repetir a chamada com a mesma chave devolve o mesmo pedido, e mudar o conteúdo sem mudar a chave devolve 422. A consulta mostra o status e a linha do tempo.

| SKU | Produto | Preço | Estoque inicial |
|---|---|---|---|
| `CADERNO-96` | Caderno pautado, 96 folhas | 18,90 | 500 |
| `CANETA-AZUL` | Caneta esferográfica azul | 2,50 | 2000 |
| `LAPIS-HB` | Lápis preto HB | 1,75 | 2000 |
| `MARCA-TEXTO` | Marca-texto amarelo | 6,40 | 300 |
| `REGUA-30CM` | Régua de 30 cm | 4,30 | 5 |

Peça 6 réguas para ver um pedido cancelado por falta de estoque. Para ver um pagamento recusado e o estoque devolvido, troque o modo do gateway e faça outro pedido (volte com `GATEWAY_MODE=Approve`):

```bash
GATEWAY_MODE=Decline docker compose up -d fake-gateway
```

O gateway também simula lentidão e erro. No erro, ele cobra e responde 503, o pior caso para quem chama. Este exemplo demora 2 segundos e falha em metade das chamadas (para voltar ao normal, rode sem as variáveis):

```bash
GATEWAY_LATENCY=00:00:02 GATEWAY_ERROR_RATE=0.5 docker compose up -d fake-gateway
```

Se uma porta estiver em uso, defina `ORDERS_PORT` ou `GRAFANA_PORT`. Para apagar tudo, inclusive os dados, use `docker compose down -v`.

**Se você rodou uma versão anterior ao pagamento,** as filas e as permissões mudaram. Recrie o ambiente: `docker compose down -v`, apague a pasta `deploy/.secrets` e rode o Setup de novo.

**Se você rodou a versão anterior,** basta subir de novo com `docker compose up --build`: o banco é atualizado sozinho. Entre a atualização do banco e a troca do serviço, criar pedido falha por alguns segundos; repita com a mesma chave.

## Painel e trace

O painel fica em <http://localhost:3000/d/order-saga>. Ele mostra os pedidos por status, a duração, as tentativas, as mensagens mortas e o estado do gateway.

![Painel no Grafana com pedidos, duração, falhas, mensagens mortas e gateway](docs/images/painel.png)

A subida no meio da imagem é um teste em que o gateway respondeu só erro por 45 segundos, com pedidos chegando: os 59 pedidos do teste foram confirmados, com uma cobrança cada. O cancelado e as falhas do Inventory são de verificações feitas antes, no mesmo ambiente.

Cada pedido tem um único trace, do `POST /orders` até a última mensagem, passando pelos três serviços. Para vê-lo, abra **Explore** no Grafana, escolha **Tempo** e procure por `POST /orders`.

## Reprocessar mensagens mortas

Uma mensagem que esgota as tentativas, ou que é inválida, fica guardada por 30 dias no banco do serviço que a recebeu. O exemplo é do Inventory; para os outros serviços, troque `inventory` e `Inventory`.

1. Veja o que morreu e por quê:

   ```bash
   docker compose exec postgres psql -U postgres -d inventory -c \
     "SELECT id, message_type, exception_type, exception_message, sent_at, replay_count FROM wolverine.wolverine_dead_letters ORDER BY sent_at"
   ```

2. Corrija a causa. Sem isso, a mensagem só volta para as mortas.
3. Reprocesse as que falharam pelo mesmo motivo, com o `exception_type` da consulta:

   ```bash
   docker compose exec inventory dotnet OrderSaga.Inventory.dll storage replay -t Microsoft.EntityFrameworkCore.DbUpdateException
   ```

4. Repita a consulta. O comando diz que deu certo mesmo quando nenhuma mensagem combina com o tipo. Se uma continuar na lista por alguns minutos, procure `duplicate key` no log do serviço: outra mensagem com o mesmo id ainda está sendo guardada, e a morta volta quando ela sair. Enquanto isso, o serviço também não recupera mensagens paradas depois de uma queda. Se demorar, desista de reprocessar aquela mensagem, com o `id` da consulta:

   ```bash
   docker compose exec postgres psql -U postgres -d inventory -c \
     "UPDATE wolverine.wolverine_dead_letters SET replayable = false WHERE id = 'ID_DA_MENSAGEM'"
   ```

Repetir uma mensagem não cobra nem reserva duas vezes. Mas o prazo do pedido continua valendo: depois dos 5 minutos, ele já foi cancelado, e a mensagem reprocessada é ignorada.

- Sem `-t`, voltam todas, inclusive as inválidas.
- **`storage clear` e `storage rebuild` apagam mensagens.** Não fazem parte deste procedimento.

## Testes

```bash
dotnet test --solution OrderSaga.slnx
```

Os testes de integração sobem PostgreSQL e RabbitMQ reais com Testcontainers, montados com os mesmos arquivos do Docker Compose.

Com o ambiente do Compose no ar, este script confere o trace, o painel e o reprocessamento (precisa de Python 3). Ele cria pedidos, faz toda reserva de estoque falhar por alguns segundos e reprocessa as mensagens mortas do Inventory com esse tipo de erro. Se for interrompido, rode de novo: ele desfaz a falha ao começar.

```bash
python tests/compose/check_observability.py
```

## Decisões

- [ADR 1: Wolverine para mensageria](docs/adr/0001-wolverine-para-mensageria.md)
- [ADR 2: Saga orquestrada](docs/adr/0002-saga-orquestrada.md)
- [ADR 3: Idempotência por chave de negócio](docs/adr/0003-idempotencia-por-chave-de-negocio.md)
- [ADR 4: O Orders depende do broker para iniciar](docs/adr/0004-orders-depende-do-broker-para-iniciar.md)
- [ADR 5: Cobrança em duas transações](docs/adr/0005-cobranca-em-duas-transacoes.md)
- [ADR 6: Tentativas em camadas e circuit breaker](docs/adr/0006-tentativas-em-camadas-e-circuit-breaker.md)

O modelo de segurança está em [SECURITY.md](SECURITY.md).

## Etapas

- [x] Base: serviços, isolamento, Compose e CI
- [x] Pedido e estoque: API, outbox e reserva
- [x] Pagamento e compensação
- [x] Falhas e observabilidade
- [ ] Teste de caos com resultados medidos
- [ ] Kubernetes local

## Limitações conhecidas

- A API não tem login e só atende na própria máquina.
- Um serviço que inicia com o RabbitMQ fora do ar espera por ele antes de atender. Depois de iniciado, segue funcionando se o broker cair.
- Se o Orders cair de repente, os pedidos que ele não terminou de enviar esperam pouco mais de um minuto até outra instância assumir.
- Se o broker ficar fora do ar por mais tempo que o prazo, os pedidos em andamento são cancelados.
- Enquanto o gateway ou o estoque não responderem, um pedido em cancelamento fica em `Cancelling`. O painel muda de cor depois de 1 minuto, mas não envia alerta.
- O reprocessamento escolhe as mensagens pelo tipo do erro, e não uma a uma.
- Traces, métricas e logs ficam só no contêiner do Grafana e se perdem quando ele é recriado.
- PostgreSQL e RabbitMQ têm uma única instância.

## Uso de IA

O código é escrito com agentes de IA dentro do [AI Project Template](https://github.com/brunoSaliba/ai-project-template): plano com critérios de aceite e threat model, aprovação humana antes do código, revisão independente e merge humano. Os planos e as revisões ficam em `.tasks/`.

## Summary in English

Order processing for a fictional online store: three .NET 10 services connected through RabbitMQ, designed so that no accepted order is lost and no order is charged twice when a service or the broker fails. The whole order flow works: stock reservation, payment and compensation, coordinated by a saga with a deadline and retries that do not give up. It relies on a transactional outbox, idempotent consumers and a payment step that never treats an unknown result as a refusal. Calls to the payment gateway are protected by quick retries, a circuit breaker and scheduled retries. A Grafana dashboard and end-to-end traces show what is going on, and dead messages can be replayed with a documented command. A measured chaos test is still being built.

## Licença

[MIT](LICENSE)
