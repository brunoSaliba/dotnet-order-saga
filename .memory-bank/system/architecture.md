# Arquitetura implementada

- Quatro serviços: Orders, Inventory, Payments e FakeGateway. `ServiceDefaults` concentra configuração, telemetria, saúde, banco e mensageria.
- `Contracts/Topology.cs` é a fonte única de filas e exchanges. As permissões do RabbitMQ (`deploy/Setup`) e as filas criadas saem dela.
- Cada serviço aceita o comando `prepare`, que aplica migrations e cria tabelas do Wolverine, filas e exchanges com usuários `_owner` e `provisioner`. Em execução, usa `_app` e nada é criado.
- Mensagens mortas ficam no banco de cada serviço, não em fila do RabbitMQ.
- O FakeGateway não envia telemetria: ele simula um sistema externo e fica isolado do Grafana.
- `/health/ready` verifica só o banco.

## Pedido e estoque

- `OrderPlacement` (Orders) grava pedido, chave de idempotência, saga e `ReserveStock` numa transação. A restrição `pk_idempotency_keys` decide a corrida entre chamadas com a mesma chave.
- `OrderProcess` é a saga e tem a tabela de estados completa. `OrderDeadline` e `CancellationReminder` são locais, agendadas e tentadas sem limite (regra em `OrderProcess.Configure`).
- `MessageOrigin` recusa resposta que não chegou pela fila do seu remetente. `ContractMessageMapper` recusa no broker todo tipo fora de `Contracts`, porque o Wolverine tem tipos internos que reenviam conteúdo. Mensagem nova entre serviços exige os dois: contrato e origem.
- Do cabeçalho recebido, `ContractMessageMapper` lê só id, tipo e rastreamento. Por isso pergunta e resposta, agendamento, `DeliverBy` e `CorrelationId` do Wolverine não funcionam entre serviços. Usar um deles exige rever a segurança.
- Os métodos da saga só decidem; o Wolverine carrega e grava. A saga concluída é apagada, e `Order` guarda o status e a linha do tempo.
- `ReserveStockHandler` (Inventory) insere a linha do pedido com `ON CONFLICT DO NOTHING`, trava os SKUs em ordem fixa e responde com a decisão gravada.
- `ReleaseStockHandler` grava `Released` mesmo sem reserva, o que barra uma reserva atrasada.
- `FailurePolicies` define as tentativas de todos os serviços. As regras próprias de um serviço vêm antes, no `Program.cs`. Conteúdo inválido vai direto para as mortas; o resto, depois de esgotar as tentativas. A retenção vem de `Messaging:DeadLetterRetentionDays` (padrão: 30).
- A confirmação de publicação do RabbitMQ é ligada à mão em `MessagingExtensions`. Não remover: sem ela o outbox pode perder mensagens.
- Testes que dependem de mensagens usam um ambiente só deles (`OrderFlowFixture`). Um processo a mais no mesmo banco assumiria as mensagens dos outros.

## Pagamento

- `ChargePaymentHandler` e `CancelPaymentHandler` usam `[NonTransactional]` e duas transações curtas, com a chamada HTTP entre elas (ADR 5).
- `GatewayClient` transforma timeout, erro de rede, status e corpo inesperados em `UnknownGatewayResultException`. Isso nunca é recusa.
- É um singleton com o próprio `HttpClient`: o Wolverine não gera código para os clientes de `AddHttpClient<T>`.
- No gateway, `ledger_entries` guarda cobranças e estornos. A soma por chave é o valor retido.
- Os testes do Payments usam `GatewayProxy`, que segura ou troca a resposta do gateway.

## Criar uma migration

O `dotnet ef` executa o `Program.cs`, que exige configuração. Os valores só precisam existir:

```bash
dotnet tool restore
export DOTNET_ENVIRONMENT=Development Database__Host=build Messaging__Host=build Messaging__Username=build Messaging__Password=build
dotnet ef migrations add NOME --project src/Orders --output-dir Migrations
```

## Limite conhecido

O Wolverine 7.4 só termina de iniciar com o broker disponível: espera até 2 minutos, encerra e, durante a espera, ignora o SIGTERM. A decisão está no ADR 4.
