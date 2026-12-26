# Arquitetura implementada

- Quatro serviços: Orders, Inventory, Payments e FakeGateway. `ServiceDefaults` concentra configuração, telemetria, saúde, banco e mensageria.
- `Contracts/Topology.cs` é a fonte única de filas e exchanges. As permissões do RabbitMQ (`deploy/Setup`) e as filas criadas saem dela.
- Cada serviço aceita o comando `prepare`, que aplica migrations e cria tabelas do Wolverine, filas e exchanges com usuários `_owner` e `provisioner`. Em execução, usa `_app` e nada é criado.
- Mensagens mortas ficam no banco de cada serviço, não em fila do RabbitMQ.
- `/health/ready` verifica só o banco.

## Limite conhecido

O Wolverine 7.4 só termina de iniciar com o broker disponível (espera até 2 minutos e encerra). O critério A1 do plano PROJ-001 pede que o Orders aceite pedidos mesmo iniciado sem broker: isso precisa ser resolvido ou renegociado no plano da etapa 1.
