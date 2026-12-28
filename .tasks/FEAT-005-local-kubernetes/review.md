# Review

## Result

`APPROVED` pelas revisões de código e de segurança, depois das correções. A decisão final é a revisão humana do PR.

## Code review

Feita por um revisor que não escreveu o código, só por leitura. Na primeira rodada, ele pediu mudanças; na segunda, aprovou. L-A e o defeito achado pelo autor foram corrigidos depois da segunda rodada.

| Severity | Finding | Evidence | Action |
|---|---|---|---|
| Medium | M1: religar o Payments não esperava ele ficar pronto, e uma nova tentativa de queda podia falhar sem defeito | `KubernetesEnvironment.cs` | Corrigido: espera o pod ficar pronto |
| Medium | M2: uma queda interrompida no meio podia deixar o serviço zerado | `KubernetesEnvironment.cs` | Corrigido |
| Medium | M3: o código de saída do pod antigo podia se perder, e o teste ficaria parado por 200 segundos | `KubernetesEnvironment.cs` | Corrigido: o pod é acompanhado desde antes da troca |
| Medium | M4: uma porta fechada contava como isolada | `check_isolation.py` | Corrigido: o nó precisa conseguir abrir cada porta testada |
| Medium | M5: probes do PostgreSQL, do RabbitMQ e do Grafana com limite de 1 segundo | `deploy/kubernetes/` | Corrigido: 3 segundos |
| Low | L1 a L7 e L-A: mensagens de erro, comentários, textos, limites do CI e espera sem fim se o `crictl` falhasse | vários | Corrigidos |
| Medium | Achado pelo autor ao conferir a medição: a correção do M3 dava sempre 0 segundo de encerramento, e o limite de 30 não valeria nada | `KubernetesEnvironment.cs` | Corrigido, e visto no cluster: 5 segundos. As medições foram refeitas |

## Verification against acceptance criteria

Execução local em 28/12/2026, no Windows com Docker Desktop. O CI ainda não rodou com este código.

- A13: três execuções seguidas da versão final passaram, duas num cluster novo e uma em outro, com 2 CPUs. Os números estão no README. Nas nove atualizações, nenhuma chamada falhou, o processo antigo saiu com código 0 em 5 a 7 segundos, e todo pedido aceito foi confirmado ou não tinha estoque. Outras três, com versões anteriores do teste ou dos manifests, também passaram, e duas foram interrompidas de propósito.
- **Ponto em aberto:** a primeira execução levou 71 segundos para terminar os pedidos, contra 46 a 52 nas outras, e 167 venceram sem cobrança, contra 70 a 80. Nenhuma promessa foi quebrada. O cluster dela já não existia quando isso foi visto, e a causa não foi identificada.
- A17: em três clusters novos, os comandos do README a partir de `kind create cluster` funcionaram. As imagens eram as construídas na etapa 4, porque `src/` não mudou. **Falta o clone limpo, com a construção das imagens:** é o que o job "Kubernetes" do CI vai provar no PR, junto com o tempo e o disco.
- A18, S6, C4 e C5: `check_isolation.py` passa, com 160 tentativas de conexão, 11 permitidas. Sem as NetworkPolicies, ele falhou como esperado, apontando o pod desconhecido no PostgreSQL, no RabbitMQ, no Grafana, no Orders e no gateway.
- Recuperação: o teste foi interrompido à força com o RabbitMQ zerado, e `kubectl apply -k deploy` devolveu as cópias e a configuração.
- Compose: uma execução com o `ChaosRunner` novo passou, com os mesmos números de antes (528 aceitos, 0 falhas). Foi antes dos últimos ajustes, que só mexem na parte do Kubernetes e em comentários.
- Testes: 39 unitários e os 2 de `ConnectionBudgetTests` passaram. A suíte inteira roda no CI.

## Scope check

Changed files all inside `repo_write_scope`: yes.

**Diferença em relação ao plano aprovado:** ele aceitava como risco a saída livre dos pods. A revisão de segurança mostrou que, por ela, um pod chegava ao Grafana dando a volta pela máquina (`host.docker.internal`). Agora os pods só alcançam uns aos outros, conforme as regras de entrada, e o DNS. O controle ficou mais rígido que o aprovado. O passo do caos no CI tem limite de 10 minutos, e não de 12.

## Security review

Feita por um revisor independente, só por leitura. Resultado: `APPROVED` nas duas rodadas, sem achado Critical ou High.

Invariantes S5, S6, S7, S8, C1, C2, C4 e C5: valem.

| Severity | Finding | Action |
|---|---|---|
| Medium | M1: um pod podia contornar a rede pela máquina | Confirmado no cluster e corrigido com a regra de saída `no-way-out`. No Compose o caminho existe desde antes, e agora está no `SECURITY.md` |
| Medium | M2: o teste de C5 conferia o nome do Secret, e não o que há nele | Corrigido: confere os nomes das chaves e os tipos de volume |
| Low | L1 a L4: porta extra no nó, matriz sem PostgreSQL e RabbitMQ como origem, scripts sem teste de C1 e documento prometendo mais que o script | Corrigidos |
| Low | L5 e rede `kind`: outras formas de ver os Secrets e contêineres vizinhos | Documentados no `SECURITY.md` |
| Low | L6: o `kubectl` do CI é o que vem no runner, sem versão fixa | Aceito |
| Low | N1 a N3: textos do README, do `SECURITY.md` e do Memory Bank | Corrigidos |

**Risco residual:** está em "Risco aceito" no `SECURITY.md`. Os principais no cluster: o nó do kind é privilegiado, a regra de rede deixa passar se o componente que a aplica falhar, e o DNS ainda repassa consultas externas. A busca de senhas nos logs só roda no Compose.
