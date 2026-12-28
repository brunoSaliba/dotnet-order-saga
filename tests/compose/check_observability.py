"""Confere, no ambiente do Docker Compose em execução, o trace, o painel e o reprocessamento.

Critérios A9, A10 e A11 e invariante S5 da FEAT-003. Usa só a biblioteca padrão e lê tudo pela API do Grafana, como o
painel faz. Uso: python tests/compose/check_observability.py
"""

import base64
import collections
import json
import math
import os
import pathlib
import secrets
import subprocess
import sys
import time
import urllib.parse
import urllib.request

ROOT = pathlib.Path(__file__).resolve().parents[2]
ORDERS = f"http://127.0.0.1:{os.environ.get('ORDERS_PORT', '8080')}"
GRAFANA = f"http://127.0.0.1:{os.environ.get('GRAFANA_PORT', '3000')}"
SERVICES = {"orders", "inventory", "payments"}
STATUSES = ("Pending", "AwaitingPayment", "Cancelling", "Confirmed", "Cancelled")


def request(url, body=None, headers=None):
    data = None if body is None else json.dumps(body).encode()
    call = urllib.request.Request(url, data, {"Content-Type": "application/json", **(headers or {})})
    with urllib.request.urlopen(call, timeout=15) as response:
        return json.load(response)


def grafana(source, path, **query):
    return request(f"{GRAFANA}/api/datasources/proxy/uid/{source}/{path}?{urllib.parse.urlencode(query)}")


def compose(*command):
    result = subprocess.run(["docker", "compose", *command], cwd=ROOT, capture_output=True, text=True, encoding="utf-8")
    if result.returncode != 0:
        sys.exit(f"FALHOU: docker compose {command[0]}: {result.stderr.strip()}")
    return result.stdout.strip()


def sql(database, statement):
    return compose("exec", "-T", "postgres", "psql", "-U", "postgres", "-d", database, "-v", "ON_ERROR_STOP=1", "-tAc", statement)


def wait(what, condition, seconds=60, explain=None):
    """Repete até a condição valer. Ela devolve None, ou o que ainda falta. Se nunca valer, explain ajuda a achar a causa."""
    deadline = time.monotonic() + seconds
    while True:
        try:
            missing = condition()
        # O serviço ainda está iniciando, ou o dado ainda não chegou.
        except (OSError, ValueError) as error:
            missing = f"{type(error).__name__}: {error}"
        if missing is None:
            print(f"ok: {what}")
            return
        if time.monotonic() > deadline:
            sys.exit(f"FALHOU: {what}: {missing}{f'; {explain()}' if explain else ''}")
        time.sleep(1)


class Order:
    """Um pedido com chave e trace próprios."""

    def __init__(self):
        self.key = f"chave-{secrets.token_hex(12)}"
        self.trace = secrets.token_hex(16)
        self.parent = secrets.token_hex(8)
        created = request(
            f"{ORDERS}/orders",
            {"items": [{"sku": "CANETA-AZUL", "quantity": 1}]},
            {"Idempotency-Key": self.key, "traceparent": f"00-{self.trace}-{self.parent}-01"})
        self.id = created["id"]

    def is_confirmed(self):
        status = request(f"{ORDERS}/orders/{self.id}")["status"]
        return None if status == "Confirmed" else f"o pedido está em {status}"

    def spans(self):
        """Pares (serviço, span) do trace do pedido."""
        for batch in grafana("tempo", f"api/traces/{self.trace}")["batches"]:
            service = next(a["value"]["stringValue"] for a in batch["resource"]["attributes"] if a["key"] == "service.name")
            for scope in batch["scopeSpans"]:
                for span in scope["spans"]:
                    yield service, span

    def trace_is_whole(self):
        spans = list(self.spans())
        services = {service for service, _ in spans}
        if services != SERVICES:
            return f"o trace passa por {sorted(services)}"
        # É a última mensagem do pedido. O Orders também aparece no começo do trace, então só o nome dele não bastaria.
        if ("orders", "OrderSaga.Contracts.PaymentApproved") not in {(service, span["name"]) for service, span in spans}:
            return "falta o Orders processar PaymentApproved"
        known = {span["spanId"] for _, span in spans} | {base64.b64encode(bytes.fromhex(self.parent)).decode()}
        loose = [span["name"] for _, span in spans if span.get("parentSpanId") not in known]
        return f"trechos soltos: {loose}" if loose else None


