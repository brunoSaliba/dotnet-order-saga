# ADR 2: Saga orquestrada

**Status:** aceito em 26/12/2026. A reserva de estoque está implementada; pagamento e compensação entram nas próximas etapas.

## Contexto

Um pedido passa por estoque e pagamento, em bancos diferentes. Sem transação distribuída, uma falha no meio precisa ser desfeita por mensagens.

## Decisão

O Orders coordena o fluxo com uma saga. Ele envia comandos, recebe respostas e decide o próximo passo, inclusive a compensação e o prazo.

## Alternativas

- **Coreografia:** cada serviço reage a eventos dos outros. Acopla menos, mas espalha o fluxo e dificulta responder "em que ponto está este pedido?".
- **Commit em duas fases:** exige suporte de todos os participantes e trava recursos enquanto espera.

## Consequências

- O estado e as transições ficam em um só lugar, fácil de testar como código puro.
- O Orders conhece os comandos dos outros serviços.
- A saga precisa tolerar mensagens repetidas, fora de ordem e atrasadas.
