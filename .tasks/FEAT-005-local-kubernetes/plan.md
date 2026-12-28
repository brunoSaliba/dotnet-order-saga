# Plan: etapa 5 — Kubernetes local

Complementa os planos aprovados em `PROJ-001` e `FEAT-001` a `FEAT-004`. O que está lá e não é citado aqui continua valendo. É a última etapa do projeto.

## Goal and acceptance criteria

Rodar o mesmo sistema num Kubernetes local e provar que ele mantém as garantias quando o cluster derruba, religa e atualiza os serviços.

- A13: o teste de caos passa no cluster kind, com as mesmas conferências do A12 e os mesmos limites de tempo. Além de derrubar o Payments e o RabbitMQ, ele troca Orders, Payments e Inventory por uma nova revisão enquanto chegam pedidos, um de cada vez, e exige:
  - nenhuma chamada à API com falha durante as trocas;
  - em cada troca, pelo menos um pedido aceito, um pod novo e o antigo encerrado por conta própria, em menos de 30 segundos. Aos 60, o cluster o mataria;
  - todo pedido aceito durante as trocas termina `Confirmed` antes da primeira queda, ou `Cancelled` com a reserva `Rejected`, que é a falta de estoque. Sem isto, uma mensagem perdida na troca do Payments ou do Inventory passaria despercebida, porque o prazo cancelaria o pedido.
- A17: um clone limpo sobe no cluster com os comandos do README, e os quatro serviços e o Grafana ficam prontos. O CI segue os mesmos comandos.
- A18: todo contêiner tem `requests` de CPU e memória e limite de memória. Os que ficam em execução têm readiness, e os quatro serviços têm também startup, liveness e limite de 1 CPU.
- S6, no cluster: a máquina publica três portas, todas em `127.0.0.1`: a API de pedidos, o Grafana e a API do Kubernetes, que o kind exige e que pede credencial. Nenhum pod alcança outro pod do projeto que não alcançava no Compose.
- O README traz os números medidos no cluster e o comando que os reproduz.

**O que o teste não prova:** que duas versões diferentes do código convivem. A troca cria pods novos com a mesma imagem, o que exercita tudo que o Kubernetes faz numa atualização, menos a diferença entre versões. A regra para isso, migration e mensagem compatíveis com a versão anterior, vai para o README como limitação.

**Fora do escopo:** nuvem, Helm, Ingress, TLS, mais de uma cópia de cada serviço, escala automática, alta disponibilidade do PostgreSQL e do RabbitMQ, e mudança em `src/`. Se o teste achar um defeito em `src/`, o trabalho volta ao planejamento.

**Autoria.** Como nas etapas anteriores: o agente escreve, e o autor revisa no PR.

## Decisions for the Plan Gate

| Decisão | Escolha | Motivo e custo |
|---|---|---|
| O que conta como atualização | Uma nova revisão com a mesma imagem (`kubectl rollout restart`) | É o mesmo mecanismo de uma versão nova. Alternativa: construir a versão anterior da `main` e atualizar dela para a atual, o que também provaria que as duas convivem. Custo: mais uns 2 minutos de CI, e o teste passaria a falhar sempre que uma mudança não fosse compatível, o que hoje o projeto não promete |
| Como descrever o cluster | YAML puro e `kubectl apply -k deploy`, sem Helm | O Kustomize já vem no `kubectl`, gera os Secrets a partir de `deploy/.secrets` e reaproveita os arquivos do PostgreSQL, do RabbitMQ e do Grafana. Helm só compensaria com vários ambientes |
| Onde roda o `prepare` | Num init container de cada serviço | A migration roda antes de cada versão nova, sem passo manual, e as credenciais de criação só são montadas nele. Alternativa: um Job, que precisa ser apagado e recriado a cada atualização |
| Como atualizar | `maxSurge: 1`, `maxUnavailable: 0` e 5 segundos de espera antes de encerrar | O pod novo fica pronto antes de o antigo sair, e a espera deixa o cluster parar de mandar chamadas para ele. Custo: por alguns segundos, dois processos do mesmo serviço, e o `prepare`, com credenciais de criação, roda ao lado dos serviços no ar |
| Conexões do PostgreSQL | `max_connections=200`, só no cluster | A conta do A14 vale para uma cópia de cada serviço: 73. Trocar um serviço soma 21, e trocar todos ao mesmo tempo soma 73. São 146, que não cabem nas 97 disponíveis hoje e cabem em 197. O `prepare` termina antes de o serviço do mesmo pod iniciar, então não soma |
| Como o teste fala com o cluster | Pelo `kubectl` de dentro do nó, com `docker exec order-saga-control-plane` | Não usa o `kubeconfig` do usuário nem o contexto atual dele. Continua valendo a ressalva do Compose: se `DOCKER_HOST` ou `DOCKER_CONTEXT` apontarem para outra máquina, o teste roda lá. Custo: só serve para o kind |
| Portas | 8081 para a API e 3001 para o Grafana | O Compose usa 8080 e 3000, e os dois ambientes podem coexistir |
| Seu `kubeconfig` | `kind create cluster` acrescenta o cluster a ele e muda o contexto atual | É o comportamento do kind. Todo comando do README, do CI e das mensagens do teste leva `--context kind-order-saga`, e os do kind, `--name order-saga`: sem o nome, o kind usaria outro cluster. `kind delete cluster --name order-saga` remove a entrada, mas não volta ao contexto anterior: você precisa escolhê-lo de novo |
| Imagens repetidas | PostgreSQL, RabbitMQ e Grafana aparecem no Compose e no cluster, e um teste exige o mesmo digest | Os ambientes não se afastam. Custo: um PR do Dependabot que mude o Compose falha até alguém copiar o digest para o manifest |
| CI | Um job novo, em paralelo, no PR e na `main`, fora da execução semanal | Uma mudança que quebre o cluster aparece no PR. Custo: cerca de 11 minutos de máquina por execução, num repositório privado com minutos limitados |

