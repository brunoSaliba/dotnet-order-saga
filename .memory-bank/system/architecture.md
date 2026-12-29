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
- `GatewayClient` transforma timeout, erro de rede, circuito aberto, status e corpo inesperados em `UnknownGatewayResultException`. Isso nunca é recusa.
- `GatewayProtection` envolve cada chamada com nova tentativa imediata, circuit breaker e timeout do Polly (ADR 6). O timeout do `HttpClient` fica desligado de propósito: chegaria como cancelamento, que o circuito não conta.
- `ChargePaymentHandler.Configure` tenta sem limite. O contador de tentativas do Wolverine é da mensagem, somando todos os erros: uma regra com lista fixa pode já estar esgotada quando o erro dela aparece.
- É um singleton com o próprio `HttpClient`: o Wolverine não gera código para os clientes de `AddHttpClient<T>`.
- No gateway, `ledger_entries` guarda cobranças e estornos. A soma por chave é o valor retido.
- Os testes do Payments usam `GatewayProxy`, que segura ou troca a resposta do gateway. `PaymentFlowFixture` sobe o Payments com um mínimo de chamadas alto, para o circuito não abrir; os testes do circuito têm ambiente próprio.

## Observabilidade

- `ServiceMeter` é o medidor dos serviços. Os números de pedidos e de mortas são lidos do banco a cada 15 segundos por um `DatabaseSampler`, que publica `NaN` quando a leitura falha: sem isso, o OpenTelemetry continuaria enviando o último valor.
- `orders.status_changed_at` repete a última data da linha do tempo, só para as métricas.
- O painel é `deploy/grafana/order-saga.json`. Mudança feita pela tela não é gravada. Com várias instâncias, as contagens do banco se repetem: usar `max`, e não `sum`.
- `tests/compose/check_observability.py` confere trace, painel, reprocessamento e segredos no ambiente do Compose. Uma consulta nova no painel entra na verificação sozinha.
- Reprocessar é `storage replay -t <tipo do erro>` no contêiner do serviço. O procedimento está no README.
- Os testes rodam cada serviço da própria pasta de build: a linha de comando do Wolverine carrega todas as DLLs da pasta.

## Quedas

- `ListenerWatchdog` encerra o serviço quando o RabbitMQ volta com um consumidor pausado, por um defeito do Wolverine 7.4.3 (ADR 7). Ao atualizar o Wolverine, tirar a proteção e rodar `DoubleOutageTests` diz se ela ainda é necessária.
- `ScheduledMessagesStarter` começa a busca das mensagens agendadas depois que os consumidores existem. O Wolverine 7.4.3 começa antes e pode prendê-las na caixa de saída. Ao atualizar o Wolverine, tirar a classe e o registro dela e rodar `RestartTests` diz se ela ainda é necessária.
- `DatabaseExtensions.MaxConnectionsPerPool` limita as conexões. Cada serviço com Wolverine tem dois pools e uma conexão de liderança. `ConnectionBudgetTests` faz a conta para uma cópia de cada serviço no Compose e duas no cluster, por causa das atualizações. Com réplicas, é preciso refazê-la.
- `chaos/ChaosRunner` derruba o Payments e o RabbitMQ, no Compose ou no cluster (`--kubernetes`), e confere cada pedido nos quatro bancos. `Verification` é uma função pura, com um teste para cada defeito que ela aponta. `IEnvironment` separa o roteiro do lugar onde o sistema roda. Só no cluster, ele também atualiza os três serviços, antes das quedas.
- `ORDERS_DEADLINE` e `TELEMETRY_LOGS` são variáveis do Compose para o teste de caos e para o CI.

## Kubernetes local

- `deploy/kustomization.yaml` monta tudo. O que é comum aos quatro serviços está em `deploy/kubernetes/every-service.patch.yaml`; serviço novo precisa do rótulo `tier: service` e de uma regra em `network.yaml`.
- A API e o Grafana só atendem de fora do cluster. A regra exclui a faixa de endereços dos pods, fixada em `kind.yaml`, e depende de `externalTrafficPolicy: Local` e da regra de saída `no-way-out`: sem ela, um pod entraria pela máquina. Um serviço com destino externo precisa de regra de saída própria.
- As probes do Orders precisam do cabeçalho `Host: localhost`, por causa de `AllowedHosts`.
- `tests/kubernetes/check_isolation.py` confere portas, conexões entre pods, privilégios, segredos e probes. Conexão nova entre serviços entra em `ALLOWED`.
- `KubernetesEnvironment` roda tudo dentro do nó, com `docker exec`. Para derrubar, zera as cópias antes do SIGKILL: na outra ordem, o cluster religaria o processo.
- As imagens têm a tag fixa `local`. Depois de carregar uma nova com `kind load`, é preciso `kubectl rollout restart`.

## Criar uma migration

O `dotnet ef` executa o `Program.cs`, que exige configuração. Os valores só precisam existir:

```bash
dotnet tool restore
export DOTNET_ENVIRONMENT=Development Database__Host=build Messaging__Host=build Messaging__Username=build Messaging__Password=build
dotnet ef migrations add NOME --project src/Orders --output-dir Migrations
```

## Limite conhecido

O Wolverine 7.4 só termina de iniciar com o broker disponível: espera até 2 minutos, encerra e, durante a espera, ignora o SIGTERM. A decisão está no ADR 4.
