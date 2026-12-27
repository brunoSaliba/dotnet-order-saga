# ADR 6: Tentativas em camadas e circuit breaker

**Status:** aceito em 27/12/2026

## Contexto

O gateway pode falhar por um instante, ficar lento ou sair do ar por minutos. Repetir a chamada é seguro, porque ela leva o id do pedido como chave (ADR 3). Falta decidir quando repetir, quando parar de chamar e até quando insistir.

## Decisão

Duas camadas de tentativas, com um circuit breaker entre elas e o gateway:

1. **Na hora, com o Polly.** Até 2 repetições, em cerca de 200 e 400 ms, para erro de rede ou status 5xx. Uma falha lenta, como um timeout, não é repetida na hora, para não prender o consumidor.
2. **Agendadas, com o Wolverine.** A mensagem volta ao banco e é tentada depois de 5, 15 e 30 segundos, com até 25% de variação. A espera não ocupa o consumidor e sobrevive a uma queda do serviço.

O circuito abre quando metade das chamadas falha em 30 segundos, com pelo menos 10 chamadas, e fica aberto por 15 segundos. Circuito aberto é resultado desconhecido, e nunca recusa (ADR 5). Contam como falha erro de rede, timeout, status 5xx e resposta acima de 16 KB, que o `HttpClient` trata como erro de rede. Um 4xx, um redirecionamento ou um corpo sem resultado conhecido não contam: podem ser culpa de um único pedido, e abrir o circuito pararia os outros.

`ChargePayment` é tentada a cada 30 segundos até ter resultado ou até o pedido ser cancelado. O cancelamento muda a linha do pagamento, e a tentativa seguinte para. A regra também cobre as falhas temporárias do banco, porque o Wolverine conta as tentativas da mensagem, e não as de cada erro.

## Alternativas

- **`Microsoft.Extensions.Http.Resilience`:** depende do `AddHttpClient`, cujos clientes o Wolverine não aceita no código gerado. O `Polly.Core`, que está por baixo dele, resolve o mesmo com poucas linhas.
- **Só tentativas agendadas:** uma falha de rede de um instante custaria 5 segundos ao pedido.
- **Lista fixa de tentativas para a cobrança:** ela podia acabar com o gateway já de volta, e o pedido seria cancelado sem motivo.
- **Circuit breaker do Wolverine:** pausa a fila inteira, inclusive o que não depende do gateway.

## Consequências

- Se o gateway voltar pelo menos 2 minutos e meio antes do prazo do pedido, a cobrança acontece. A conta supõe a pausa padrão e nenhuma fila acumulada.
- O circuito fica na memória de cada instância. Com várias, cada uma descobre a falha sozinha.
- Depois da pausa, o circuito só fecha quando uma chamada dá certo. Sem pedidos novos, ele aparece aberto no painel mesmo com o gateway de volta.
- Um gateway que respondesse só 429, ou só corpos sem resultado conhecido, não abriria o circuito. As tentativas agendadas ainda limitariam o ritmo de cada pedido.
- A cobrança depende do Orders para parar. Se o cancelamento nunca chegar, ela continua a cada 30 segundos.
