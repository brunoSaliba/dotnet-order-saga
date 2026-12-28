# ADR 7: Encerrar o serviço quando o RabbitMQ volta com um consumidor pausado

**Status:** aceito em 28/12/2026

## Contexto

Quando o banco de um serviço falha, o Wolverine 7.4.3 pausa o consumidor e tenta retomá-lo sozinho. Se o RabbitMQ também estiver fora, cada tentativa falha e deixa para trás um consumidor que ninguém mais controla. Ele volta com a conexão, recebe até 32 mensagens e, se o banco ainda falhar, fica com elas para sempre. Num teste com essa falha dupla, 96 pedidos pararam em `AwaitingPayment` até o Payments ser reiniciado.

O defeito está na biblioteca, na versão mais recente em 28/12/2026.

## Decisão

`ListenerWatchdog` olha os consumidores a cada segundo. Se a conexão com o RabbitMQ volta enquanto um deles está pausado, o serviço se encerra e o Docker o inicia de novo. As mensagens presas voltam para a fila.

O sistema já foi feito para sobreviver ao fim de um processo, então reiniciar é mais simples e mais seguro do que consertar o estado interno da biblioteca.

## Alternativas

- **Encerrar em qualquer pausa:** um serviço não inicia sem o RabbitMQ (ADR 4). Uma falha curta do banco deixaria a API fora durante toda a queda dele, e um pico de uso poderia provocar reinícios.
- **Deixar os serviços publicarem na exchange padrão do RabbitMQ:** evitaria as mensagens presas, mas cada serviço poderia escrever em qualquer fila.
- **Reduzir o `consumer_timeout` do RabbitMQ:** as mensagens voltariam à fila, e os consumidores perdidos as pegariam de novo.
- **Usar uma cópia corrigida do Wolverine:** o projeto teria de mantê-la.

## Consequências

- Nessa falha dupla, o serviço fica alguns segundos fora. Se o banco ainda não tiver voltado, ele só volta depois, com até 1 minuto de espera do Docker.
- As mensagens que já eram do processo antigo esperam pouco mais de um minuto (ADR 4). Com prazo curto, isso cancela pedidos.
- A proteção cobre a forma encontrada do defeito. Para saber se uma versão nova do Wolverine a dispensa, retire-a e rode `DoubleOutageTests`: se todas as cobranças terminarem, ela pode sair.
- O Wolverine também pausa um consumidor por excesso de mensagens, e a retomada passa pelo mesmo caminho. Por isso essa pausa também conta, embora só a do banco tenha sido testada.
