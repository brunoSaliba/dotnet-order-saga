"""Confere, no cluster kind em execução, o que o manifest promete: rede, privilégios, segredos, probes e telemetria.

Invariantes S6, C4 e C5 e critério A18 da FEAT-005. Usa só a biblioteca padrão e fala com o cluster por dentro do nó,
então não depende do kubeconfig da máquina. Uso: python tests/kubernetes/check_isolation.py
"""

import json
import subprocess
import sys
import time
import urllib.parse
import urllib.request

NODE = "order-saga-control-plane"
GRAFANA = "http://127.0.0.1:3001"
SERVICES = {"orders", "inventory", "payments", "fake-gateway"}
WITH_MESSAGES = {"orders", "inventory", "payments"}
PUBLISHED = {"6443/tcp": "a API do Kubernetes", "30080/tcp": "a API de pedidos", "30300/tcp": "o Grafana"}

# Quem alcança o quê, como nas redes do docker-compose.yml. O que não está aqui precisa ser recusado.
ALLOWED = (
    {(service, "postgres:5432") for service in SERVICES}
    | {(service, target) for service in WITH_MESSAGES for target in ("rabbitmq:5672", "grafana:4317")}
    | {("payments", "fake-gateway:8080")})
SOURCES = sorted(SERVICES | {"postgres", "rabbitmq", "grafana", "desconhecido"})
SERVICE_TARGETS = ["postgres:5432", "rabbitmq:5672", "grafana:4317", "grafana-ui:3000", "orders:8080", "fake-gateway:8080"]
# Portas abertas que nenhum Service publica. Só dá para tentar pelo endereço do pod.
POD_TARGETS = [
    "rabbitmq:15672", "rabbitmq:25672", "rabbitmq:4369", "grafana:4318", "grafana:9090", "grafana:3100", "grafana:3200",
    "inventory:8080", "payments:8080"]
NODE_PORTS = [30080, 30300, 6443]
# As portas publicadas (kind.yaml), pelo endereço que o Docker Desktop dá à máquina. No Linux ele não existe.
HOST, HOST_PORTS = "host.docker.internal", [8081, 3001]

# As senhas que cada Secret contém, pelo nome. Os valores nunca são lidos.
DATABASE, MESSAGING = "Database__Password", "Messaging__Password"
SECRET_KEYS = (
    {name: {DATABASE, MESSAGING} for service in WITH_MESSAGES for name in (service, f"{service}-prepare")}
    | {"fake-gateway": {DATABASE}, "fake-gateway-prepare": {DATABASE}, "rabbitmq": {"rabbitmq_definitions.json"}}
    | {"postgres": {"postgres_password"}
        | {f"{database}_{role}_password" for database in ("orders", "inventory", "payments", "gateway") for role in ("owner", "app")}})


def run(*command, stdin=None):
    return subprocess.run(command, input=stdin, capture_output=True, text=True, encoding="utf-8")


def kubectl(*command, stdin=None):
    return run("docker", "exec", "-i", NODE, "kubectl", "--kubeconfig=/etc/kubernetes/admin.conf", "-n", "order-saga", *command, stdin=stdin)


def output(result):
    if result.returncode != 0:
        sys.exit(f"FALHOU: {' '.join(result.args[:8])}: {result.stderr.strip()}")
    return result.stdout


def verdict(what, problems):
    if problems:
        sys.exit(f"FALHOU: {what}: {problems}")
    print(f"ok: {what}")


def check_published_ports():
    ports = json.loads(output(run("docker", "inspect", "--format", "{{json .NetworkSettings.Ports}}", NODE)))
    published = {port: {binding["HostIp"] for binding in bindings} for port, bindings in ports.items() if bindings}
    verdict(
        f"a máquina só publica {', '.join(PUBLISHED.values())}, em 127.0.0.1 (S6)",
        None if published == {port: {"127.0.0.1"} for port in PUBLISHED} else published)