## Architecture

```mermaid
flowchart LR
  H[Máquina: 127.0.0.1] -->|8081| O
  H -->|3001| G
  subgraph kind[Nó do kind, namespace order-saga]
    O[Orders] <--> R[(RabbitMQ)]
    I[Inventory] <--> R
    P[Payments] <--> R
    P --> F[Fake gateway]
    O & I & P & F --> D[(PostgreSQL)]
    O & I & P --> G[Grafana]
  end
```

| Arquivo | Conteúdo |
|---|---|
| `deploy/kustomization.yaml` | Junta tudo e gera ConfigMaps e Secrets. Fica em `deploy/` porque o Kustomize não lê arquivos acima da própria pasta |
| `deploy/kubernetes/kind.yaml` | Um nó, imagem fixada por digest, portas em `127.0.0.1` |
| `deploy/kubernetes/*.yaml` | Namespace, PostgreSQL e RabbitMQ (StatefulSet com volume), Grafana, os quatro serviços (Deployment) e as NetworkPolicies |
| `chaos/ChaosRunner` | `IEnvironment`, com `ComposeEnvironment` e `KubernetesEnvironment`. `--kubernetes` escolhe o segundo. O roteiro e as conferências são os mesmos; a troca de versão só existe no cluster |
| `tests/kubernetes/check_isolation.py` | Confere S6, C4, C5 e A18 no cluster, e se as métricas chegam ao Grafana. Usa a imagem do PostgreSQL, já fixada, porque as dos serviços não têm shell. Os pods de teste nunca ficam prontos, para não receber pedidos de verdade, e são apagados no fim |

Os serviços não mudam. Pontos que o protótipo mostrou:

- as probes do Orders enviam `Host: localhost`, porque a API recusa outros nomes;
- a startup probe espera 150 segundos, porque um serviço sem o RabbitMQ espera até 2 minutos antes de desistir (ADR 4);
- as probes dos serviços repetem a regra do Compose: a readiness depende só do banco. Com o RabbitMQ fora, a API continua recebendo pedidos;
- `enableServiceLinks: false`, para o cluster não criar variáveis como `RABBITMQ_PORT`, que o próprio RabbitMQ interpreta;
- todos os contêineres rodam sem root, inclusive PostgreSQL, RabbitMQ e Grafana, que no Compose usam o usuário da imagem.

### Roteiro no cluster

O do FEAT-004, com uma parte a mais depois dos primeiros 20 segundos: `kubectl rollout restart` de Orders, Payments e Inventory, um de cada vez. O teste espera o pod novo ficar pronto e o antigo terminar.

- **Derrubar:** zero cópias, esperar o pod ser marcado para exclusão, e só então SIGKILL no processo, direto no nó. O cluster não religa um pod marcado, e os 5 segundos de espera antes do encerramento garantem que ele ainda esteja trabalhando quando morre; o RabbitMQ ganha a mesma espera. O teste confere o código de saída 137 e que nenhum pod está no ar até religar. **Religar:** uma cópia.
- **Depois das trocas:** o teste espera os pedidos feitos até ali terminarem, por até 45 segundos, e só então derruba o Payments.
- **Reinícios:** o contador é do pod e some com ele. O teste o lê antes de cada queda e de cada troca, e no fim. Reinícios do `prepare` na subida não contam: ele repete até o banco responder.
- **Prazo e gateway do teste:** `kubectl set env`, só no contêiner do serviço, desfeito no fim. Interrompido à força, `kubectl apply -k deploy` volta ao normal, inclusive as cópias zeradas, porque todo manifest declara `replicas: 1`.