def all_logs():
    """Tudo o que os serviços guardaram no Loki no último dia, página por página."""
    lines, start = set(), time.time_ns() - 24 * 3600 * 10**9
    while True:
        found = grafana(
            "loki", "loki/api/v1/query_range", query='{service_name=~".+"}', start=start, limit=5000, direction="forward")
        page = {(int(moment), json.dumps(row["stream"]), text)
                for row in found["data"]["result"] for moment, text, *_ in row["values"]}
        # A página seguinte recomeça no último instante, então repete pelo menos uma linha.
        if page <= lines:
            return lines
        lines |= page
        start = max(moment for moment, _, _ in page)


def query(expression):
    """Os valores atuais de uma consulta, com os rótulos de cada um."""
    answer = grafana("prometheus", "api/v1/query", query=expression)
    return [(row["metric"], float(row["value"][1])) for row in answer["data"]["result"]]


def values_since(start, expression):
    """Os valores que o gráfico desenharia desde o início, com o intervalo que o Grafana usa nas taxas."""
    answer = grafana(
        "prometheus", "api/v1/query_range", query=expression.replace("$__rate_interval", "1m"), start=start, end=time.time(), step=15)
    return [float(value) for row in answer["data"]["result"] for _, value in row["values"]]


def panels_without_numbers(start):
    """Cada painel precisa de um número. Uma taxa precisa passar de zero, porque o script provoca todos os eventos."""
    empty = []
    for panel in request(f"{GRAFANA}/api/dashboards/uid/order-saga")["dashboard"]["panels"]:
        expressions = [target["expr"] for target in panel["targets"]]
        numbers = [value for expression in expressions for value in values_since(start, expression) if math.isfinite(value)]
        if not numbers or (any("rate(" in expression for expression in expressions) and max(numbers) <= 0):
            empty.append(panel["title"])
    return f"painéis sem números: {empty}" if empty else None


def metrics_match_the_database():
    shown = {labels["status"]: value for labels, value in query("max by (status) (last_over_time(order_saga_orders[1m]))")}
    counted = {status: 0 for status in STATUSES}
    counted.update((row.split("|")[0], int(row.split("|")[1]))
                   for row in sql("orders", "SELECT status, count(*) FROM orders GROUP BY status").splitlines())
    if shown != counted:
        return f"pedidos no painel {shown}, no banco {counted}"
    dead = {labels["service_name"]: value for labels, value in query("max by (service_name) (last_over_time(order_saga_dead_letters[1m]))")}
    stored = {service: int(sql(service, "SELECT count(*) FROM wolverine.wolverine_dead_letters")) for service in SERVICES}
    return None if dead == stored else f"mortas no painel {dead}, no banco {stored}"


def fail_reservations():
    """Um defeito no banco do Inventory, para a próxima reserva morrer."""
    sql("inventory", """
        CREATE FUNCTION check_fail() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'falha provocada pela verificação'; END $$;
        CREATE TRIGGER check_fail BEFORE INSERT ON reservation_items FOR EACH ROW EXECUTE FUNCTION check_fail()""")


def repair_reservations():
    sql("inventory", "DROP TRIGGER IF EXISTS check_fail ON reservation_items; DROP FUNCTION IF EXISTS check_fail()")


def dead_reservation_of(order):
    return sql("inventory", f"""
        SELECT exception_type FROM wolverine.wolverine_dead_letters
        WHERE position(convert_to('{order.id}', 'UTF8') IN body) > 0""")