def probe_pod(source, image, addresses):
    """Um pod com o rótulo de um serviço, que tenta todos os destinos. Nunca fica pronto, então não recebe chamadas."""
    attempts = [
        f"(getent hosts {target.split(':')[0]} >/dev/null || {{ echo '{name} sem-dns'; exit; }}; "
        f"nc -z -w 3 {target.replace(':', ' ')} && echo '{name} alcança' || echo '{name} recusado') &"
        for name, target in addresses.items()]
    return {
        "apiVersion": "v1", "kind": "Pod",
        "metadata": {"name": f"check-{source}", "labels": {"app": source, "check": "isolation"}},
        "spec": {
            "restartPolicy": "Never", "automountServiceAccountToken": False, "enableServiceLinks": False,
            "securityContext": {"runAsNonRoot": True, "runAsUser": 70, "seccompProfile": {"type": "RuntimeDefault"}},
            "containers": [{
                "name": "check", "image": image,
                # A espera dá tempo de as regras de rede conhecerem o pod.
                "command": ["sh", "-c", "sleep 5\n" + "\n".join(attempts) + "\nwait"],
                "readinessProbe": {"exec": {"command": ["false"]}},
                "resources": {"requests": {"cpu": "10m", "memory": "16Mi"}, "limits": {"memory": "64Mi"}},
                "securityContext": {"allowPrivilegeEscalation": False, "capabilities": {"drop": ["ALL"]}}}]}}


def by_node(target, by_app):
    """O nó não resolve os nomes dos Services, então usa o endereço do pod."""
    name, port = target.split(":")
    app = name.removesuffix("-ui")
    return f"{by_app[app]['status']['podIP']}:{port}" if app in by_app else target


def remove_probe_pods():
    output(kubectl("delete", "pod", "-l", "check=isolation", "--now", "--ignore-not-found"))


def check_network(pods):
    by_app = {pod["metadata"]["labels"]["app"]: pod for pod in pods}
    image = by_app["postgres"]["spec"]["containers"][0]["image"]
    node = by_app["postgres"]["status"]["hostIP"]
    addresses = {target: target for target in SERVICE_TARGETS}
    for target in POD_TARGETS:
        app, port = target.split(":")
        addresses[f"pod {target}"] = f"{by_app[app]['status']['podIP']}:{port}"
    addresses |= {f"nó:{port}": f"{node}:{port}" for port in NODE_PORTS}

    if run("docker", "exec", NODE, "getent", "hosts", HOST).returncode == 0:
        addresses |= {f"máquina:{port}": f"{HOST}:{port}" for port in HOST_PORTS}

    # O nó não passa pelas regras. Se nem ele conectasse, a porta estaria fechada, e a recusa não provaria nada.
    closed = [
        name for name, target in addresses.items()
        if run("docker", "exec", NODE, "timeout", "3", "bash", "-c", f"</dev/tcp/{by_node(target, by_app).replace(':', '/')}").returncode != 0]
    verdict("todas as portas testadas estão abertas para o nó", closed)

    remove_probe_pods()
    try:
        items = [probe_pod(source, image, addresses) for source in SOURCES]
        output(kubectl("apply", "-f", "-", stdin=json.dumps({"apiVersion": "v1", "kind": "List", "items": items})))
        output(kubectl("wait", "pod", "-l", "check=isolation", "--for=jsonpath={.status.phase}=Succeeded", "--timeout=90s"))
        wrong = []
        for source in SOURCES:
            seen = dict(line.rsplit(" ", 1) for line in output(kubectl("logs", f"check-{source}")).splitlines())
            for target in addresses:
                expected = "alcança" if (source, target) in ALLOWED else "recusado"
                if seen.get(target) != expected:
                    wrong.append(f"{source} -> {target}: {seen.get(target)}, esperado {expected}")
    finally:
        remove_probe_pods()
    verdict(f"{len(SOURCES) * len(addresses)} conexões entre pods, {len(ALLOWED)} permitidas e o resto recusado (S6)", wrong)


def check_privileges(pods):
    refused = kubectl("run", "check-privileges", "--image=postgres", "--dry-run=server")
    verdict(
        "o cluster recusa um pod sem as restrições (C4)",
        None if refused.returncode != 0 and "violates PodSecurity" in refused.stderr else refused.stdout + refused.stderr)
    writable = [
        f"{pod['metadata']['name']}/{container['name']}"
        for pod in pods if pod["metadata"]["labels"]["app"] in SERVICES
        for container in pod["spec"]["initContainers"] + pod["spec"]["containers"]
        if not container["securityContext"].get("readOnlyRootFilesystem")]
    verdict("o sistema de arquivos dos serviços é só para leitura (C4)", writable)
    privileged = [
        f"{pod['metadata']['name']}/{container['name']}"
        for pod in pods for container in pod["spec"].get("initContainers", []) + pod["spec"]["containers"]
        if not pod["spec"]["securityContext"].get("runAsNonRoot")
        or container["securityContext"].get("allowPrivilegeEscalation") is not False
        or container["securityContext"].get("capabilities") != {"drop": ["ALL"]}]
    verdict("nenhum contêiner roda como root nem com privilégios (C4)", privileged)


