# Review

## Result

`APPROVED`, com as limitações registradas abaixo. A decisão final é a revisão humana do PR.

## Code review

Feita por um revisor que não escreveu o código. Nenhum achado Critical ou High. As correções foram feitas pelo autor e não passaram por uma segunda revisão independente.

| Severity | Finding | Evidence | Action |
|---|---|---|---|
| Medium | Resposta sobre um pedido inexistente era descartada pelo Orders, e não guardada como morta | `OrderProcess.cs`, `FailurePolicies.cs` | Corrigido, com teste em `DeadLetterTests` |
| Medium | O teste unitário de resposta a saga encerrada não podia falhar, e as respostas repetidas não chegavam à saga | `OrderProcessTests.cs`, `StockReservationTests.cs` | Corrigido: o teste unitário saiu, e o de integração repete respostas para pedidos em `AwaitingPayment` e `Cancelled` |
| Medium | O A1 só era provado com queda e reinício do Orders | `BrokerOutageTests.cs` | Corrigido: novo teste com o Orders em execução o tempo todo |
| Medium | A chave de idempotência ia para o log do PostgreSQL | `docker-compose.yml` | Corrigido; ver Security review |
| Low | Mensagem gravada e não enviada por um processo vivo esperava até 1 hora | `MessagingExtensions.cs` | Prazo reduzido para 5 minutos, sem teste automático |
| Low | A atomicidade da reserva dependia de um padrão implícito | `MessagingExtensions.cs` | Modo Eager explícito; o teste do A9 agora falha depois da baixa e confere que tudo foi desfeito |
| Low | Respostas ignoradas mudavam a versão da saga e podiam conflitar entre si | `OrdersDbContext.cs` | Corrigido: `LastModified` não é gravado |
| Low | O ADR 4 dizia mais do que a confirmação de publicação garante | `docs/adr/0004-*.md` | Corrigido |
| Low | Sem teste para a tentativa agendada em falha temporária do banco e para o conflito de versão da saga | `FailurePolicies.cs` | Aceito: entra na etapa 3, com os testes de falha |

## Verification against acceptance criteria

Execução local em 26/12/2026, no Windows com Docker Desktop: 47 testes passaram (3 unitários e 44 de integração), nenhum falhou. O CI ainda não rodou com este código.

- A1: `BrokerOutageTests` (Orders em execução) e `OrdersCrashTests` (Orders morto com a mensagem no outbox).
- A2: `OrderApiTests`: chamada repetida, dez simultâneas, conteúdo diferente (422) e chave ausente ou inválida (400).
- A3 (reserva): `StockReservationTests.Repeated_command_reserves_once_and_repeated_answers_change_nothing`.
- A4: `StockReservationTests.Simultaneous_orders_for_the_last_item_reserve_it_once`.
- A5 (parte): `StockReservationTests.Order_without_stock_is_cancelled_and_reserves_nothing`.
- A8: `OrderApiTests.Order_shows_status_items_total_and_timeline`.
- A9 (parte): `DeadLetterTests.Message_that_keeps_failing_is_retried_and_then_kept_as_dead`.
- Modo de produção: com as imagens do Compose, um pedido chegou a `AwaitingPayment`, e a mensagem ficou persistente no broker.

Diferença em relação ao plano: a tarefa 2 pedia um teste unitário para resposta a saga encerrada. Ele foi trocado por um teste de integração, porque o método só escreve no log e o que importa é o pedido não mudar.

## Scope check

Changed files all inside `repo_write_scope`: yes.

## Security review

Feita por um revisor independente, por leitura do código, dos testes e do código gerado pelo Wolverine. Nenhum achado Critical, High ou Medium. As correções foram feitas pelo autor e não passaram por uma segunda revisão independente.

Invariantes:

- S1: vale. O hash não é ambíguo, e a restrição `pk_idempotency_keys` decide a corrida.
- S2: vale. Campo desconhecido ou repetido é recusado, e o preço vem do catálogo.
- S3: vale nos casos testados: JSON malformado, tipo desconhecido, sem tipo, quantidade negativa e resposta sobre pedido inexistente.
- S4: vale. Usuários e permissões não mudaram.
- S5: vale depois da correção L1.
- S6: vale. Nenhuma porta nova.

| Severity | Finding | Action |
|---|---|---|
| Low | L1: a chave de idempotência aparecia no log do PostgreSQL quando duas chamadas disputavam a mesma chave | Corrigido com `log_error_verbosity=terse`. O teste falha sem a opção |
| Low | L2: a API aceitava qualquer `Host`, o que permitiria DNS rebinding a partir de um site aberto na máquina | Corrigido: `AllowedHosts` só com `localhost` e `127.0.0.1`, sem teste automático |
| Low | L3: o Inventory não limitava itens, quantidade e tamanho do SKU | Corrigido: `OrderLimits` vale para a API e para a fila |
| Low | L4: o usuário do Orders pode alterar a tabela de produtos | Risco registrado no `SECURITY.md` |

Risco residual: está em "Risco aceito" no `SECURITY.md`. Não verificado: mensagem com id inválido, tipo longo demais ou com byte nulo, que poderia voltar à fila sem fim. Exige a credencial de um serviço, e o teste fica para a etapa 3.
