# dotnet-order-saga

Pedidos de uma loja online fictícia, em três serviços .NET que conversam por RabbitMQ. O objetivo é que nenhum pedido aceito se perca e nenhum pedido seja cobrado duas vezes, mesmo quando um serviço ou o broker cai.

> **Em construção.** O fluxo do pedido está completo: reserva, cobrança e cancelamento com devolução. Faltam o painel, o reprocessamento de mensagens e o teste de caos. O andamento está em [Etapas](#etapas).

**Stack:** .NET 10, ASP.NET Core, EF Core, PostgreSQL, RabbitMQ, Wolverine, OpenTelemetry, Grafana, Testcontainers, Docker Compose e GitHub Actions.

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
| Fake gateway | Simula um meio de pagamento, que aprova ou recusa conforme a configuração |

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

Se uma porta estiver em uso, defina `ORDERS_PORT` ou `GRAFANA_PORT`. Para apagar tudo, inclusive os dados, use `docker compose down -v`.

**Se você rodou uma versão anterior ao pagamento,** as filas e as permissões mudaram. Recrie o ambiente: `docker compose down -v`, apague a pasta `deploy/.secrets` e rode o Setup de novo.

## Testes

```bash
dotnet test --solution OrderSaga.slnx
```

Os testes de integração sobem PostgreSQL e RabbitMQ reais com Testcontainers, montados com os mesmos arquivos do Docker Compose.

## Decisões

- [ADR 1: Wolverine para mensageria](docs/adr/0001-wolverine-para-mensageria.md)
- [ADR 2: Saga orquestrada](docs/adr/0002-saga-orquestrada.md)
- [ADR 3: Idempotência por chave de negócio](docs/adr/0003-idempotencia-por-chave-de-negocio.md)
- [ADR 4: O Orders depende do broker para iniciar](docs/adr/0004-orders-depende-do-broker-para-iniciar.md)
- [ADR 5: Cobrança em duas transações](docs/adr/0005-cobranca-em-duas-transacoes.md)

O modelo de segurança está em [SECURITY.md](SECURITY.md).

## Etapas

- [x] Base: serviços, isolamento, Compose e CI
- [x] Pedido e estoque: API, outbox e reserva
- [x] Pagamento e compensação
- [ ] Falhas e observabilidade
- [ ] Teste de caos com resultados medidos
- [ ] Kubernetes local

## Limitações conhecidas

- A API não tem login e só atende na própria máquina.
- Um serviço que inicia com o RabbitMQ fora do ar espera por ele antes de atender. Depois de iniciado, segue funcionando se o broker cair.
- Se o Orders cair de repente, os pedidos que ele não terminou de enviar esperam pouco mais de um minuto até outra instância assumir.
- Se o broker ficar fora do ar por mais tempo que o prazo, os pedidos em andamento são cancelados.
- Uma mensagem que esgota as tentativas fica guardada no banco, mas ainda não há procedimento para reprocessá-la. O pedido não fica preso: o prazo e os lembretes do cancelamento resolvem.
- Enquanto o gateway ou o estoque não responderem, um pedido em cancelamento fica em `Cancelling`. Ainda não há painel que avise disso.
- PostgreSQL e RabbitMQ têm uma única instância.

## Uso de IA

O código é escrito com agentes de IA dentro do [AI Project Template](https://github.com/brunoSaliba/ai-project-template): plano com critérios de aceite e threat model, aprovação humana antes do código, revisão independente e merge humano. Os planos e as revisões ficam em `.tasks/`.

## Summary in English

Order processing for a fictional online store: three .NET 10 services connected through RabbitMQ, designed so that no accepted order is lost and no order is charged twice when a service or the broker fails. The whole order flow works: stock reservation, payment and compensation, coordinated by a saga with a deadline and retries that do not give up. It relies on a transactional outbox, idempotent consumers and a payment step that never treats an unknown result as a refusal. Dashboards, dead-letter reprocessing and a measured chaos test are still being built.

## Licença

[MIT](LICENSE)
