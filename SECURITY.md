# Segurança

Este projeto roda só na máquina local, com dados fictícios. Publicá-lo na internet exige rever este documento: não há login nem TLS entre os contêineres.

## Fronteiras

| De | Para | Controle |
|---|---|---|
| Computador local | API de pedidos e Grafana | Portas publicadas só em `127.0.0.1` |
| Serviço | PostgreSQL | Um banco e dois usuários por serviço: `_owner` cria tabelas, `_app` só lê e grava dados |
| Serviço | RabbitMQ | Um usuário por serviço, que publica só na própria exchange e lê só as próprias filas. Cada fila recebe de um único serviço |
| RabbitMQ | Serviço | Só são processados os tipos de mensagem de `Contracts`, com até 128 KB; os outros são guardados como mortos. Do cabeçalho, o serviço lê só o id, o tipo e o rastreamento: quem envia não agenda mensagem nem escolhe para onde vai a resposta. O Orders confere também se cada resposta veio pela fila do remetente certo |
| Payments | Fake gateway | Entre os serviços, só o Payments divide uma rede com o gateway. O PostgreSQL também, para guardar os dados dele. O endereço vem só da configuração, e o Payments não segue redirecionamento |

## Invariantes

1. Uma chave de idempotência nunca devolve o resultado de outro pedido.
2. O cliente não define preço, total nem status.
3. Mensagem inválida não altera estado nem trava a fila.
4. Um serviço só acessa o próprio banco e as próprias filas.
5. Segredo não aparece no Git, em imagem ou em log.
6. Só a API de pedidos e o Grafana são acessíveis, e apenas pela própria máquina.
7. Um pedido tem no máximo uma cobrança, com o valor calculado pelo Orders.
8. Um pedido cancelado não retém valor.
9. Um resultado desconhecido do gateway nunca confirma nem recusa um pagamento.
10. Um serviço não responde no lugar de outro.

Os testes de integração cobrem os invariantes 1 a 4 e 6 a 10 e, do 5, a senha do banco e a chave de idempotência em log de falha. O gitleaks procura segredos no Git.

## Segredos

`deploy/Setup` gera senhas aleatórias em `deploy/.secrets`, pasta ignorada pelo Git. O Compose entrega a cada contêiner só os segredos de que ele precisa. Para trocar as senhas, apague os volumes (`docker compose down -v`) e a pasta, e gere de novo.

## Risco aceito

- Quem tem acesso à máquina local pode usar a API e o Grafana, e consultar qualquer pedido cujo id conheça.
- Sem login, a chave de idempotência vale para todos os clientes: quem repetir a chave e o conteúdo de outra pessoa recebe o pedido dela.
- Não há limite de requisições.
- Mensagens mortas guardam o conteúdo original no banco do serviço, por 30 dias.
- Um serviço comprometido ainda pode mentir no que é decisão dele: o Payments pode dizer que cobrou sem ter cobrado, que recusou tendo cobrado, ou que devolveu o valor sem ter devolvido, e o Orders pode mandar cobrar qualquer valor.
- Um serviço comprometido pode encher as filas e as tabelas de mensagens de quem o escuta: não há limite de volume.
- O gateway não autentica quem chama; a proteção é a rede. Um gateway real exigiria credencial.
- Com o gateway fora do ar, os cancelamentos não confirmados acumulam mensagens mortas, até uma a cada 5 minutos por pedido.
- O usuário do Orders pode alterar a tabela de produtos, embora o serviço só a leia: a permissão é igual para todas as tabelas.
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
