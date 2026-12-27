# Review

## Result

`APPROVED`, com as limitações registradas abaixo. A decisão final é a revisão humana do PR.

## Code review

Feita por um revisor que não escreveu o código. Nenhum achado Critical ou High. As correções foram feitas pelo autor e não passaram por uma segunda revisão de código.

| Severity | Finding | Evidence | Action |
|---|---|---|---|
| Medium | O teste da recusa passaria com a recusa quebrada, porque o prazo também cancela | `CompensationTests.cs` | Corrigido: o teste usa o prazo normal, de 5 minutos, maior que a espera do teste. A primeira correção mantinha o prazo curto, que venceu antes da recusa no CI |
| Medium | Nada provava que o prazo continua agendado depois de falhar | `OrderProcess.Configure` | Corrigido: `Deadline_that_keeps_failing_stays_scheduled_until_it_works`. O lembrete usa a mesma regra e não tem teste próprio |
| Medium | O teste de respostas simultâneas podia encontrar no log um conflito de outro teste | `ConcurrentConfirmationTests.cs` | Corrigido: procura só no log escrito depois do envio |
| Low | O timeout do gateway, de 5 segundos, não tinha teste | `PaymentTests.cs` | Corrigido |
| Low | Redirecionamento e resposta do gateway acima de 16 KB não têm teste | `GatewayClient.cs` | Aceito: conferidos só por leitura |
| Low | README e comentário do CI imprecisos | `README.md`, `ci.yml` | Corrigido |
| Low | O plano manda um lembrete de pedido inexistente para as mortas, mas ele é ignorado | `OrderProcess.cs` | Aceito: a mensagem é local e não há o que fazer com ela |

Os dois primeiros testes corrigidos falham quando a regra que eles protegem é desligada.

## Verification against acceptance criteria

Execução local em 27/12/2026, no Windows com Docker Desktop. A suíte completa passou: 79 testes de integração e 8 unitários. Depois dela, a última correção de segurança acrescentou um caso, e os 80 testes de integração passaram em duas partes. O CI ainda não rodou com este código.

- A1: `LongBrokerOutageTests` (broker fora por mais tempo que o prazo) e `BrokerOutageTests`.
- A3: `StockReservationTests` e `PaymentTests.Repeated_commands_charge_and_refund_once`.
- A5: `DeclinedPaymentTests`: recusa; `CompensationTests`: prazo vencido com o Inventory ou o Payments parado.
- A6: `PaymentsCrashTests`: processo morto depois de cobrar, com um só lançamento.
- A7: `PaymentTests` (cancelamento antes e durante a cobrança) e `FakeGatewayTests`.
- A14 (parte): `FakeGatewayTests` e `ConfigurationTests`.
- A15: `LostCompensationTests`.
- Modo de produção: com as imagens do Compose, um pedido terminou `Confirmed` e, com `GATEWAY_MODE=Decline`, outro terminou `Cancelled`.

Diferenças em relação ao plano:

- O plano recusava só `scheduled-envelope`. O Wolverine aceita o mesmo tipo interno por outro nome, `envelope`, e confia em outros cabeçalhos. Por isso `ContractMessageMapper` só processa os tipos de `Contracts` e ignora os cabeçalhos do remetente, menos id, tipo e rastreamento.
- `rabbitmq.conf` limita a mensagem a 128 KB.
- `GatewayClient` é singleton com o próprio `HttpClient`, porque o gerador de código do Wolverine recusa `AddHttpClient<T>`.
- O teste do A6 exige duas ou mais chamadas ao gateway, e não exatamente duas. Numa execução com a máquina sobrecarregada houve três; não se repetiu em cinco execuções, e a causa não foi confirmada. Naquela execução o teste parou antes de conferir os lançamentos. A garantia de uma só cobrança vem do índice único no gateway, e o teste continua a exigir um só lançamento.
- Os testes de integração rodam no máximo três grupos ao mesmo tempo. Sem limite, o RabbitMQ sobrecarregado derrubou conexões.

## Scope check

Changed files all inside `repo_write_scope`: yes.

## Security review

Feita por um revisor independente, por leitura do código e do fonte do Wolverine 7.4.3, em três rodadas. A primeira achou dois problemas High; todos os achados abaixo foram corrigidos e conferidos pelo revisor.

Invariantes: S4 a S9 valiam desde a primeira rodada. S3 e, em parte, S10 só passaram a valer depois das correções. S8 depende de o Payments dizer a verdade; ver Risco aceito no `SECURITY.md`.

Todos os cenários exigem a credencial de um serviço no RabbitMQ:

| Severity | Finding | Action |
|---|---|---|
| High | A: um pedido de confirmação para um endereço inválido fazia a mensagem voltar sem fim, sem espera | Corrigido; teste do cenário |
| High | B: uma mensagem agendada com mais de 128 cabeçalhos pararia o agendador, e nenhum prazo venceria | Corrigido; o teste confere a causa, que é gravar os cabeçalhos. O cenário completo depende de duas cópias no mesmo lote e não foi reproduzido |
| Medium | C: quem responde ao Orders podia escolher a fila do comando seguinte e desviar uma cobrança | Corrigido; teste do cenário |
| Medium | D: um caractere nulo no cabeçalho ou no corpo impedia guardar a mensagem como morta, e ela voltava a cada 30 segundos | Corrigido; testes dos dois casos |

Cada cenário testado falha com a proteção correspondente desligada.

Risco residual: está em "Risco aceito" no `SECURITY.md`.
