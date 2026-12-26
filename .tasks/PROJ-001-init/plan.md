# Plan: PROJ-001 — base do dotnet-order-saga

## Goal and acceptance criteria

**Problema.** Um pedido passa por três serviços. Se um deles, ou o broker, cair no meio, o cliente pode ser cobrado duas vezes ou o pedido pode sumir. O projeto mostra como evitar isso com outbox, saga e consumo idempotente.

**Leitores.** Recrutadores técnicos e entrevistadores. O autor precisa saber explicar cada decisão, então código claro vale mais que abstração.

**Critérios do produto.** Cada etapa cita os que entrega.

| ID | Critério | Etapa |
|---|---|---|
| A1 | Pedido aceito com o RabbitMQ fora do ar segue o fluxo quando ele volta, inclusive se o Orders iniciou sem o broker | 1 |
| A2 | Repetir `POST /orders` com a mesma chave e o mesmo corpo devolve o mesmo pedido, inclusive em chamadas simultâneas. Corpo diferente recebe 422; sem a chave, 400 | 1 |
| A3 | Comando repetido não reserva, devolve, cobra nem estorna de novo, mesmo com outro id de mensagem | 1 (reserva), 2 (demais) |
| A4 | Pedidos simultâneos pelo último item não deixam o estoque negativo | 1 |
| A5 | Sem saldo, pagamento recusado ou prazo vencido: o pedido termina `Cancelled`, com estoque devolvido e nenhum valor retido | 2 |
| A6 | Se Payments cair depois de cobrar e antes de gravar o resultado, a nova tentativa não gera segunda cobrança | 2 |
| A7 | Cobrança e cancelamento em qualquer ordem de chegada terminam sem valor retido | 2 |
| A8 | `GET /orders/{id}` mostra status e linha do tempo | 1 |
| A9 | Mensagem que esgota as tentativas fica guardada como morta (etapa 1) e pode ser reprocessada por um procedimento documentado (etapa 3) | 1 e 3 |
| A10 | Um único trace acompanha o pedido pelos três serviços, através do RabbitMQ | 3 |
| A11 | Painel no Grafana com pedidos por status, duração da saga, tentativas e mensagens mortas | 3 |
| A12 | O teste de caos derruba Payments e o RabbitMQ, religa tudo e confere, dentro de um prazo declarado: todo pedido em estado final; `Confirmed` com exatamente uma cobrança; `Cancelled` com saldo zero e sem reserva; estoque inicial = disponível + vendido | 4 |
| A13 | O teste de caos passa no Kubernetes local, inclusive durante a atualização de um serviço | 5 |

**Critérios desta tarefa.** Só a base, sem regra de negócio:

- B1: um clone limpo sobe com dois comandos: `dotnet run --project deploy/Setup`, que gera os segredos locais, e `docker compose up`.
- B2: os quatro serviços respondem em `/health/live` e `/health/ready`. O segundo falha sem o banco, mas não sem o broker, porque o outbox cobre essa queda.
- B3: o CI roda build, testes, auditoria de pacotes, varredura de imagem e de segredos, e inicia as imagens em modo de produção. CodeQL entra quando o repositório ficar público; até lá, valem os analisadores do .NET com avisos tratados como erro.

**Fora do escopo.** Interface gráfica, login, pagamento real, outro broker, Kubernetes em nuvem e deploy em servidor.

## Architecture

```mermaid
flowchart LR
  C[Cliente] -->|HTTP| O[Orders: API e saga]
  O <-->|RabbitMQ| I[Inventory]
  O <-->|RabbitMQ| P[Payments]
  P -->|HTTP + Polly| G[Fake gateway]
  O --- DO[(orders)]
  I --- DI[(inventory)]
  P --- DP[(payments)]
  G --- DG[(gateway)]
```

Uma instância de PostgreSQL com quatro bancos lógicos. Nenhum serviço lê o banco de outro.

### Fluxo

1. `POST /orders` valida, calcula o total com o preço do catálogo (nunca o enviado pelo cliente) e grava pedido, chave de idempotência, saga, prazo e mensagem na mesma transação. Responde 202.
2. A saga envia `ReserveStock`. Sem saldo, o pedido é cancelado.
3. Com estoque, a saga envia `ChargePayment`. Aprovado, o pedido é confirmado.
4. Recusado, a saga envia `ReleaseStock` e espera a confirmação.
5. O prazo conta desde a criação do pedido. Ao vencer, a saga envia `ReleaseStock` e `CancelPayment` e espera as duas confirmações.

| Estado | Mensagem | Novo estado e ação |
|---|---|---|
| `Pending` | `StockReserved` | `AwaitingPayment`; envia `ChargePayment` |
| `Pending` | `StockRejected` | `Cancelled` |
| `AwaitingPayment` | `PaymentApproved` | `Confirmed` |
| `AwaitingPayment` | `PaymentDeclined` | `Cancelling`; envia `ReleaseStock` |
| `Pending`, `AwaitingPayment` | prazo vencido | `Cancelling`; envia `ReleaseStock` e `CancelPayment` |
| `Cancelling` | `StockReleased`, `PaymentCancelled` | `Cancelled` quando todas as confirmações pedidas chegarem |
| `Cancelling` | reenvio agendado | Repete os comandos ainda sem confirmação |
| Qualquer outra combinação, ou saga já concluída | | Ignora e registra no log |

