# Review

## Result

`APPROVED` pelas revisões de código e de segurança, depois das correções. A decisão final é a revisão humana do PR.

## Code review

Feita por um revisor que não escreveu o código, só por leitura. Na primeira rodada, ele pediu mudanças; na segunda, conferiu as correções e aprovou. As correções dos achados N1 a N4 foram feitas depois da segunda rodada.

| Severity | Finding | Evidence | Action |
|---|---|---|---|
| High | H1: o teste do A15 podia decidir antes de o serviço se encerrar e falhar com o código certo | `DoubleOutageTests.cs` | Corrigido: espera até 45 segundos pela saída |
| Medium | M1: reinícios antigos podiam esconder reinícios do teste | `Scenario.cs` | Corrigido: a base é lida depois de recriar os serviços |
| Medium | M2: um prazo que vencesse na hora da leitura reprovaria o teste sem defeito | `Scenario.cs` | Corrigido: vale o resultado da espera |
| Medium | M3 e M4: a limpeza parava no primeiro erro, e um `docker` cancelado podia concorrer com ela | `Scenario.cs`, `ComposeEnvironment.cs` | Corrigido |
| Medium | M5: o código de saída podia não ser 1 quando o encerramento é cortado aos 30 segundos | `DoubleOutageTests.cs` | Corrigido: exige um código diferente de zero |
| Medium | M6: o A15 não tinha teste do Orders com o consumidor pausado | `DoubleOutageTests.cs` | Corrigido: `PausedOrdersTests` |
| Medium | M7: os limites de tempo do CI estavam apertados | `ci.yml` | Corrigido: 25 minutos para os testes e 12 para o passo do caos. A medir no PR |
| Medium | M8: o ADR 7 prometia um diagnóstico que o teste não dava | ADR 7 | Corrigido |
| Low | L1 a L8: timeout do `HttpClient`, clientes ativos durante a limpeza, leitura dos transportes antes da hora, textos e soma das métricas do coletor | vários | Corrigidos |
| Low | N1 a N4: falha sem logs se o RabbitMQ não voltar, espera curta em dois testes e textos | vários | Corrigidos |

## Verification against acceptance criteria

Execução local em 28/12/2026, no Windows com Docker Desktop. O CI ainda não rodou com este código.

- A12: quatro execuções do ChaosRunner com o código revisado passaram. Os números das três primeiras estão no README. A quarta conferiu os últimos ajustes no próprio ChaosRunner, no ambiente da terceira, com quase todos os contêineres ainda limitados a 2 CPUs: 528 aceitos, 270 confirmados, 202 estornados e 56 cancelados sem cobrança. `ChaosVerificationTests` prova que cada conferência acusa o seu defeito.
- A14: `ConnectionBudgetTests` (73 conexões no máximo, abaixo do que o PostgreSQL aceita) e nenhuma recusa nas quatro execuções. Antes da correção, houve 719 recusas numa execução e uma falha em outra.
- A15: `DoubleOutageTests`, na versão final, passa com a proteção e falha sem ela: numa cópia sem o `ListenerWatchdog`, só 86 de 150 cobranças terminaram. `PausedOrdersTests` cobre a API com o RabbitMQ fora.
- C3: `DatabaseOutageTests`: a pausa, sozinha, não encerra o serviço.
- Quedas já cobertas antes: `BrokerOutageTests`, `LongBrokerOutageTests`, `OrdersCrashTests` e `PaymentsCrashTests` continuam passando.
- Suíte completa em Release, num processo só, como no CI: 126 testes passaram (98 de integração e 28 unitários), em 6 minutos. `check_observability.py` também passou.

**Falhas intermitentes vistas nos testes.** Na primeira execução da suíte, um teste falhou porque outro contêiner pegou a porta escolhida para o RabbitMQ. O defeito é anterior a esta etapa; `ServiceProcess.FreePort` agora usa portas fora da faixa aleatória. Essa correção não passou pelos revisores. Dividir a suíte em três processos simultâneos também causou falhas: na primeira tentativa, um serviço achou outro programa na porta do RabbitMQ, provavelmente por faixas de portas sobrepostas, já separadas; na segunda, 11 testes passaram do tempo. A causa provável da segunda é carga: um processo sozinho já usa até 81% da CPU, e um dos 11 parou ao abrir, no próprio teste, uma conexão com o PostgreSQL. Os outros 10 dependem de um mesmo Payments, cujo log não foi guardado, então isso não está provado. O CI usa um processo só.

**Falha da `main` ("só há logs de []"):** aconteceu de novo no CI deste PR, e a mensagem nova levou à causa. O coletor recebeu 100 registros e não enviou nenhum, porque o Loki respondia "Ingester is shutting down". O Loki 3.7 faz isso quando o disco passa de 90% de uso. O mesmo erro foi reproduzido localmente, com o limite reduzido. O limite agora é 98%, e o CI mostra o uso do disco depois de construir as imagens. Essa correção não passou pelos revisores.

## Scope check

Changed files all inside `repo_write_scope`: yes.

## Security review

Feita por um revisor independente, só por leitura do código e dos fontes do Wolverine 7.4.3. Resultado: `APPROVED` nas duas rodadas, sem achado Critical ou High. Na segunda, ele condicionou o S5 à amostra de logs descrita abaixo.

Invariantes C1, C2, C3, S6, S7 e S8: valem. S5: vale, com a amostra.

| Severity | Finding | Action |
|---|---|---|
| Medium | M1: uma pausa por excesso de mensagens também leva ao reinício, e os documentos só falavam do banco | Corrigido no `SECURITY.md` e no ADR 7. A linha C3 do plano aprovado cita só o banco. Essa pausa não foi testada |
| Low | L1: os pedidos do teste podiam ir para uma API fora do projeto | Corrigido: o endereço vem do contêiner do projeto |
| Low | L2 e L3: limpeza interrompida e reinícios escondidos | Corrigidos (M3 e M1 da revisão de código) |
| Low | L4: uma falha do caos impedia a busca de vulnerabilidades nas imagens | Corrigido: a busca vem antes |
| Low | L5: tabela de resultados vazia no README | Corrigido |
| Low | Uma saída inesperada do `rabbitmqctl` encerrava o teste sem explicação | Corrigido |

**Amostra do S5:** com `TELEMETRY_LOGS=true`, os logs de todos os contêineres foram gravados durante a execução com 2 CPUs, inclusive os do Orders e do gateway que a limpeza apaga. O registro do Loki e o do coletor estavam presentes. Nenhuma das 13 senhas e nenhuma chave de idempotência do teste apareceu neles nem na saída do ChaosRunner. O arquivo `rabbitmq_definitions.json`, que guarda só hashes, não entrou na comparação.

**Risco residual:** está em "Risco aceito" no `SECURITY.md`. O defeito do Wolverine continua na biblioteca, e outras combinações de falhas podem ainda prender mensagens. O limite de conexões é do cliente: um serviço comprometido ainda pode esgotar o PostgreSQL. A conta de conexões vale para uma cópia de cada serviço.
