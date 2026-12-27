# ADR 2: Saga orquestrada

**Status:** aceito em 26/12/2026. Implementado por completo em 27/12/2026.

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
- Um pedido só vira `Cancelled` depois que o estoque e, se preciso, o pagamento confirmam a devolução. Enquanto falta alguma, um lembrete agendado repete o pedido: depois de 30 segundos, 1 minuto, 2 minutos e, daí em diante, a cada 5 minutos.
- O prazo e o lembrete são mensagens que o Orders agenda para si mesmo. Nada os recriaria se morressem, então são as únicas mensagens tentadas sem limite.
- Cada resposta chega por uma fila que só o seu remetente alcança, e o Orders confere a fila antes de processar.
