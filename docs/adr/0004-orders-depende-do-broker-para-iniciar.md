# ADR 4: O Orders depende do broker para iniciar

**Status:** aceito em 26/12/2026

## Contexto

O plano original pedia que o Orders aceitasse pedidos mesmo se fosse iniciado com o RabbitMQ fora do ar. O Wolverine 7.4 não termina de iniciar sem o broker. A opção `ContinueOnFailures` foi testada, sozinha e com os consumidores desligados, e o processo encerra do mesmo jeito.

## Decisão

Aceitar a limitação. Um Orders já iniciado continua aceitando pedidos sem o broker, porque a mensagem fica no outbox. Um Orders iniciado sem o broker espera até 2 minutos, encerra e é reiniciado pelo Docker até o broker voltar.

## Alternativas

- **Separar API e processamento:** a API gravaria o pedido, e outro processo falaria com o broker. Custa mais um contêiner e uma tabela de saída própria, que repete o que o Wolverine já faz.
- **Cliente RabbitMQ puro:** daria controle da inicialização, ao custo de escrever outbox, inbox e novas tentativas.

## Consequências

- Nenhum pedido aceito se perde: ele já está no PostgreSQL. O que se perde é disponibilidade, se o Orders reiniciar durante uma queda do broker.
- Depois de uma queda abrupta, o pedido demora pouco mais de um minuto para seguir. É o tempo que o Wolverine leva para considerar morto o processo antigo e liberar as mensagens dele.
- O outbox só é seguro com a confirmação de publicação do RabbitMQ, que o Wolverine deixa desligada por padrão. Ela é ligada em `MessagingExtensions`. A confirmação diz que o broker recebeu a mensagem, não que havia uma fila para ela: as ligações entre exchanges e filas são criadas pelo comando `prepare`.