### Viabilidade

Testado em 28/12/2026 com um protótipo descartável, kind 0.33.0, Kubernetes 1.36.4 e as imagens da etapa 4, sem mudar código. A tabela é da primeira forma de derrubar e das primeiras regras de rede. O README usará só as medições da tarefa 4:

| | 16 CPUs | 2 CPUs |
|---|---|---|
| Pedidos aceitos | 641 | 648 |
| Aceitos durante as três trocas | 124 | 123 |
| Chamadas à API com falha | 0 | 0 |
| Aceitos com o Payments e com o RabbitMQ fora | 228 e 61 | 228 e 60 |
| Cobranças em curso na queda do Payments | 5 | 5 |
| Confirmados | 347 | 348 |
| Cancelados, com estorno e sem cobrança | 247 e 47 | 226 e 74 |
| Mensagens mortas, conexões recusadas, reinícios | 0 | 0 |
| Da volta do RabbitMQ até o último pedido terminar | 52 s | 53 s |

- Do cluster inexistente até tudo pronto, 3 minutos e 20 segundos com 2 CPUs, sem contar a construção das imagens. O teste de caos leva mais 4 minutos e 45 segundos.
- Os quatro serviços trocados ao mesmo tempo, com 2 CPUs e 10 pedidos por segundo: 400 aceitos, nenhuma falha, todos confirmados, o mais lento em 26 segundos, e pico de 70 conexões.
- Memória em uso no fim: serviços entre 74 e 100 MB, PostgreSQL 152 MB, RabbitMQ 111 MB e Grafana 963 MB.

- Com 16 CPUs, todos os pedidos feitos durante as trocas foram confirmados em até 2 segundos, menos os da régua.
- **Depois da revisão deste plano,** o protótipo ganhou a nova forma de derrubar e as regras de rede acima. O processo morreu com código 137, 150 milissegundos depois do pedido de zero cópias, e não foi religado. O teste de caos passou de novo com 16 CPUs, com 636 pedidos aceitos e nenhuma falha, ainda sem a conferência nova dos pedidos das trocas. A matriz de rede saiu como esperado, também pelo endereço do nó, e `kubectl apply` religou o RabbitMQ zerado.
- Um pod sem as restrições é recusado pelo cluster.
- O nó inteiro usou 4,3 GiB de memória.

## Threat model

- **Dados:** fictícios, `Internal`. As senhas locais passam a existir também como Secrets no cluster.
- **O que muda:** um segundo ambiente local, um programa que executa comandos dentro do nó, três portas em `127.0.0.1` e um job no CI que baixa um executável.

| # | Invariante | Controle | Evidência |
|---|---|---|---|
| S6 | Nada fica acessível fora da máquina, e o isolamento é o mesmo do Compose | `listenAddress` e `apiServerAddress` em `127.0.0.1`. NetworkPolicy que nega toda entrada e libera par a par: banco para os quatro serviços; RabbitMQ e telemetria para os três; gateway só para o Payments. A API de pedidos e a tela do Grafana só atendem de fora do cluster, inclusive pelo endereço do nó (`externalTrafficPolicy: Local`) | `check_isolation.py`: a lista exata de portas, e a matriz completa de conexões, permitidas e negadas, a partir de um pod com o rótulo de cada serviço, do Grafana e de um desconhecido. As permitidas são o controle: sem elas, um erro de DNS pareceria bloqueio. O Grafana e o desconhecido não têm nenhuma, então precisam antes resolver o nome do destino |
| C4 | Nenhum contêiner do projeto roda como root ou ganha privilégios | Namespace com o perfil `restricted` do Pod Security, em versão fixa, que recusa o pod. Os quatro serviços têm também o sistema de arquivos só para leitura | `check_isolation.py`: um pod sem as restrições é recusado, e o sistema de arquivos dos serviços é só para leitura |
| C5 | Um serviço em execução não vê credencial de criação, de outro serviço ou do cluster | Um Secret por contêiner, e o de criação só montado no `prepare`. `automountServiceAccountToken: false` | `check_isolation.py`: os volumes montados em cada contêiner em execução |
| C1 | O teste só atinge o cluster deste projeto | O nome do nó é fixo no código, e nenhum comando usa o `kubeconfig` do usuário | Teste unitário dos argumentos |
| C2 | O teste não altera os bancos | A mesma função de leitura, com `default_transaction_read_only` | Teste unitário dos argumentos, e a conferência ao iniciar |
| S5 | Nenhum segredo no Git nem na saída | `deploy/.secrets` continua ignorada pelo Git. O README e o CI nunca imprimem o resultado de `kubectl kustomize`, que contém as senhas | Leitura na revisão, e gitleaks |
| S7, S8 | No máximo uma cobrança; cancelado não retém valor | Já implementados | O teste de caos no cluster |

