# Project charter

- **Produto:** sistema de pedidos de uma loja online fictícia, com três serviços ligados por RabbitMQ.
- **Resultado central:** nenhum pedido aceito se perde e nenhum pedido é cobrado duas vezes, mesmo com queda de um serviço ou do broker.
- **Finalidade:** portfólio de backend .NET. O autor precisa saber explicar cada decisão.
- **Execução:** só local (Docker Compose e, depois, Kubernetes com kind). Sem login e sem dados reais.
- **Documentação:** português, com resumo em inglês no README. Código e mensagens em inglês.
- **Números:** só os medidos, com o comando que os reproduz.
- **Exemplos:** sempre no domínio da loja fictícia, sem citar empresas ou clientes reais.