Pedido, linha do tempo e saga mudam na mesma transação.

### Decisões que evitam os erros difíceis

- **Idempotência por chave de negócio.** O inbox do Wolverine descarta repetições pelo id da mensagem e, por padrão, só lembra dele por 5 minutos. Por isso Inventory e Payments guardam uma linha permanente por `OrderId`. Um comando repetido não muda nada e reenvia a resposta gravada.
- **Estoque.** A linha do pedido fica `Reserved`, `Rejected` ou `Released`. A reserva trava os produtos em ordem fixa, confere todos e só então baixa, o que evita saldo negativo, reserva parcial e deadlock. A devolução só soma estoque na passagem `Reserved → Released`. Se chegar antes da reserva, grava `Released` e bloqueia a reserva atrasada.
- **Cobrança em duas transações.** Payments grava `Pending`, chama o gateway fora de transação e depois grava o resultado, somente se a linha ainda estiver `Pending`. A chave enviada ao gateway é o `OrderId`, então uma queda no meio repete a chamada e recebe o resultado original.
- **Cancelamento em qualquer ordem.** `CancelPayment` marca a linha como `Cancelling`, criando-a se preciso, anula a chave no gateway e grava `Cancelled`. O gateway processa uma operação por chave de cada vez e guarda a anulação para sempre: estorna o que foi cobrado e recusa cobrança atrasada com a resposta `voided`, diferente de `declined`.
- **Compensação não desiste.** Enquanto o pedido estiver `Cancelling`, a saga reenvia os comandos sem confirmação, com intervalo crescente até um teto. Uma mensagem morta não deixa o pedido preso, e um alerta no painel mostra cancelamentos demorados.
- **Resultado desconhecido não é recusa.** Timeout no gateway mantém o pagamento `Pending` e gera nova tentativa. Só uma resposta explícita recusa o pagamento. Se as tentativas acabarem, o prazo do pedido cancela e anula.
- **Mensagens mortas no banco.** Cada serviço guarda as suas no próprio PostgreSQL, onde a ferramenta do Wolverine consegue reprocessar, com retenção definida em configuração. Reprocessar depois do cancelamento é seguro pelas regras acima.
- **Transações explícitas.** Inventory e Orders usam uma transação por mensagem. Os passos do Payments que chamam o gateway ficam fora da transação automática.
- **Concorrência na saga.** `Version` como token de concorrência, com nova tentativa em caso de conflito.
- **Histórico separado da saga.** O Wolverine apaga a saga concluída. Pedido e linha do tempo ficam em tabelas próprias.

### Execução

- Um passo de preparação separado aplica as migrations do EF, as tabelas do Wolverine e as filas. Em execução, a criação automática fica desligada e cada serviço usa um usuário de banco sem permissão de DDL.
- No RabbitMQ, cada serviço publica só nas próprias exchanges nomeadas. A fila de resposta automática do Wolverine fica desligada.
- O Wolverine 7 usa, por padrão, código pré-gerado em produção. O build da imagem roda `codegen write`.
- Logs, métricas e traces saem por OTLP para um contêiner Grafana LGTM, só para uso local.
- Cópia de segurança e restauração não se aplicam: todos os dados são fictícios e descartáveis.

### Estrutura

```text
src/  Contracts  ServiceDefaults  Orders  Inventory  Payments  FakeGateway
tests/  UnitTests  IntegrationTests
chaos/  ChaosRunner (console .NET, funciona no Windows e no Linux)
deploy/  Setup  postgres  rabbitmq  grafana  k8s
docs/adr/
```

`Contracts` é compartilhado pelos três serviços. Num sistema com equipes separadas, eu publicaria um pacote versionado; aqui a simplicidade vence.

### ADRs desta tarefa

1. Wolverine no lugar de MassTransit e do cliente RabbitMQ puro.
2. Saga orquestrada no Orders, e não coreografia.
3. Idempotência por chave de negócio, com anulação no gateway.

## Threat model

- **Dados.** Todos fictícios. Pedidos e pagamentos simulados são `Internal`. Credenciais locais de banco e broker são `Restricted`.
- **Entradas controladas por terceiros.** `POST /orders`, `GET /orders/{id}`, mensagens nas filas e respostas do gateway.
- **Fronteiras.** Computador local → API; serviço → broker; serviço → banco; Payments → gateway.

