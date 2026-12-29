# dotnet-order-saga

*[Summary in English](#summary-in-english)*

Pedidos de uma loja online fictícia, em três serviços .NET que conversam por RabbitMQ. O objetivo é que nenhum pedido aceito se perca e nenhum pedido seja cobrado duas vezes, mesmo quando um serviço ou o broker cai.

Um [teste de caos](#teste-de-caos) confere isso: com pedidos chegando, ele derruba o serviço de pagamento e o RabbitMQ e depois compara os quatro bancos. Ele roda no Docker Compose e num cluster Kubernetes local, onde também atualiza os serviços sem parar de atender.

**Stack:** .NET 10, ASP.NET Core, EF Core, PostgreSQL, RabbitMQ, Wolverine, Polly, OpenTelemetry, Grafana, Testcontainers, Docker Compose, Kubernetes (kind) e GitHub Actions.

## Arquitetura

```mermaid
flowchart LR
  C[Cliente] -->|HTTP| O[Orders: API e saga]
  O <-->|RabbitMQ| I[Inventory]
  O <-->|RabbitMQ| P[Payments]
  P -->|HTTP| G[Fake gateway]
  O --- DO[(orders)]
  I --- DI[(inventory)]
  P --- DP[(payments)]
  G --- DG[(gateway)]
```

| Serviço | Responsabilidade |
|---|---|
| Orders | Recebe o pedido, coordena as etapas e mostra o status |
| Inventory | Reserva e devolve itens |
| Payments | Cobra e estorna no gateway |
| Fake gateway | Simula um meio de pagamento, que aprova, recusa, demora ou falha conforme a configuração |

O caminho de um pedido:

```mermaid
stateDiagram-v2
  [*] --> Pending
  Pending --> AwaitingPayment: estoque reservado
  Pending --> Cancelled: sem estoque
  Pending --> Cancelling: prazo vencido
  AwaitingPayment --> Confirmed: pagamento aprovado
  AwaitingPayment --> Cancelling: pagamento recusado ou prazo vencido
  Cancelling --> Cancelled: devoluções confirmadas
  Confirmed --> [*]
  Cancelled --> [*]
```

Em `Cancelling`, o Orders pede a devolução do estoque e, se preciso, do pagamento, e repete o pedido até receber as confirmações. O prazo é de 5 minutos e pode ser mudado em `Orders:Deadline`.

## Como rodar

Você precisa do Docker e do SDK do .NET 10.

```bash
dotnet run --project deploy/Setup   # gera as senhas locais, uma única vez
docker compose up --build
```

- API de pedidos: <http://localhost:8080/health/ready>
- Grafana: <http://localhost:3000>

Para criar um pedido e consultar o resultado (em Bash; no Windows, use o Git Bash):

```bash
curl -i http://localhost:8080/orders \
  -H 'Idempotency-Key: meu-pedido-1' -H 'Content-Type: application/json' \
  -d '{"items":[{"sku":"CADERNO-96","quantity":2},{"sku":"LAPIS-HB","quantity":10}]}'

curl http://localhost:8080/orders/ID_DO_PEDIDO
```

A resposta é 202 com o id do pedido. Repetir a chamada com a mesma chave devolve o mesmo pedido, e mudar o conteúdo sem mudar a chave devolve 422. A consulta mostra o status e a linha do tempo.

| SKU | Produto | Preço | Estoque inicial |
|---|---|---|---|
| `CADERNO-96` | Caderno pautado, 96 folhas | 18,90 | 500 |
| `CANETA-AZUL` | Caneta esferográfica azul | 2,50 | 2000 |
| `LAPIS-HB` | Lápis preto HB | 1,75 | 2000 |
| `MARCA-TEXTO` | Marca-texto amarelo | 6,40 | 300 |
| `REGUA-30CM` | Régua de 30 cm | 4,30 | 5 |

Peça 6 réguas para ver um pedido cancelado por falta de estoque. Para ver um pagamento recusado e o estoque devolvido, troque o modo do gateway e faça outro pedido (volte com `GATEWAY_MODE=Approve`):

```bash
GATEWAY_MODE=Decline docker compose up -d fake-gateway
```

O gateway também simula lentidão e erro. No erro, ele cobra e responde 503, o pior caso para quem chama. Este exemplo demora 2 segundos e falha em metade das chamadas (para voltar ao normal, rode sem as variáveis):

```bash
GATEWAY_LATENCY=00:00:02 GATEWAY_ERROR_RATE=0.5 docker compose up -d fake-gateway
```

Se uma porta estiver em uso, defina `ORDERS_PORT` ou `GRAFANA_PORT`. Para apagar tudo, inclusive os dados, use `docker compose down -v`.

## Painel e trace

O painel fica em <http://localhost:3000/d/order-saga>. Ele mostra os pedidos por status, a duração, as tentativas, as mensagens mortas e o estado do gateway.

![Painel no Grafana com pedidos, duração, falhas, mensagens mortas e gateway](docs/images/painel.png)

A subida no meio da imagem é um teste em que o gateway respondeu só erro por 45 segundos, com pedidos chegando: os 59 pedidos do teste foram confirmados, com uma cobrança cada. O cancelado e as falhas do Inventory são de verificações feitas antes, no mesmo ambiente.

Cada pedido tem um único trace, do `POST /orders` até a última mensagem, passando pelos três serviços. Para vê-lo, abra **Explore** no Grafana, escolha **Tempo** e procure por `POST /orders`.

## Teste de caos

Com o ambiente no ar, um comando derruba partes do sistema enquanto chegam 3 pedidos por segundo, e depois confere cada pedido nos quatro bancos:

```bash
dotnet run --project chaos/ChaosRunner -c Release
```

1. Mata o Payments (`docker kill`) no meio de cobranças, algumas já feitas no gateway e ainda sem resultado gravado.
2. Religa o Payments depois de 75 segundos.
3. Mata o RabbitMQ por 20 segundos. A API continua aceitando pedidos.
4. Religa o RabbitMQ, espera todos os pedidos terminarem e confere.

Durante o teste, o gateway cobra e responde erro em 10% das chamadas. Ele passa se:

- todo pedido aceito existe e terminou, e nenhum a mais foi criado;
- todo pedido confirmado tem uma única cobrança, com o valor certo, e o estoque reservado;
- todo pedido cancelado tem saldo zero no gateway e o estoque devolvido;
- nenhuma cobrança ficou sem pedido, nenhuma mensagem morreu nem ficou parada nas filas ou nos bancos, e o estoque fecha;
- o PostgreSQL não recusou conexões, e nenhum serviço se encerrou sozinho.

Resultados de 28/12/2026, com duas execuções seguidas num ambiente novo e uma terceira, em outro ambiente novo, com os contêineres limitados a 2 CPUs:

| | 1 | 2 | 2 CPUs |
|---|---|---|---|
| Pedidos aceitos | 528 | 528 | 529 |
| Aceitos com o Payments fora do ar | 228 | 228 | 228 |
| Aceitos com o RabbitMQ fora do ar | 60 | 60 | 60 |
| Chamadas à API que falharam | 0 | 0 | 0 |
| Cobranças em curso quando o Payments caiu | 16 | 16 | 8 |
| Confirmados | 407 | 409 | 276 |
| Cancelados com cobrança estornada | 73 | 68 | 230 |
| Cancelados sem cobrança | 48 | 51 | 23 |
| **Pedidos perdidos** | **0** | **0** | **0** |
| **Cobranças em dobro** | **0** | **0** | **0** |
| **Cancelados com valor retido** | **0** | **0** | **0** |
| Mensagens mortas | 0 | 0 | 0 |
| Da volta do RabbitMQ até o último pedido terminar | 21 s | 21 s | 50 s |

Máquina: AMD Ryzen 7 5700X (16 threads), 15,6 GiB de memória para o Docker 29.6.2, Windows 11. Os pedidos chegam por 20 segundos depois da volta do RabbitMQ, então 21 segundos é quase o mínimo possível.

**Os cancelados vêm do teste, e não do uso normal.** O prazo do pedido cai de 5 minutos para 1, para que a queda do Payments seja maior que ele. É isso que obriga o sistema a estornar.

**O que ele não prova:** que um pedido cobrado durante a queda do Payments seja confirmado depois, porque com esse prazo ele vence antes. Disso cuida `PaymentsCrashTests`. Ele também não derruba o PostgreSQL nem dois componentes ao mesmo tempo; a queda do banco junto com a do RabbitMQ está em `DoubleOutageTests`.

**O que ele encontrou.** As primeiras execuções acharam dois defeitos: ao recuperar o atraso, os serviços esgotavam as conexões do PostgreSQL, e o Payments podia prender mensagens até ser reiniciado. O primeiro foi corrigido com um limite de 10 conexões por pool, e o segundo, com o reinício descrito no ADR 7. Os números acima são de depois da correção.

O teste leva cerca de 3 minutos e meio e devolve o ambiente ao normal. Se for interrompido à força, use `docker compose up -d`. Cada execução usa uns 520 pedidos; quando o estoque não basta para mais uma, ele avisa e pede para recriar o ambiente. O CI o roda a cada PR.

### No Kubernetes

Com o [cluster](#kubernetes-local) no ar:

```bash
dotnet run --project chaos/ChaosRunner -c Release -- --kubernetes
```

O roteiro e as conferências são os mesmos, com uma parte a mais no começo: ele atualiza o Orders, o Payments e o Inventory, um por vez, enquanto chegam 3 pedidos por segundo. Só passa se, em cada atualização:

- a API aceitou pedidos e nenhuma chamada falhou;
- o processo antigo se encerrou sozinho, em menos de 30 segundos;
- todos os pedidos feitos nesse período foram confirmados antes da primeira queda, menos os que não tinham estoque.

Resultados de 28/12/2026, na mesma máquina, com duas execuções seguidas num cluster novo e uma terceira, em outro cluster novo, limitado a 2 CPUs:

| | 1 | 2 | 2 CPUs |
|---|---|---|---|
| Pedidos aceitos | 698 | 713 | 728 |
| Aceitos na atualização do Orders | 45 | 48 | 54 |
| Aceitos na atualização do Payments | 44 | 51 | 48 |
| Aceitos na atualização do Inventory | 49 | 55 | 46 |
| Aceitos com o Payments fora do ar | 227 | 227 | 228 |
| Aceitos com o RabbitMQ fora do ar | 60 | 61 | 60 |
| **Chamadas à API que falharam** | **0** | **0** | **0** |
| Cobranças em curso quando o Payments caiu | 5 | 5 | 5 |
| Confirmados | 342 | 445 | 426 |
| Cancelados com cobrança estornada | 189 | 188 | 232 |
| Cancelados sem cobrança | 167 | 80 | 70 |
| **Pedidos perdidos** | **0** | **0** | **0** |
| **Cobranças em dobro** | **0** | **0** | **0** |
| **Cancelados com valor retido** | **0** | **0** | **0** |
| Mensagens mortas | 0 | 0 | 0 |
| Da volta do RabbitMQ até o último pedido terminar | 71 s | 46 s | 52 s |

**Por que demora mais que no Compose.** A explicação provável é o limite de 1 CPU que cada serviço tem no cluster. O Wolverine trata ao mesmo tempo tantas mensagens quantas CPUs enxerga, com um mínimo de 5: aqui são 5, e no Compose, nesta máquina, 16. Com isso, o atraso da queda levaria mais tempo para ser vencido, e mais pedidos passariam do prazo de 1 minuto do teste. O cluster não foi medido sem esse limite. A primeira execução levou uns 20 segundos a mais que as outras para isso, por um motivo que não foi identificado.

**O que ele não prova:** que duas versões diferentes do código convivem. A atualização troca o processo por outro com a mesma imagem, então uma mudança incompatível de tabela ou de mensagem passaria.

O teste leva cerca de 5 minutos. Se for interrompido à força, use `kubectl --context kind-order-saga apply -k deploy`.

## Kubernetes local

Você precisa também do [kind](https://kind.sigs.k8s.io) 0.33 e do `kubectl`, que vem com o Docker Desktop. O cluster usa outras portas, então pode ficar no ar junto com o Compose.

```bash
dotnet run --project deploy/Setup   # se a pasta deploy/.secrets ainda não existe
docker compose build
kind create cluster --config deploy/kubernetes/kind.yaml
kind load docker-image --name order-saga order-saga/orders:local order-saga/inventory:local order-saga/payments:local order-saga/fake-gateway:local
kubectl --context kind-order-saga apply -k deploy
kubectl --context kind-order-saga -n order-saga wait --for=condition=Available deployment --all --timeout=6m
```

- API de pedidos: <http://localhost:8081/health/ready>
- Grafana: <http://localhost:3001/d/order-saga>

O `kind create cluster` muda o contexto atual do `kubectl`. Por isso os comandos daqui dizem sempre `--context kind-order-saga`.

Para publicar uma mudança no código, construa a imagem, carregue-a no cluster e atualize o serviço. O pod novo fica pronto antes de o antigo sair:

```bash
docker compose build orders
kind load docker-image --name order-saga order-saga/orders:local
kubectl --context kind-order-saga -n order-saga rollout restart deployment/orders
```

Cada pod roda sem root e sem privilégios, com `requests` e limites. Ele só recebe conexões de quem precisa falar com ele, e uma regra impede que saia do cluster. Este script confere os manifests e tenta conexões entre os pods, com o nó e com a máquina (precisa de Python 3):

```bash
python tests/kubernetes/check_isolation.py
```

Para apagar o cluster e os dados, use `kind delete cluster --name order-saga`. Depois, escolha de novo o contexto que você usava, com `kubectl config use-context`.

## Reprocessar mensagens mortas

Uma mensagem que esgota as tentativas, ou que é inválida, fica guardada por 30 dias no banco do serviço que a recebeu. O exemplo é do Inventory; para os outros serviços, troque `inventory` e `Inventory`.

1. Veja o que morreu e por quê:

   ```bash
   docker compose exec postgres psql -U postgres -d inventory -c \
     "SELECT id, message_type, exception_type, exception_message, sent_at, replay_count FROM wolverine.wolverine_dead_letters ORDER BY sent_at"
   ```

2. Corrija a causa. Sem isso, a mensagem só volta para as mortas.
3. Reprocesse as que falharam pelo mesmo motivo, com o `exception_type` da consulta:

   ```bash
   docker compose exec inventory dotnet OrderSaga.Inventory.dll storage replay -t Microsoft.EntityFrameworkCore.DbUpdateException
   ```

4. Repita a consulta. O comando diz que deu certo mesmo quando nenhuma mensagem combina com o tipo. Se uma continuar na lista por alguns minutos, procure `duplicate key` no log do serviço: outra mensagem com o mesmo id ainda está sendo guardada, e a morta volta quando ela sair. Enquanto isso, o serviço também não recupera mensagens paradas depois de uma queda. Se demorar, desista de reprocessar aquela mensagem, com o `id` da consulta:

   ```bash
   docker compose exec postgres psql -U postgres -d inventory -c \
     "UPDATE wolverine.wolverine_dead_letters SET replayable = false WHERE id = 'ID_DA_MENSAGEM'"
   ```

Repetir uma mensagem não cobra nem reserva duas vezes. Mas o prazo do pedido continua valendo: depois dos 5 minutos, ele já foi cancelado, e a mensagem reprocessada é ignorada.

- Sem `-t`, voltam todas, inclusive as inválidas.
- **`storage clear` e `storage rebuild` apagam mensagens.** Não fazem parte deste procedimento.

## Testes

```bash
dotnet test --solution OrderSaga.slnx
```

Os testes de integração sobem PostgreSQL e RabbitMQ reais com Testcontainers, montados com os mesmos arquivos do Docker Compose.

Com o ambiente do Compose no ar, este script confere o trace, o painel e o reprocessamento (precisa de Python 3). Ele cria pedidos, faz toda reserva de estoque falhar por alguns segundos e reprocessa as mensagens mortas do Inventory com esse tipo de erro. Se for interrompido, rode de novo: ele desfaz a falha ao começar.

```bash
python tests/compose/check_observability.py
```

## Decisões

- [ADR 1: Wolverine para mensageria](docs/adr/0001-wolverine-para-mensageria.md)
- [ADR 2: Saga orquestrada](docs/adr/0002-saga-orquestrada.md)
- [ADR 3: Idempotência por chave de negócio](docs/adr/0003-idempotencia-por-chave-de-negocio.md)
- [ADR 4: O Orders depende do broker para iniciar](docs/adr/0004-orders-depende-do-broker-para-iniciar.md)
- [ADR 5: Cobrança em duas transações](docs/adr/0005-cobranca-em-duas-transacoes.md)
- [ADR 6: Tentativas em camadas e circuit breaker](docs/adr/0006-tentativas-em-camadas-e-circuit-breaker.md)
- [ADR 7: Encerrar o serviço quando o RabbitMQ volta com um consumidor pausado](docs/adr/0007-encerrar-com-consumidor-pausado.md)
- [ADR 8: Kubernetes local com kind, Kustomize e atualização sem parada](docs/adr/0008-kubernetes-local-com-kind.md)

O modelo de segurança está em [SECURITY.md](SECURITY.md).

## Limitações conhecidas

- A API não tem login e só atende na própria máquina.
- Um serviço que inicia com o RabbitMQ fora do ar espera por ele antes de atender. Depois de iniciado, segue funcionando se o broker cair.
- Se o Orders cair de repente, os pedidos que ele não terminou de enviar esperam pouco mais de um minuto até outra instância assumir.
- Se o broker ficar fora do ar por mais tempo que o prazo, os pedidos em andamento são cancelados.
- Se um consumidor estiver pausado, por falha do banco ou excesso de mensagens, e o RabbitMQ cair enquanto isso, o serviço se reinicia quando o RabbitMQ volta, por causa de um defeito do Wolverine (ADR 7).
- `DoubleOutageTests`, que derruba o banco do Payments e o RabbitMQ ao mesmo tempo, falhou uma vez no CI: 19 de 150 cobranças não terminaram em 3 minutos. Um defeito com o mesmo sintoma foi encontrado e corrigido: um serviço que reiniciava podia prender mensagens agendadas para sempre. O log do CI não permite provar que a causa foi essa.
- Se o banco falhar bem quando uma mensagem agendada vence com o consumidor pausado, ela talvez fique parada até o serviço reiniciar. O log de um teste sugere isso, mas ainda não foi confirmado.
- Depois de uma queda do Payments maior que o prazo, os pedidos vencidos são cobrados e estornados em seguida, porque a cobrança está na frente do cancelamento na fila. Nada fica retido, mas o cliente veria os dois lançamentos.
- Enquanto o gateway ou o estoque não responderem, um pedido em cancelamento fica em `Cancelling`. O painel muda de cor depois de 1 minuto, mas não envia alerta.
- O reprocessamento escolhe as mensagens pelo tipo do erro, e não uma a uma.
- Traces, métricas e logs ficam só no contêiner do Grafana e se perdem quando ele é recriado.
- PostgreSQL, RabbitMQ e cada serviço têm uma única instância, também no Kubernetes. A atualização do PostgreSQL ou do RabbitMQ interrompe quem depende deles.
- A atualização sem parada foi testada com a mesma versão do código, e não entre versões diferentes.

## Uso de IA

O código é escrito com agentes de IA dentro do [AI Project Template](https://github.com/brunoSaliba/ai-project-template): plano com critérios de aceite e threat model, aprovação humana antes do código, revisão independente e merge humano. Os planos e as revisões ficam em `.tasks/`.

Vêm do template, e não deste projeto: `.ai/`, `tools/`, `AGENTS.md`, `CHANGELOG.md`, `VERSION` e os arquivos soltos de `docs/`. Os ADRs em `docs/adr/` são daqui.

## Summary in English

Order processing for a fictional online store: three .NET 10 services connected through RabbitMQ, designed so that no accepted order is lost and no order is charged twice when a service or the broker fails. The whole order flow works: stock reservation, payment and compensation, coordinated by a saga with a deadline and retries that do not give up. It relies on a transactional outbox, idempotent consumers and a payment step that never treats an unknown result as a refusal. Calls to the payment gateway are protected by quick retries, a circuit breaker and scheduled retries. A Grafana dashboard and end-to-end traces show what is going on, and dead messages can be replayed with a documented command. A chaos test kills the payment service and the broker while orders keep arriving, then checks every order against the four databases: in the measured runs, no order was lost, none was charged twice and no money was held on a cancelled order. The same test runs on a local Kubernetes cluster (kind), where it first replaces each service through a rolling update, with orders arriving and no failed API call. Pods run without root, with probes, resource limits and network policies that a script verifies. The results and the commands that reproduce them are above.

## Licença

[MIT](LICENSE)
