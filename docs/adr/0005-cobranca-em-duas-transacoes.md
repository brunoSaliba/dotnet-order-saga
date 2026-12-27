# ADR 5: Cobrança em duas transações

**Status:** aceito em 27/12/2026

## Contexto

O Payments grava no próprio banco e chama o gateway por HTTP. As duas coisas não cabem numa transação: o serviço pode cair, ou a resposta se perder, depois de o gateway cobrar e antes de o resultado ser gravado.

## Decisão

1. Uma transação curta grava o pagamento como `Pending`.
2. O gateway é chamado sem transação aberta, com o id do pedido como chave.
3. Outra transação curta grava o resultado e a resposta ao Orders, só se o pagamento ainda estiver `Pending`.

Só uma resposta 200 com um resultado conhecido decide. Timeout, falha de rede ou qualquer outra resposta não contam como recusa: o valor pode ter sido cobrado. A mensagem é tentada de novo com a mesma chave, e o gateway repete o resultado do que já fez.

O cancelamento segue os mesmos passos. Ele sempre pede a anulação, sem tentar adivinhar se houve cobrança.

## Alternativas

- **Uma transação em volta da chamada:** prende uma conexão e uma trava durante a espera, e não resolve a queda depois da cobrança.
- **Tratar timeout como recusa:** simples, mas pode cancelar um pedido que foi cobrado.
- **Consultar o status da cobrança antes de repetir:** exige mais uma operação no gateway e só funciona se a consulta já enxergar uma cobrança em andamento. Repetir com a mesma chave dá a mesma resposta em um passo.

## Consequências

- Uma queda no meio pode chamar o gateway de novo, mas não cobra de novo.
- A proteção depende de o gateway respeitar a chave. Com um que não a respeitasse, este desenho não bastaria.
- Uma cobrança e um cancelamento podem ocorrer ao mesmo tempo. O gateway processa uma operação por chave de cada vez e bloqueia a chave anulada, então nenhuma ordem deixa valor retido.
- Se o gateway não responder a tempo, o prazo do pedido vence e a saga cancela a cobrança.