def leaked(orders):
    """O que não pode estar na telemetria. Diz o nome do segredo, e nunca o valor. A comparação é feita aqui, e não na consulta."""
    passwords = {path.name: path.read_text().strip() for path in (ROOT / "deploy" / ".secrets").glob("*_password")}
    if not passwords or not all(passwords.values()):
        sys.exit("FALHOU: sem as senhas de deploy/.secrets, não há o que procurar na telemetria")
    forbidden = passwords | {f"a chave do pedido {order.id}": order.key for order in orders}
    telemetry = json.dumps([list(order.spans()) for order in orders]) + "\n".join(f"{stream} {text}" for _, stream, text in all_logs())
    return sorted(name for name, value in forbidden.items() if value in telemetry)


def collector_counts():
    """Quantos logs o coletor recebeu, entregou e perdeu. Diz em que ponto do caminho eles pararam."""
    names = "otelcol_(receiver_(accepted|refused)|exporter_(sent|send_failed|enqueue_failed))_log_records.*"
    try:
        counts = collections.Counter()
        for labels, value in query(f'{{__name__=~"{names}"}}'):
            counts[labels["__name__"]] += int(value)
    except (OSError, ValueError) as error:
        return f"o Prometheus também não responde: {error}"
    return f"coletor: {dict(counts)}"


def failure_was_logged(order):
    """Sem isto, a ausência dos segredos não provaria nada: os logs poderiam só não ter chegado."""
    services = {json.loads(stream).get("service_name") for _, stream, _ in all_logs()}
    if not SERVICES <= services:
        return f"só há logs de {sorted(services)}"
    found = any(order.trace in stream and "inventory" in stream for _, stream, _ in all_logs())
    return None if found else "falta o erro da reserva"


def main():
    start = time.time()
    # Uma execução interrompida pode ter deixado o defeito no banco.
    repair_reservations()
    first = Order()
    wait("o primeiro pedido é confirmado", first.is_confirmed)
    wait("o trace dele passa pelos três serviços, sem trechos soltos (A10)", first.trace_is_whole)

    fail_reservations()
    try:
        second = Order()
        wait("a reserva do segundo pedido morre", lambda: None if dead_reservation_of(second) else "ainda não")
        # Uma taxa só enxerga o que acontece depois da primeira leitura do contador.
        wait("a morte chega ao painel", lambda: None if query("wolverine_dead_letter_queue_Messages_total") else "ainda não")
        third = Order()
        wait("a reserva do terceiro pedido morre", lambda: None if dead_reservation_of(third) else "ainda não")
    finally:
        repair_reservations()
    wait("as contagens do painel batem com o banco (A11)", metrics_match_the_database, seconds=90)

    compose("exec", "-T", "inventory", "dotnet", "OrderSaga.Inventory.dll", "storage", "replay", "-t", dead_reservation_of(second))
    wait("a mensagem reprocessada leva o pedido até o fim (A9)", second.is_confirmed)
    wait("a outra, com o mesmo tipo de erro, também (A9)", third.is_confirmed)
    wait("o trace continua inteiro depois do reprocessamento (A10)", second.trace_is_whole)
    wait("todas as consultas do painel funcionam, e cada gráfico tem números (A11)", lambda: panels_without_numbers(start), seconds=120)

    wait("os logs dos três serviços e o erro da reserva chegaram ao Loki", lambda: failure_was_logged(second), explain=collector_counts)
    names = leaked([first, second, third])
    if names:
        sys.exit(f"FALHOU: a telemetria contém {names}")
    print("ok: nenhuma senha nem chave de idempotência na telemetria (S5)")

    for service in sorted(SERVICES | {"fake-gateway"}):
        restarts = subprocess.run(
            ["docker", "inspect", "--format", "{{.RestartCount}}", compose("ps", "-q", service)],
            check=True, capture_output=True, text=True).stdout.strip()
        if restarts != "0":
            sys.exit(f"FALHOU: {service} reiniciou {restarts} vezes")
    print("ok: nenhum serviço reiniciou")


if __name__ == "__main__":
    main()
