# dotnet-order-saga

Pedidos de uma loja online fictícia, em três serviços .NET que conversam por RabbitMQ. O objetivo é que nenhum pedido aceito se perca e nenhum pedido seja cobrado duas vezes, mesmo quando um serviço ou o broker cai.

> **Em construção.** Hoje existe a base: serviços, infraestrutura, isolamento e CI. O fluxo de pedidos ainda não foi implementado. O andamento está em [Etapas](#etapas).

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
| Fake gateway | Simula um meio de pagamento, com falhas configuráveis |

## Como rodar

Você precisa do Docker e do SDK do .NET 10.

```bash
dotnet run --project deploy/Setup   # gera as senhas locais, uma única vez
docker compose up --build
```

- API de pedidos: <http://localhost:8080/health/ready>
- Grafana: <http://localhost:3000>

Se uma porta estiver em uso, defina `ORDERS_PORT` ou `GRAFANA_PORT`. Para apagar tudo, inclusive os dados, use `docker compose down -v`.

## Testes

```bash
dotnet test --solution OrderSaga.slnx
```

Os testes sobem PostgreSQL e RabbitMQ reais com Testcontainers, montados com os mesmos arquivos do Docker Compose.

## Decisões

- [ADR 1: Wolverine para mensageria](docs/adr/0001-wolverine-para-mensageria.md)
- [ADR 2: Saga orquestrada](docs/adr/0002-saga-orquestrada.md)
- [ADR 3: Idempotência por chave de negócio](docs/adr/0003-idempotencia-por-chave-de-negocio.md)

O modelo de segurança está em [SECURITY.md](SECURITY.md).

## Etapas

- [x] Base: serviços, isolamento, Compose e CI
- [ ] Pedido e estoque: API, outbox e reserva
- [ ] Pagamento e compensação
- [ ] Falhas e observabilidade
- [ ] Teste de caos com resultados medidos
- [ ] Kubernetes local

## Limitações conhecidas

- A API não tem login e só atende na própria máquina.
- Um serviço que inicia com o RabbitMQ fora do ar espera por ele antes de atender. Depois de iniciado, segue funcionando se o broker cair.
- PostgreSQL e RabbitMQ têm uma única instância.

## Uso de IA

O código é escrito com agentes de IA dentro do [AI Project Template](https://github.com/brunoSaliba/ai-project-template): plano com critérios de aceite e threat model, aprovação humana antes do código, revisão independente e merge humano. Os planos e as revisões ficam em `.tasks/`.

## Summary in English

Order processing for a fictional online store: three .NET 10 services connected through RabbitMQ, designed so that no accepted order is lost and no order is charged twice when a service or the broker fails. The foundation is in place (services, per-service database and broker isolation, Docker Compose, CI). The order flow is still being built.

## Licença

[MIT](LICENSE)
