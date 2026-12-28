# Segurança

Este projeto roda só na máquina local, com dados fictícios, no Docker Compose ou num cluster kind. Publicá-lo na internet exige rever este documento: não há login nem TLS entre os contêineres.

## Fronteiras

| De | Para | Controle |
|---|---|---|
| Computador local | API de pedidos e Grafana | Portas publicadas só em `127.0.0.1`. O kind publica também a API do Kubernetes, que exige credencial |
| Pod | Pod | No cluster, NetworkPolicy que nega toda entrada e libera par a par, sem abrir nenhum caminho que as redes do Compose fecham. A saída só vai para os outros pods e para o DNS. A API de pedidos e a tela do Grafana só atendem de fora do cluster |
| Serviço | PostgreSQL | Um banco e dois usuários por serviço: `_owner` cria tabelas, `_app` só lê e grava dados |
| Serviço | RabbitMQ | Um usuário por serviço, que publica só na própria exchange e lê só as próprias filas. Cada fila recebe de um único serviço |
| RabbitMQ | Serviço | Só são processados os tipos de mensagem de `Contracts`, com até 128 KB; os outros são guardados como mortos. Do cabeçalho, o serviço lê só o id, o tipo e o rastreamento: quem envia não agenda mensagem nem escolhe para onde vai a resposta. O Orders confere também se cada resposta veio pela fila do remetente certo |
| Payments | Fake gateway | Entre os serviços, só o Payments divide uma rede com o gateway. O PostgreSQL também, para guardar os dados dele. O endereço vem só da configuração, e o Payments não segue redirecionamento |

## Invariantes

1. Uma chave de idempotência nunca devolve o resultado de outro pedido.
2. O cliente não define preço, total nem status.
3. Mensagem inválida não altera estado nem trava a fila.
4. Um serviço só acessa o próprio banco e as próprias filas.
5. Segredo não aparece no Git, em imagem, em log ou em trace.
6. Só a API de pedidos e o Grafana são acessíveis, e apenas pela própria máquina. No cluster, também a API do Kubernetes.
7. Um pedido tem no máximo uma cobrança, com o valor calculado pelo Orders.
8. Um pedido cancelado não retém valor.
9. Um resultado desconhecido do gateway nunca confirma nem recusa um pagamento.
10. Um serviço não responde no lugar de outro, nem com uma mensagem reprocessada.

Os testes de integração cobrem os invariantes 1 a 4 e 6 a 10 e, do 5, a senha do banco e a chave de idempotência em log de falha. No CI, um script cria três pedidos no ambiente do Compose, dois deles com falha, e confere que as senhas dos serviços e as chaves desses pedidos não estão em nenhum log guardado pelo Grafana nem nos traces dos três. O teste de caos confere os invariantes 7 e 8 com o sistema inteiro, derrubando o Payments e o RabbitMQ. No cluster, `tests/kubernetes/check_isolation.py` confere o invariante 6 com tentativas de conexão entre os pods, e também que nenhum contêiner do projeto roda como root, tem privilégios ou recebe senha de outro. O gitleaks procura segredos no Git.

## Segredos

`deploy/Setup` gera senhas aleatórias em `deploy/.secrets`, pasta ignorada pelo Git. O Compose entrega a cada contêiner só os segredos de que ele precisa. Para trocar as senhas, apague os volumes (`docker compose down -v`) e a pasta, e gere de novo.

No cluster, elas viram Secrets, um por contêiner. O kind os guarda sem criptografia, então quem controla o Docker da máquina os lê, como já lê a pasta. Não mostre nem guarde a saída de `kubectl kustomize deploy`, que contém todas, nem a de `kubectl get secret -o yaml`. Para trocá-las, apague o cluster (`kind delete cluster --name order-saga`) e a pasta.

## Reprocessamento de mensagens mortas

É um comando dentro do contêiner do serviço, sem endpoint nem porta. Só o usa quem controla o Docker da máquina, que já tem acesso ao banco. Ele roda com o usuário `_app` do serviço, e a mensagem passa de novo por todas as validações, inclusive a da fila de origem.

## Risco aceito

