# Segurança

Este projeto roda só na máquina local, com dados fictícios. Publicá-lo na internet exige rever este documento: não há login nem TLS entre os contêineres.

## Fronteiras

| De | Para | Controle |
|---|---|---|
| Computador local | API de pedidos e Grafana | Portas publicadas só em `127.0.0.1` |
| Serviço | PostgreSQL | Um banco e dois usuários por serviço: `_owner` cria tabelas, `_app` só lê e grava dados |
| Serviço | RabbitMQ | Um usuário por serviço, que publica só na própria exchange e lê só a própria fila |
| Payments | Fake gateway | Entre os serviços, só o Payments divide uma rede com o gateway. O PostgreSQL também, para guardar os dados dele |

## Invariantes

1. Uma chave de idempotência nunca devolve o resultado de outro pedido.
2. O cliente não define preço, total nem status.
3. Mensagem inválida não altera estado nem trava a fila.
4. Um serviço só acessa o próprio banco e as próprias filas.
5. Segredo não aparece no Git, em imagem ou em log.
6. Só a API de pedidos e o Grafana são acessíveis, e apenas pela própria máquina.

Hoje os testes cobrem os invariantes 4 e 6 e, do 5, a senha do banco em log de falha. O gitleaks procura segredos no Git. Os três primeiros dependem do fluxo de pedidos e entram com ele.

## Segredos

`deploy/Setup` gera senhas aleatórias em `deploy/.secrets`, pasta ignorada pelo Git. O Compose entrega a cada contêiner só os segredos de que ele precisa. Para trocar as senhas, apague os volumes (`docker compose down -v`) e a pasta, e gere de novo.

## Risco aceito

- Quem tem acesso à máquina local pode usar a API e o Grafana.
- Um serviço comprometido ainda pode enviar mensagens válidas pela própria exchange.
- Os serviços do `backend` alcançam o Grafana, que aceita acesso anônimo de administrador.
- Os comandos `prepare` dos três serviços dividem um usuário do RabbitMQ com acesso a todas as filas. Eles terminam antes de os serviços iniciarem.
- PostgreSQL, RabbitMQ e Grafana rodam com as capabilities padrão do Docker; os serviços próprios rodam sem nenhuma.
- O CI procura vulnerabilidades nas imagens dos serviços, mas não nas de PostgreSQL, RabbitMQ e Grafana.
- O RabbitMQ e o PostgreSQL recebem conexões sem TLS dentro da rede do Docker.

## Regras de desenvolvimento

- Autorização, validação e limites são decididos no servidor, e a falha de um controle nega o acesso.
- Dependências, imagens e GitHub Actions são fixadas por versão, lock file ou digest.
- Mudança que toca uma fronteira de segurança exige threat model e revisão independente, conforme `AGENTS.md`.
- Achado crítico ou alto bloqueia a entrega, a menos que uma pessoa aceite o risco por escrito.

## Relatar uma falha

Abra um aviso privado na aba Security do repositório.