| # | Invariante | Ameaça | Controle | Evidência |
|---|---|---|---|---|
| S1 | Chave de idempotência nunca devolve o resultado de outro corpo | Reuso ou colisão de chave | Hash do pedido já interpretado, e não do JSON bruto, gravado com a chave, restrição única, tamanho limitado | Teste negativo, etapa 1 |
| S2 | O cliente não define preço, total nem status | Corpo adulterado | Preço do catálogo, campos desconhecidos recusados, limites de itens e quantidade | Teste negativo, etapa 1 |
| S3 | Mensagem inválida não altera estado nem trava a fila | Mensagem malformada ou forjada | Validação no consumidor, tentativas limitadas, mensagens mortas | Teste negativo, etapa 1 |
| S4 | Um serviço só acessa o próprio banco e as próprias filas | Credencial de um serviço vazada | Usuário por serviço no PostgreSQL e no RabbitMQ, com permissão mínima de leitura, escrita e criação | Testes negativos na base: ler outro banco, executar DDL e publicar na exchange de outro serviço |
| S5 | Segredo não aparece em Git, imagem ou log | Vazamento | Compose secrets gerados localmente, gitleaks no CI, sem log de cabeçalhos ou connection string | Teste de log e gitleaks, base |
| S6 | Nada fica acessível fora da máquina | API ou gateway sem login expostos na rede | Portas publicadas só em `127.0.0.1`; banco, AMQP e gateway sem porta no host; gateway numa rede só com o Payments | Teste sobre o Compose, base; mesma verificação no kind, etapa 5 |

- **Contêineres e CI.** Usuário sem root, sistema de arquivos só leitura onde possível, Actions fixadas por SHA e permissões mínimas no workflow.
- **Risco residual aceito.** Sem login, quem tem acesso à máquina local cria e consulta pedidos, inclusive de outra pessoa se souber o id. Sem TLS entre contêineres. Um serviço comprometido ainda pode enviar mensagens válidas nas filas que ele já usa. Publicar o sistema na internet exige rever este modelo.

## Repository write scope

`src/`, `tests/`, `deploy/`, `docs/`, `.github/`, `.memory-bank/`, `.config/`, `README.md`, `SECURITY.md`, `CHANGELOG.md`, `VERSION`, `LICENSE`, `.gitignore`, `.gitattributes`, `.dockerignore`, `.editorconfig`, `.env.example`, `.gitleaks.toml`, `Directory.Build.props`, `Directory.Packages.props`, `NuGet.config`, `global.json`, `OrderSaga.slnx`, `Dockerfile`, `docker-compose.yml`

Ação externa: abrir e atualizar o PR desta tarefa neste repositório.

## Ordered tasks and tests

**Nesta tarefa (PROJ-001):**

1. Solução, projetos, versões centralizadas e lock files. Evidência: build sem avisos.
2. `ServiceDefaults`: health checks, OpenTelemetry e log estruturado. Teste: B2.
3. `deploy/Setup` (gera segredos), PostgreSQL e RabbitMQ com um usuário por serviço, e o passo de preparação. Testes: S4.
4. Dockerfile e Compose. Testes: S5 e S6. B1 conferido manualmente num clone limpo.
5. CI (B3) e `nuget` e `docker` no Dependabot.
6. README inicial, `SECURITY.md`, ADRs 1 a 3 e Memory Bank.

**Depois, uma tarefa `FEATURE`, um Plan Gate curto e um PR por etapa:**

| Etapa | Entrega | Critérios |
|---|---|---|
| 1. Pedido e estoque | API, outbox, início da saga, reserva, validação, tentativas e mensagens mortas | A1 a A4, A8, A9 (guardar), S1 a S3 |
| 2. Pagamento e compensação | Payments, gateway, prazo, cancelamento, estorno | A3, A5 a A7 |
| 3. Falhas e observabilidade | Polly completo, reprocessamento, traces, métricas, painel | A9 (reprocessar), A10, A11 |
| 4. Prova | Teste de caos, README final com números medidos | A12 |
| 5. Kubernetes local | Manifests com kind, probes, requests e limits | A13, S6 |

**Estratégia de testes.** A saga é testada como código puro. A integração usa Testcontainers com PostgreSQL e RabbitMQ reais. Um teste por critério e um negativo por invariante.

**Autoria.** Antes da etapa 2, o autor decide se escreve a saga e o consumo idempotente do Payments. Nesse caso, o agente entrega contratos e testes e só revisa.

## Dependency / supply-chain changes

- **Ecossistemas:** NuGet, Docker e GitHub Actions. Dependabot semanal agrupado, sem versões maiores automáticas e sem merge automático.
- **Pacotes principais:** WolverineFx 7.4 (MIT) com os pacotes RabbitMQ, PostgreSQL, EF Core e RuntimeCompilation (só para gerar código); EF Core 10 com Npgsql; Microsoft.Extensions.Http.Resilience (Polly); OpenTelemetry; xUnit e Testcontainers.
- **Licença:** MassTransit 9 é comercial. O 8 é Apache 2.0, com atualizações de segurança prometidas só até o fim de 2026.
- **Runtime:** .NET 10.
- As versões exatas são fixadas na implementação, depois de conferir compatibilidade e vulnerabilidades conhecidas.

## Artifact review

Revisão independente em 26/12/2026: `CHANGES_REQUESTED`, com 4 achados altos, 7 médios e 5 baixos. Todos foram tratados neste plano pelo autor. As correções não passaram por uma segunda revisão independente.
