#!/bin/sh
# Roda uma vez, na criação do volume. Cada serviço ganha um banco e dois usuários:
#   <nome>_owner  cria tabelas; usado só pelo comando "prepare"
#   <nome>_app    lê e grava dados; usado pelo serviço em execução
set -eu

for name in orders inventory payments gateway; do
  psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname postgres \
    -v db="$name" -v owner="${name}_owner" -v app="${name}_app" \
    -v owner_file="/run/secrets/${name}_owner_password" \
    -v app_file="/run/secrets/${name}_app_password" <<'SQL'
-- O próprio psql lê as senhas: assim elas não aparecem na lista de processos.
\set owner_password `cat :'owner_file'`
\set app_password `cat :'app_file'`
CREATE ROLE :"owner" LOGIN PASSWORD :'owner_password';
CREATE ROLE :"app" LOGIN PASSWORD :'app_password';
CREATE DATABASE :"db" OWNER :"owner";
REVOKE ALL ON DATABASE :"db" FROM PUBLIC;
GRANT CONNECT ON DATABASE :"db" TO :"app";
\connect :"db"
REVOKE ALL ON SCHEMA public FROM PUBLIC;
ALTER SCHEMA public OWNER TO :"owner";
GRANT USAGE ON SCHEMA public TO :"app";
ALTER DEFAULT PRIVILEGES FOR ROLE :"owner" GRANT USAGE ON SCHEMAS TO :"app";
ALTER DEFAULT PRIVILEGES FOR ROLE :"owner" GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO :"app";
ALTER DEFAULT PRIVILEGES FOR ROLE :"owner" GRANT USAGE, SELECT ON SEQUENCES TO :"app";
SQL
done

# Os bancos que já vêm com o PostgreSQL aceitam qualquer usuário por padrão.
psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname postgres \
  -c 'REVOKE ALL ON DATABASE postgres, template1 FROM PUBLIC'
