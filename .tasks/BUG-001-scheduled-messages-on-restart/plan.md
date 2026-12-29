# Plan

## Goal and acceptance criteria

**Defeito:** ao iniciar, um serviço pode prender para sempre as mensagens agendadas que já venceram, como a nova tentativa de uma cobrança. Reiniciar de novo não resolve.

- Uma cobrança agendada que vence com o Payments parado termina quando ele volta, mesmo se a conexão com o RabbitMQ demorar.
- A recuperação das mensagens de um processo morto continua no mesmo prazo.

## Root cause

O Wolverine 7.4.3 começa a buscar as mensagens agendadas antes de registrar os consumidores, num momento sorteado entre 0,5 e 5 segundos. Se a busca cai depois de a conexão de envio ser criada e antes de o consumidor existir, `WolverineRuntime.EnqueueDirectlyAsync` não acha quem consome a fila e a trata como destino de envio. A mensagem sai do inbox para a caixa de saída, com destino à própria fila pela exchange padrão, que as permissões do RabbitMQ proíbem (403). O envio é repetido sem fim.

Evidência, em 28 e 29/12/2026, numa cópia do projeto:

- `DoubleOutageTests` na suíte completa, com CPU limitada: 135 de 150 cobranças, nada no inbox, nas mortas nem na fila, e 2.924 recusas do RabbitMQ. É o sintoma da falha do CI (execução 52327619573, 131 de 150), cujo log não guardou a saída do serviço.
- Um reinício simples, com a primeira busca forçada entre 250 e 400 ms: 4 de 4 execuções prenderam as 10 cobranças. Com 0, 150 e 500 ms, nenhuma.

## Fix

A busca começa em `StartedAsync`, quando os consumidores já existem. A do Wolverine fica desligada.

Descartado: liberar a exchange padrão, porque cada serviço poderia escrever em qualquer fila (ADR 7), e só adiar a primeira busca, porque a corrida continuaria numa máquina lenta.

Fora do escopo: mensagens já presas na caixa de saída, e a devolução de mensagens agendadas que falha quando o banco cai com o consumidor pausado (só suspeita).

## Repository write scope

`src/ServiceDefaults/`, `tests/IntegrationTests/RestartTests.cs`, `README.md`, `.memory-bank/system/architecture.md`

## Ordered tasks and tests

1. `RestartTests`: um proxy segura a segunda conexão com o RabbitMQ, a de envio, e deixa a janela aberta por mais tempo que o maior sorteio. Precisa falhar sem a correção.
2. `ScheduledMessagesStarter` e o registro em `MessagingExtensions`.
3. Rodar `RestartTests`, `DoubleOutageTests`, `DatabaseOutageTests` e `PaymentsCrashTests`.
4. README e Memory Bank.

## Review

Passada separada sobre o diff, sem achado grave:

- O teste falhou sem a correção com "Mensagens na caixa de saída: 1" e passou com ela. A suíte de integração passou inteira: 100 de 100, em 29/12/2026.
- `ScheduledJobFirstExecution` também define o início da recuperação de mensagens. Por isso o valor é infinito, e não um prazo longo, e volta a zero em `StartedAsync`. `PaymentsCrashTests` cobre essa recuperação.
- A busca respeita as condições do Wolverine, para não rodar num processo sem consumidores. `storage replay` não inicia o serviço.
- Nenhuma permissão do RabbitMQ mudou.
- Não verificado: a devolução de mensagens agendadas quando o banco falha com o consumidor pausado. Está nas limitações do README.
