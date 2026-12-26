# ADR 1: Wolverine para mensageria

**Status:** aceito em 26/12/2026

## Contexto

O sistema precisa de outbox, inbox, saga, novas tentativas e mensagens mortas sobre RabbitMQ e PostgreSQL. O MassTransit era a escolha mais comum em .NET, mas a versão 9 passou a ter licença comercial. A versão 8 continua em Apache 2.0, com atualizações de segurança prometidas só até o fim de 2026.

## Decisão

Usar o Wolverine 7, com licença MIT, integrado ao EF Core.

## Alternativas

- **MassTransit 8:** nome mais conhecido, mas começaria o projeto numa versão em fim de suporte.
- **MassTransit 9:** com suporte, mas exige licença para um projeto aberto de estudo.
- **Cliente RabbitMQ puro:** mostra o mecanismo por dentro, ao custo de escrever e manter outbox, tentativas e saga.

## Consequências

- O outbox grava na mesma transação do EF Core, sem código próprio.
- O Wolverine gera código. Em produção ele não compila em execução, então o build da imagem roda `codegen write`.
- A inicialização espera o broker por até dois minutos e depois encerra o processo. Com o RabbitMQ fora do ar, um serviço que reinicia só volta a atender quando ele voltar.
- As mensagens não dependem de classes do Wolverine, o que reduz o custo de uma troca futura.
