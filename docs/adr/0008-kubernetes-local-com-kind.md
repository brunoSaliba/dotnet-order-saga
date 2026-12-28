# ADR 8: Kubernetes local com kind, Kustomize e atualização sem parada

**Status:** aceito em 28/12/2026

## Contexto

O projeto promete que nenhum pedido se perde quando um processo cai. Num cluster, processos saem o tempo todo: cada atualização encerra um pod e inicia outro. Faltava mostrar que a promessa vale também aí.

## Decisão

- **kind,** um cluster dentro de um contêiner, com a versão fixada por digest.
- **YAML com Kustomize,** que já vem no `kubectl`. O que os quatro serviços têm em comum fica num arquivo só, `every-service.patch.yaml`. As configurações do PostgreSQL, do RabbitMQ e do Grafana são os mesmos arquivos do Compose.
- **Um pod novo antes de tirar o antigo** (`maxSurge: 1`, `maxUnavailable: 0`), e 5 segundos entre o pedido de encerramento e o SIGTERM. Sem essa espera, o cluster ainda poderia mandar uma chamada para um processo que já parou de atender.
- **A preparação do banco e das filas num init container.** O pod novo só inicia o serviço se ela der certo; se falhar, o antigo continua atendendo.
- **Readiness só olha o banco.** Com o RabbitMQ fora, a API ainda aceita pedidos, e tirá-la do ar seria pior.
- **Entrada e saída de rede negadas por padrão.** Só com a entrada, um pod chegava ao Grafana dando a volta pela máquina, por `host.docker.internal`.
- **O teste de caos roda os comandos dentro do nó,** e não com o `kubeconfig` da máquina. Assim ele não atinge outro cluster.

## Alternativas

- **Helm:** serve para distribuir um pacote com opções. Aqui há um ambiente só, e o template esconderia o manifest.
- **Um Job para a preparação:** rodaria uma vez por versão, mas exigiria coordenar a ordem com os Deployments.
- **Derrubar com `kubectl delete pod --force`:** o processo ainda recebe SIGTERM e tem tempo de se despedir. O teste usa SIGKILL no processo.
- **Operadores para PostgreSQL e RabbitMQ:** são o caminho em produção, com réplicas. Aqui há uma instância de cada, como no Compose.

## Consequências

- Numa atualização, cada serviço tem dois processos por alguns segundos. O PostgreSQL do cluster aceita 200 conexões, porque com os quatro trocados ao mesmo tempo o máximo é 146. `ConnectionBudgetTests` confere a conta.
- A preparação roda com o serviço antigo no ar. Uma mudança de tabela precisa servir às duas versões, e nenhum teste confere isso: a atualização testada usa a mesma imagem.
- PostgreSQL, RabbitMQ e Grafana aparecem no Compose e no cluster. Um teste exige as mesmas imagens; quando o Dependabot atualizar o Compose, o digest precisa ser copiado para `deploy/kubernetes/`.
