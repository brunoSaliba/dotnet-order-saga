# Review

## Result

`APPROVED` pela revisão de segurança. A de código pediu mudanças, que foram feitas e não revisadas de novo. As limitações estão abaixo. A decisão final é a revisão humana do PR.

## Code review

Feita por um revisor que não escreveu o código, só por leitura. Nenhum achado Critical ou High. O revisor pediu mudanças; elas foram feitas pelo autor e não passaram por uma segunda revisão.

| Severity | Finding | Evidence | Action |
|---|---|---|---|
| Medium | O README apontava para uma imagem do painel que não existia | `README.md` | Corrigido |
| Medium | Depois de recriar um serviço, o painel podia mostrar por 5 minutos o valor antigo | `order-saga.json` | Corrigido: as leituras valem por 1 minuto |
| Medium | Nenhum teste contava as repetições imediatas nem provava que um timeout abre o circuito | `PaymentTests.cs`, `GatewayCircuitTests.cs` | Corrigido: 3 chamadas com erro, 1 com timeout, e o circuito abre só com timeouts |
| Medium | A verificação do trace passaria sem a última mensagem | `check_observability.py` | Corrigido: exige o Orders processando `PaymentApproved` |
| Medium | A busca por segredos lia só os logs com o trace dos pedidos | `check_observability.py` | Corrigido: lê todos os logs do Loki (também M1 da segurança) |
| Low | Um painel de falhas sempre em zero passaria na verificação | `check_observability.py` | Corrigido: toda taxa precisa passar de zero |
| Low | O script abortava com a conexão derrubada e escondia o erro do Docker | `check_observability.py` | Corrigido |
| Low | Descrições erradas ou incompletas no painel | `order-saga.json` | Corrigido |
| Low | Criar pedido falha por instantes durante a atualização de versão | `README.md` | Aceito e documentado |
| Low | Uma mensagem reprocessada depois do prazo não tem teste direto | A9 | Aceito: ver a evidência do A9 |
| Low | O estado do circuito só aparecia depois da primeira cobrança | `Payments/Program.cs` | Corrigido |
| Suspeita | Testes que dependiam de a máquina ser rápida | `PaymentFlowFixture.cs` | Corrigido: cobrança de aquecimento, e as tentativas são adiadas ou adiantadas pelo banco |
| Suspeita | O CI pode se aproximar do limite de 15 minutos | `ci.yml` | Em aberto: medir no PR |

## Verification against acceptance criteria

Execução local em 27/12/2026, no Windows com Docker Desktop, depois das correções. A suíte completa passou em Release: 94 testes de integração, em três grupos paralelos, e 9 unitários. O CI ainda não rodou com este código.

- A9: `DeadLetterTests` e `MessageOriginTests`, com o comando do README; `check_observability.py` repete no Compose, com o serviço no ar. Depois do prazo, a evidência é indireta: `StockReservationTests.Release_that_arrives_first_prevents_the_reservation` e `PaymentTests.Cancellation_that_arrives_first_prevents_the_charge` mostram que o comando atrasado é ignorado.
- A10: `check_observability.py`, em pedidos normais e reprocessados.
- A11: `MetricsTests`; `check_observability.py` compara as contagens com o banco e executa todas as consultas do painel.
- A14 (restante): `FakeGatewayTests` e `ConfigurationTests`.
- A16: `GatewayCircuitTests` e `PaymentTests`. A folga de 2 minutos e meio vem da conta do plano, e não de um teste.
- Modo de produção: com as imagens do Compose, um pedido com `GATEWAY_MODE=Decline` terminou `Cancelled`. Numa queda simulada de 45 segundos do gateway, os 59 pedidos terminaram `Confirmed`, com uma cobrança cada e nenhuma mensagem morta no Payments, 36 segundos depois da volta.
- Atualização com dados existentes: a migration preencheu `status_changed_at` pela linha do tempo ou, sem ela, por `created_at`.

## Scope check

Changed files all inside `repo_write_scope`: yes.

## Security review

Feita por um revisor independente, só por leitura do código e dos fontes do Wolverine 7.4.3 e do Polly 8.6.5. Resultado: `APPROVED`, sem achado Critical ou High. As correções não passaram por uma segunda revisão de segurança.

Invariantes S5, S6, S7, S9 e S10: valem.

| Severity | Finding | Action |
|---|---|---|
| Medium | M1: o `SECURITY.md` prometia mais do que o script conferia, e sem arquivos de senha ele passaria | Corrigido: lê todos os logs, compara fora da consulta e falha se não houver senhas. Um controle com um texto presente num log sem trace foi detectado |
| Medium | M2: um id de mensagem repetido trava o reprocessamento e também a recuperação de mensagens paradas | Aceito: registrado no `SECURITY.md`, com a saída no README. O comando de saída não foi testado nesse cenário |
| Low | L1: o script interrompido deixava o defeito provocado no banco | Corrigido: ele o desfaz ao começar |
| Low | L2: 4xx, redirecionamento e corpo sem resultado conhecido não abrem o circuito | Aceito: motivo no ADR 6 |
| Low | L3: redirecionamento e resposta acima de 16 KB não tinham teste | Corrigido: isto também encerra a limitação registrada na FEAT-002 |
| Suspeita | Depois de 4 tentativas, um erro fora da regra própria mata a cobrança na hora | Aceito: não reproduzido. O pagamento fica `Pending`, e o prazo do pedido o anula |

Risco residual: está em "Risco aceito" no `SECURITY.md`.