def check_secrets(pods):
    """Cada contêiner monta só o próprio Secret. O nome termina com um hash, que o Kustomize acrescenta."""
    wrong = []
    keys = output(kubectl(
        "get", "secrets", "-o", "go-template={{range .items}}{{.metadata.name}}{{range $key, $_ := .data}} {{$key}}{{end}}{{\"\\n\"}}{{end}}"))
    keys_of = {name: set(rest) for name, *rest in (line.split() for line in keys.splitlines())}
    for pod in pods:
        app = pod["metadata"]["labels"]["app"]
        for volume in pod["spec"]["volumes"]:
            if not volume.keys() & {"secret", "configMap", "emptyDir", "persistentVolumeClaim"}:
                wrong.append(f"{app} tem um volume de tipo inesperado: {volume['name']}")
            if "secret" in volume:
                name = volume["secret"]["secretName"]
                if keys_of[name] != SECRET_KEYS.get(name.rsplit("-", 1)[0]):
                    wrong.append(f"{name} contém {sorted(keys_of[name])}")
        volumes = {v["name"]: v["secret"]["secretName"].rsplit("-", 1)[0] for v in pod["spec"]["volumes"] if "secret" in v}
        for container in pod["spec"].get("initContainers", []) + pod["spec"]["containers"]:
            expected = {f"{app}-prepare"} if container["name"] == "prepare" else set() if app == "grafana" else {app}
            mounted = {volumes[mount["name"]] for mount in container["volumeMounts"] if mount["name"] in volumes}
            from_environment = "envFrom" in container or any("valueFrom" in entry for entry in container.get("env", []))
            cluster_credential = any("serviceaccount" in mount["mountPath"] for mount in container["volumeMounts"])
            if mounted != expected or from_environment or cluster_credential:
                wrong.append(f"{app}/{container['name']} monta {sorted(mounted)}")
    verdict("cada contêiner só recebe as próprias senhas, e nenhum recebe credencial do cluster (C5)", wrong)


def check_probes_and_resources(pods):
    missing = []
    for pod in pods:
        service = pod["metadata"]["labels"]["app"] in SERVICES
        for container in pod["spec"].get("initContainers", []) + pod["spec"]["containers"]:
            resources, running = container["resources"], container["name"] != "prepare"
            present = {
                "requests de CPU": "cpu" in resources.get("requests", {}),
                "requests de memória": "memory" in resources.get("requests", {}),
                "limite de memória": "memory" in resources.get("limits", {}),
                "limite de CPU": "cpu" in resources.get("limits", {}) or not service,
                "readiness": "readinessProbe" in container or not running,
                "startup": "startupProbe" in container or not (service and running),
                "liveness": "livenessProbe" in container or not (service and running)}
            missing += [f"{pod['metadata']['name']}/{container['name']} sem {name}" for name, there in present.items() if not there]
    verdict("todo contêiner tem requests, limites e as probes combinadas (A18)", missing)


def check_telemetry():
    """As regras de rede não podem ter cortado as métricas, que saem a cada 15 segundos."""
    query = urllib.parse.urlencode({"query": "count by (service_name) (dotnet_assembly_count)"})
    deadline = time.monotonic() + 60
    while True:
        try:
            with urllib.request.urlopen(f"{GRAFANA}/api/datasources/proxy/uid/prometheus/api/v1/query?{query}", timeout=15) as response:
                services = {row["metric"].get("service_name") for row in json.load(response)["data"]["result"]}
            missing = WITH_MESSAGES - services
        # O Grafana responde antes de o Prometheus dele estar pronto.
        except OSError as error:
            missing = error
        if not missing or time.monotonic() > deadline:
            break
        time.sleep(2)
    verdict("as métricas dos três serviços chegam ao Grafana", missing)


def main():
    pods = json.loads(output(kubectl("get", "pods", "-l", "check!=isolation", "-o", "json")))["items"]
    apps = sorted(pod["metadata"]["labels"]["app"] for pod in pods)
    # Um pod a menos faria as conferências abaixo passarem sem olhar para ele. Um a mais seria uma troca em andamento.
    verdict("há um pod de cada", None if apps == sorted(SERVICES | {"postgres", "rabbitmq", "grafana"}) else apps)
    check_published_ports()
    check_privileges(pods)
    check_secrets(pods)
    check_probes_and_resources(pods)
    check_network(pods)
    check_telemetry()


if __name__ == "__main__":
    main()
