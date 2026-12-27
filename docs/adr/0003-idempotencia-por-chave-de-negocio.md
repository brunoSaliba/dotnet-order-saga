# ADR 3: Idempotência por chave de negócio

**Status:** aceito em 26/12/2026. Implementado no Inventory, no Payments e no gateway.

## Contexto

O RabbitMQ pode entregar a mesma mensagem mais de uma vez. O inbox do Wolverine descarta repetições pelo id da mensagem, mas por padrão só lembra dele por 5 minutos, e um comando reenviado pela saga chega com outro id.

## Decisão

O inbox é a primeira barreira. A garantia é uma linha permanente por pedido no Inventory e no Payments. O gateway recebe o id do pedido como chave e devolve sempre o mesmo resultado para ela.

Desfazer usa a mesma linha. Uma devolução que chega antes da reserva grava a linha como devolvida, e a reserva atrasada é recusada. O cancelamento de um pagamento anula a chave no gateway: estorna o que foi cobrado e recusa uma cobrança que chegue depois.

## Alternativas

- **Só o inbox, com retenção maior:** não cobre o mesmo comando reenviado com outro id.
- **Impedir a repetição na origem:** o produtor não sabe se a mensagem foi processada quando a confirmação se perde.

## Consequências

- Repetir um comando é sempre seguro, o que permite à saga reenviar até receber resposta.
- As linhas de controle não podem ser apagadas enquanto o pedido puder ser reprocessado.