- **CI:** mesmas permissões, `contents: read`. O kind é baixado do GitHub oficial, na versão fixa, e conferido por SHA-256 antes de executar.
- **Risco residual:** o nó do kind é um contêiner privilegiado, como o kind exige. Quem escapasse de um pod chegaria perto do Docker da máquina; o perfil `restricted` reduz essa chance.
- **Troca de senhas:** o PostgreSQL só as lê ao criar o volume, e Secrets antigos ficam no cluster. O procedimento é recriar o cluster, com `--name order-saga`.
- **Risco residual:** quem controla o Docker da máquina lê os Secrets, que o cluster guarda sem criptografia. É o mesmo alcance de hoje sobre `deploy/.secrets`.
- **Risco residual:** hoje os comandos `prepare` terminam antes de os serviços iniciarem, e por isso dividem um usuário do RabbitMQ com acesso a todas as filas. Numa atualização, eles rodam com os serviços no ar. A credencial só é montada no contêiner do `prepare`.
- **Risco residual:** se o componente do kind que aplica as NetworkPolicies falhar, ele deixa o tráfego passar. Os serviços continuam exigindo senha no banco e no RabbitMQ; o gateway e o Grafana, não.
- **Risco residual:** a saída dos pods não é restringida, como no Compose. Um serviço comprometido alcança a internet e o endereço da API do cluster, mas sem credencial.
- **Risco residual:** as imagens que vêm dentro do nó do kind não passam pelo Trivy, e a versão dele é trocada à mão.

## Repository write scope

`deploy/`, `chaos/`, `tests/`, `docs/`, `.memory-bank/`, `README.md`, `SECURITY.md`, `.github/workflows/ci.yml`

Ações externas: abrir e atualizar o PR desta tarefa; rodar de novo os jobs que falharam no CI deste repositório.

## Ordered tasks and tests

1. **Manifests.** `deploy/kustomization.yaml` e `deploy/kubernetes/`. Teste unitário: PostgreSQL, RabbitMQ e Grafana usam as mesmas imagens, com o mesmo digest, no Compose e no cluster. `ConnectionBudgetTests` ganha a conta do cluster, com os 200 lidos do manifest.
2. **`check_isolation.py`** (S6, C4, C5, A18). É visto falhando sem as NetworkPolicies.
3. **ChaosRunner.** `IEnvironment`, `KubernetesEnvironment` e a troca de versão. Testes: os argumentos de C1 e C2, e os casos novos no `Theory` de `ChaosVerificationTests`: chamada com falha durante uma troca, troca sem pedidos, pedido da troca não confirmado e pod antigo cortado. Evidência da recuperação: interromper o teste à força e rodar `kubectl apply`.
4. **Medições.** No cluster, duas execuções seguidas em ambiente novo e uma com 2 CPUs. No Compose, uma execução, porque o código do teste mudou.
5. **CI.** Job "Kubernetes", com limite de 25 minutos: kind, imagens, `apply`, `check_isolation.py` e o teste de caos, este com limite de 12, para os logs saírem em caso de falha. O cache da construção é apagado antes de criar o cluster, e o uso do disco é impresso, porque o runner tem uns 11 GB livres. Evidência de A17: o PR, num runner limpo. Se não couber no tempo ou no disco, o trabalho volta a este plano.
6. **Documentos.** README: como subir no kind, como publicar uma imagem nova (`kind load` e `rollout restart`), resultados, limitação sobre versões diferentes, etapa marcada, fim do aviso "Em construção" e resumo em inglês. ADR 8, sobre as escolhas do cluster. `SECURITY.md` e Memory Bank.

Rodam localmente os testes unitários e o que está acima. Dos testes de integração, só `ConnectionBudgetTests` muda; a suíte inteira roda no CI.

## Dependency / supply-chain changes

- kind 0.33.0, só como ferramenta local e do CI, com SHA-256 fixo no workflow.
- `kindest/node:v1.36.4`, fixada por digest. Fica uma versão atrás da mais nova para combinar com o `kubectl` 1.36 que vem no Docker Desktop.
- Nenhum pacote NuGet novo.

## Artifact review

Revisão independente em 28/12/2026: `CHANGES_REQUESTED`, com 3 achados altos, 8 médios e 6 baixos. Todos foram tratados pelo autor. Os que mudaram o desenho:

- a conferência das trocas só provava algo sobre a API, e uma mensagem perdida no Payments ou no Inventory passaria;
- o cluster podia religar o processo morto antes de receber a ordem de zero cópias, sem o teste perceber;
- o gateway alcançava a API de pedidos, o que não acontece no Compose, e a porta da API do Kubernetes não era citada.

Na segunda rodada, o revisor aprovou, com 1 achado médio e 6 baixos, de texto. Todos foram aplicados, sem nova rodada.