- Quem tem acesso à máquina local pode usar a API e o Grafana, e consultar qualquer pedido cujo id conheça.
- Sem login, a chave de idempotência vale para todos os clientes: quem repetir a chave e o conteúdo de outra pessoa recebe o pedido dela.
- Não há limite de requisições. Se a conexão com o RabbitMQ cair e voltar enquanto um consumidor está pausado, por falha do banco ou por excesso de mensagens, o serviço se reinicia (ADR 7). Uma carga muito alta pode provocar as duas coisas. A pausa por excesso não foi testada.
- O teste de caos usa o Docker e lê os bancos como administrador local, em modo somente leitura, e conta as mensagens das filas. Se `DOCKER_HOST` ou `DOCKER_CONTEXT` apontarem para outra máquina, ele roda lá, e só atinge um projeto ou um cluster chamado `order-saga`. No cluster, ele roda comandos dentro do nó, como administrador.
- Mensagens mortas guardam o conteúdo original no banco do serviço, por 30 dias.
- Um serviço comprometido ainda pode mentir no que é decisão dele: o Payments pode dizer que cobrou sem ter cobrado, que recusou tendo cobrado, ou que devolveu o valor sem ter devolvido, e o Orders pode mandar cobrar qualquer valor.
- Um serviço comprometido pode encher as filas e as tabelas de mensagens de quem o escuta: não há limite de volume.
- O limite de conexões com o PostgreSQL fica em cada serviço, e não no banco. Um serviço comprometido pode esgotá-las e parar os outros.
- O gateway não autentica quem chama; a proteção é a rede. Um gateway real exigiria credencial.
- Com o gateway fora do ar, os cancelamentos não confirmados acumulam mensagens mortas, até uma a cada 5 minutos por pedido.
- Uma cobrança sem resposta é tentada a cada 30 segundos, sem limite, até o Orders cancelar o pedido.
- Quem envia escolhe o id da mensagem. Um serviço comprometido pode reenviar o id de uma mensagem morta que está sendo reprocessada: ela não volta, e o serviço que a recebeu deixa de recuperar mensagens paradas depois de uma queda. O fluxo normal continua. O README mostra como desistir daquela mensagem.
- O comando de reprocessar divide com o serviço o limite de 384 MB do contêiner. Isso não foi medido sob carga.
- Mensagens de erro vão para os logs e para os traces. A de um JSON inválido pode citar nomes de campo escritos por quem enviou.
- Quem chama a API pode escolher o id do trace pelo cabeçalho `traceparent`: consegue misturar os traces dos próprios pedidos ou deixar de gerá-los.
- O usuário do Orders pode alterar a tabela de produtos, embora o serviço só a leia: a permissão é igual para todas as tabelas.
- Os serviços do `backend` alcançam o Grafana, que aceita acesso anônimo de administrador. Um deles comprometido pode publicar métricas, logs e traces falsos.
- Os comandos `prepare` dos três serviços dividem um usuário do RabbitMQ com acesso a todas as filas. No Compose, eles terminam antes de os serviços iniciarem. No cluster, rodam de novo a cada atualização, com os serviços no ar; a senha só é montada no contêiner deles.
- PostgreSQL, RabbitMQ e Grafana rodam com as capabilities padrão do Docker no Compose; os serviços próprios rodam sem nenhuma. No cluster, ninguém as tem.
- O nó do kind é um contêiner privilegiado. Quem escapasse de um pod chegaria perto do Docker da máquina.
- As regras de rede do cluster são aplicadas por um componente do kind que, se falhar, deixa o tráfego passar. O gateway e o Grafana, sem senha, ficariam abertos aos outros pods.
- No Compose, a saída dos contêineres não é limitada: um deles comprometido alcança a internet e, pelo Docker Desktop, as portas publicadas na máquina, inclusive a do Grafana.
- No cluster, o DNS ainda repassa consultas de nomes externos. Um pod comprometido poderia vazar dados nos nomes que consulta.
- Outros contêineres na rede `kind` do Docker, como os de outro cluster kind, alcançam a API de pedidos e o Grafana pelo endereço do nó.
- O CI procura vulnerabilidades nas imagens dos serviços, mas não nas de PostgreSQL, RabbitMQ, Grafana e do nó do kind.
- O RabbitMQ e o PostgreSQL recebem conexões sem TLS dentro da rede do Docker.

## Regras de desenvolvimento

- Autorização, validação e limites são decididos no servidor, e a falha de um controle nega o acesso.
- Dependências, imagens e GitHub Actions são fixadas por versão, lock file ou digest.
- Mudança que toca uma fronteira de segurança exige threat model e revisão independente, conforme `AGENTS.md`.
- Achado crítico ou alto bloqueia a entrega, a menos que uma pessoa aceite o risco por escrito.

## Relatar uma falha

Abra um aviso privado na aba Security do repositório.
