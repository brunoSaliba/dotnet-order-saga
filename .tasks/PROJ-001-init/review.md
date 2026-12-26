# Review

## Result

`APPROVED`, com as limitações registradas abaixo. A decisão final é a revisão humana do PR.

## Code review

Feita por um revisor que não escreveu o código. Nenhum achado Critical ou High.

| Severity | Finding | Evidence | Action |
|---|---|---|---|
| Medium | Um alerta novo do NuGet impediria quem clonou de construir as imagens | `Dockerfile`, `Directory.Build.props` | Corrigido: a auditoria fica no CI |
| Medium | O teste de log lia a saída antes de o processo terminar de escrever | `tests/IntegrationTests/ServiceProcess.cs` | Corrigido: espera o fim do processo |
| Medium | "Não pronto sem o banco" só tem teste automático no FakeGateway | `tests/IntegrationTests/HealthTests.cs` | Aceito: o revisor conferiu o Orders à mão (200, 503 com o banco parado, 200 na volta) |
| Low | Testes de exposição com lacunas, CI que não confirmava o início dos serviços, avisos de Kerberos no log, pacote de teste sem uso | `ExposureTests.cs`, `ci.yml`, `DatabaseExtensions.cs` | Corrigido |
| Low | Serviço que espera o broker ao iniciar ignora o SIGTERM | `.memory-bank/system/architecture.md` | Registrado para a etapa 1 |

## Verification against acceptance criteria

- B1: o revisor rodou `deploy/Setup` e `docker compose up` num clone limpo. As imagens foram construídas com o certificado do proxy do ambiente acrescentado ao Dockerfile. Windows não foi testado.
- B2: `HealthTests` cobre os quatro serviços, a falta do banco no FakeGateway e a queda do broker.
- B3: comprovado pela execução do CI no PR.
- Testes de integração depois das correções: 22 passaram, 0 falharam. Os quatro serviços iniciaram em modo de produção pelo Compose, sem reinícios.
- Não confirmado: a chegada de métricas e traces ao Grafana. A de logs foi confirmada.
- Limitação para a etapa 1: o Wolverine não inicia sem o broker. A1 pede que o Orders aceite pedidos mesmo assim; o plano da etapa 1 precisa resolver ou renegociar isso.

## Scope check

Changed files all inside `repo_write_scope`: yes.

## Security review

Feita por um revisor independente. Um segundo revisor conferiu as correções. Nenhum achado Critical ou High.

Invariantes:

- S4: vale. Usuários de um serviço foram recusados nos bancos e filas dos outros (`IsolationTests`).
- S5: nenhum vazamento encontrado. O teste automático cobre a senha do banco em log de falha; a do broker não tem teste.
- S6: vale depois da correção M1. Só o Orders e o Grafana publicam porta, ambos em 127.0.0.1 (`ExposureTests`).
- S1 a S3 dependem do fluxo de pedidos e entram com ele.

| Severity | Finding | Action |
|---|---|---|
| Medium | M1: o Grafana, com acesso anônimo de administrador, dividia rede com o gateway e servia de ponte até ele | Corrigido e conferido: nenhuma rede em comum, e o gateway deixou de enviar telemetria |
| Medium | M2: um PR conseguia calar o gitleaks pelo próprio código | Corrigido. O segundo revisor ainda encontrou dois desvios (link simbólico e `.gitattributes`), fechados em seguida pelo autor; o do `.gitattributes` foi reproduzido antes e depois |
| Low | Bancos padrão do PostgreSQL abertos, senhas na lista de processos, contêineres de infraestrutura sem limites, regra do gitleaks para `deploy/.secrets`, afirmações do `SECURITY.md` | Corrigidos e conferidos |

Risco residual: está em "Risco aceito" no `SECURITY.md`. Além dele, um PR que altere o próprio workflow pode calar as verificações, o que depende da revisão humana.
