# Helm charts

## Description
Helm charts used to deploy *easytrade* on Kubernetes cluster using Helm 3+.

## Charts
List of helm charts:
- `easytrade` - Umbrella Helm chart to deploy multiple instances of `app` chart with different configuration.
- `easytrade/charts/app` - Helm chart for single microservice

## Installation

### Prerequisites
- Kubernetes 1.19+
- Helm 3.0+

### Install the chart

```bash
helm install $RELEASE_NAME oci://europe-docker.pkg.dev/dynatrace-demoability/helm/easytrade --version $CHART_VERSION
```

## Configuration

### Global Values

The following table lists the configurable global parameters and their default values.

| Parameter | Description | Default |
|-----------|-------------|---------|
| `global.image.baseRepository` | Base Docker registry URL for all services | `"europe-docker.pkg.dev/dynatrace-demoability/docker/easytrade"` |
| `global.image.tag` | Default image tag for all services | `latest` |
| `global.labels` | Additional labels to add to all resources | `{}` |
| `global.env` | Environment variables to add to all pods | `{}` |
| `global.dynatrace.version` | Dynatrace version identifier | `1.1.1` |
| `global.database.type` | Database backend: `mssql` or `postgres` | `mssql` |
| `global.database.name` | Database name | `TradeManagement` |
| `global.database.password` | Password used when no existing secret is given | `"yourStrong(!)Password"` |
| `global.database.existingSecret.name` | Read the DB password from this secret instead | `""` |
| `global.database.existingSecret.key` | Key within that secret | `password` |

> **NOTE:** `global.database.type` selects which connection string is rendered into the
> `<release>-connection-strings` secret. It does **not** enable the matching database
> workload - keep it in sync with `db-mssql.enabled` / `db-postgres.enabled` yourself.
> Any value other than `mssql` or `postgres` fails the render.

### Service Configuration

Each service can be configured individually. All services share the same configuration structure:

| Parameter | Description | Default |
|-----------|-------------|---------|
| `<service>.enabled` | Enable/disable the service | `true` |
| `<service>.image.repository` | Override the image repository for this service | Uses `global.image.baseRepository/<service>` |
| `<service>.image.tag` | Override the image tag for this service | Uses `global.image.tag` |
| `<service>.replicaCount` | Number of replicas | `1` |
| `<service>.workloadType` | Workload type: `deployment` or `statefulset` | `deployment` |
| `<service>.env` | Environment variables (key-value pairs) | `{}` |
| `<service>.envFromSecret` | Environment variables from secrets | `{}` |
| `<service>.resources.requests` | Resource requests (CPU, memory) | Service-specific |
| `<service>.resources.limits` | Resource limits (CPU, memory) | Service-specific |
| `<service>.service.enabled` | Create Kubernetes Service | `false` |
| `<service>.service.port` | Service port | `80` |
| `<service>.service.ports` | Multiple ports configuration | `[]` |
| `<service>.service.annotations` | Service annotations | `{}` |
| `<service>.rbac.create` | Create RBAC resources | `false` |
| `<service>.rbac.rules` | RBAC rules for Role | `[]` |
| `<service>.persistence.enabled` | Enable persistence (for StatefulSet) | `false` |
| `<service>.persistence.size` | Persistent volume size | `10Gi` |
| `<service>.persistence.mountPath` | Mount path for persistent volume | `""` |

### Available Services

The easytrade chart includes the following microservices:

- `background-service` - Consolidated data aggregation, content/pricing generation, credit-card manufacture/courier simulation, and (Kubernetes-only) problem-pattern operator
- `broker-service` - Trading broker service
- `credit-card-order-service` - Credit card order processing
- `db-mssql` - Microsoft SQL Server database (StatefulSet, enabled by default)
- `db-postgres` - PostgreSQL database (StatefulSet, disabled by default)
- `db-adapter` - gRPC service exposing the database behind a stable interface (pluggable backend: MSSQL/Postgres)
- `feature-flag-service` - Feature flag management
- `frontend` - React frontend application
- `loadgen` - Load generator
- `offer-service` - Offer management
- `pricing-service` - Pricing calculation
- `reverse-proxy` - Nginx reverse proxy
- `user-service` - Account and authentication service

The chart also deploys the simulated **Portfolio Insights and Alerts** demo feature: portfolio
figures, a concentration-risk badge, and target-price or profit/loss alerts with in-app
notifications. It uses simulated data and is **not financial advice**. It is gated end to end
by the feature flag `portfolio-insights-enabled`, which is off by default, so the shipped
values keep the feature off and the loadgen workload unchanged. Enable it at install time with
`--set feature-flag-service.env.ENABLE_PORTFOLIO_INSIGHTS="true"`, and optionally drive it from
loadgen with `--set loadgen.env.PORTFOLIO_INSIGHTS_ALERT_WEIGHT="1"`:

```bash
helm upgrade --install easytrade ./helm/easytrade -n easytrade --create-namespace \
  --set feature-flag-service.env.ENABLE_PORTFOLIO_INSIGHTS="true" \
  --set loadgen.env.PORTFOLIO_INSIGHTS_ALERT_WEIGHT="1"
```

The endpoints, runtime toggling and the demo walkthrough are in [Portfolio insights (demo feature)](../../README.md#portfolio-insights-demo-feature).

### Example Configurations

#### Minimal installation with specific services

```yaml
global:
  image:
    tag: "v1.0.0"

# Enable only core services
user-service:
  enabled: true
broker-service:
  enabled: true
db-mssql:
  enabled: true
frontend:
  enabled: true
reverse-proxy:
  enabled: true

# Disable all other services
background-service:
  enabled: false
loadgen:
  enabled: false
# ... etc
```

#### Custom environment variables

```yaml
global:
  env:
    DT_RELEASE_STAGE: production
    DT_RELEASE_VERSION: "1.2.3"
  labels:
    environment: prod
    team: platform

broker-service:
  enabled: true
  env:
    CUSTOM_CONFIG: "value"
    LOG_LEVEL: "debug"
```

**Portfolio Insights variables.** `values.yaml` declares three variables for the Portfolio
Insights demo feature. Their defaults keep the feature off and the loadgen workload unchanged.

| Variable | Service (values key) | Default | Purpose |
|----------|----------------------|---------|---------|
| `ENABLE_PORTFOLIO_INSIGHTS` | `feature-flag-service.env` | `"false"` | Startup default of the `portfolio-insights-enabled` flag. A restart restores this value. It can be toggled at runtime with `PUT /v1/flags/portfolio-insights-enabled` unless `ENABLE_MODIFY` is `false` |
| `ALERT_EVALUATION_INTERVAL_SECONDS` | `broker-service.env` | `"60"` | Seconds between alert evaluation cycles. Valid range 1–4294967; any other value falls back to 60 with a warning |
| `PORTFOLIO_INSIGHTS_ALERT_WEIGHT` | `loadgen.env` | `"0"` | Weight of the `portfolio_insights_alert` visit. `0` keeps it off (opt-in), so the existing workload is unchanged |

The values-file equivalent of the `--set` demo values in [Available Services](#available-services):

```yaml
feature-flag-service:
  env:
    ENABLE_PORTFOLIO_INSIGHTS: "true"
loadgen:
  env:
    PORTFOLIO_INSIGHTS_ALERT_WEIGHT: "1"
```

Write these values as quoted strings, as `values.yaml` does; the chart renders every `env`
entry into the pod as a quoted string.

#### Database with persistence

```yaml
db-mssql:
  enabled: true
  workloadType: statefulset
  persistence:
    enabled: true
    size: 50Gi
    mountPath: /var/opt/mssql
  resources:
    requests:
      cpu: 500m
      memory: 2Gi
    limits:
      cpu: "2"
      memory: 4Gi
```

**Getting the Portfolio Insights `Alerts` table.** The table ships inside the `db-mssql` and
`db-postgres` images (`sql-alerts.sql` and `13-alerts.sql`), so a database initialised from an
image that contains the script has it. An existing database needs one of the steps below.

- **No safe automatic upgrade.** No init script upgrades an existing database safely.
  - PostgreSQL runs its init scripts only for an empty data directory, so it never reruns
    them against existing data.
  - MSSQL reruns its whole script list on every start without stopping on errors. The guarded
    `sql-alerts.sql` would create a missing `Alerts` table, but the same run replays the seed
    scripts against the surviving data and adds the preset accounts and their holdings a
    second time. Restarting a persistent MSSQL database is therefore not a safe way to get
    the table, and a `helm upgrade` that changes the database image restarts its pod too.
- **Persistence off (the default).** `persistence` is commented out for `db-mssql` and
  `db-postgres` in `values.yaml`, so a new database pod starts empty and initialises the full
  schema, `Alerts` included, from the new image.
- **Persistence on** (`persistence.enabled: true` with a `mountPath`, as in the example above).
  - `helm uninstall` leaves the StatefulSet's PersistentVolumeClaim in place, so a reinstall
    reuses the old data. A fresh database needs that PVC deleted explicitly, and deleting it
    **destroys the data**.
  - Look the claim up before uninstalling instead of deriving its name. With the default
    names it is `data-easytrade-db-mssql-0` (claim template `data`, StatefulSet
    `easytrade-db-mssql`), but `fullnameOverride`, `nameOverride`, a release name that
    already contains `db-mssql` or `db-postgres`, and truncation to 63 characters all change
    it.
  - From the repository root, set the kube context of the release's cluster, the release, its
    namespace and the database's label. Every command below names that context, helm with
    `--kube-context` and kubectl with `--context`, so both act on one cluster whatever
    `HELM_KUBECONTEXT` or the current context say.
  - Helm also reads the `HELM_KUBE*` variables, such as `HELM_KUBEAPISERVER` and
    `HELM_KUBETOKEN`, and applies them over the context's own server and credentials, while
    kubectl reads none of them, so the block removes every `HELM_KUBE*` variable from the
    shell and both clients take the server and credentials from the same kubeconfig context;
    keep `KUBECONFIG` unchanged in that shell.

  The block sets `verified` and lists the release's StatefulSets with their
  `app.kubernetes.io/name` label in the last column only when no `HELM_KUBE*` variable is
  left, `ctx` is exactly one of the kubeconfig's contexts, its cluster answers within 20 s and
  `helm status` finds the release there:

  ```bash
  ctx=my-cluster       # the release's kube context, exactly as `kubectl config get-contexts -o name` lists it
  release=easytrade    # your release name
  namespace=easytrade  # its namespace
  app=db-mssql         # the database's app.kubernetes.io/name label: db-mssql or db-postgres by default
  verified=
  unset "${!HELM_KUBE@}"   # Helm's connection overrides; a readonly one stays and stops below
  if [ -z "${!HELM_KUBE*}" ] && [ -n "$ctx" ] &&
    kubectl config get-contexts -o name | grep -xF -- "$ctx" > /dev/null &&
    kubectl --context "$ctx" --request-timeout 20s version > /dev/null &&
    helm --kube-context "$ctx" status "$release" -n "$namespace" > /dev/null; then
    verified="$ctx/$namespace/$release"
    kubectl --context "$ctx" get statefulset -n "$namespace" -l "app.kubernetes.io/instance=$release" -L app.kubernetes.io/name
  else
    echo "stopped: a HELM_KUBE* variable is still set, $ctx is not a kubeconfig context, its cluster did not answer, or it has no release $release in $namespace" >&2
  fi
  ```

  The label is the subchart's name unless that subchart sets `nameOverride`; it is then the
  override cut to 63 characters, with a trailing `-` removed (`custom-postgres-` gives
  `custom-postgres`). If the database's label differs from `app`, set `app` to the value
  shown. Then, in the same shell, identify the StatefulSet, the claim its pod mounts and the
  release's own values:

  ```bash
  sts=$(kubectl --context "$ctx" get statefulset -n "$namespace" \
    -l "app.kubernetes.io/instance=$release,app.kubernetes.io/name=$app" \
    -o jsonpath='{.items[*].metadata.name}')
  pvc=$(kubectl --context "$ctx" get pod "$sts-0" -n "$namespace" \
    -o jsonpath='{.spec.volumes[?(@.name=="data")].persistentVolumeClaim.claimName}')
  values=$(mktemp)   # new private file (mode 600) outside the checkout
  helm --kube-context "$ctx" get values "$release" -n "$namespace" -o yaml > "$values"
  printf 'context: %s\nstatefulset: %s\nclaim: %s\nvalues: %s\n' "$ctx" "$sts" "$pvc" "$values"
  ```

  `helm get values` saves the values the release was installed with, such as its dialect,
  persistence and image settings, so the reinstall keeps them. The file holds every value you
  set, passwords such as `global.database.password` included, so delete it when you are done.
  The block below runs nothing destructive unless no `HELM_KUBE*` variable has been set since
  the first block, `verified` still names `ctx`, `namespace` and `release`, the lookup found
  exactly one StatefulSet and one claim, that claim exists in `ctx`, and the values file is
  not empty. The `HELM_KUBE*` check keeps helm's uninstall and reinstall in the cluster where
  kubectl deletes the claim. In the same shell:

  ```bash
  if [ -z "${!HELM_KUBE*}" ] && [ -n "$verified" ] && [ "$verified" = "$ctx/$namespace/$release" ] &&
    [ "$(echo "$sts" | wc -w)" -eq 1 ] && [ "$(echo "$pvc" | wc -w)" -eq 1 ] && [ -s "$values" ] &&
    kubectl --context "$ctx" get pvc "$pvc" -n "$namespace" > /dev/null; then
    helm --kube-context "$ctx" uninstall "$release" -n "$namespace" &&
      kubectl --context "$ctx" delete pvc "$pvc" -n "$namespace" &&   # destroys the data
      helm --kube-context "$ctx" upgrade --install "$release" ./helm/easytrade -n "$namespace" -f "$values" &&
      rm -f "$values"
  else
    echo "stopped: expected no HELM_KUBE* variable, a verified context, one StatefulSet, one existing claim and a non-empty $values" >&2
  fi
  ```

  Each step runs only when the one before it succeeded. After a failure the remaining steps
  do not run and the values file stays at the printed path for a retry; only a successful
  reinstall removes it.

  The database image's tag is `db-mssql.image.tag` or `db-postgres.image.tag` where the saved
  values set it, which takes precedence, and `global.image.tag` otherwise. It must name a
  database image that contains the script; where it does not, set that key to a newer tag on
  the `helm upgrade` line, for example with `--set global.image.tag=` followed by the tag.
  `./helm/easytrade` is this checkout's chart; reinstall from the chart you installed from if
  it differs.

- **Keeping existing data.** Back up the database first, then apply the dialect's script once,
  by hand, inside the running database pod. Both scripts are guarded
  (`IF OBJECT_ID(...) IS NULL` / `CREATE TABLE IF NOT EXISTS`), so a repeat is harmless.
  The pod is pod 0 of the database StatefulSet, found with the same lookup as above and in the
  same kube context, which every command below names; with a `nameOverride`, set `app` to the
  label the listing above shows:

  ```bash
  ctx=my-cluster       # the release's kube context, exactly as `kubectl config get-contexts -o name` lists it
  release=easytrade    # your release name
  namespace=easytrade  # its namespace
  app=db-mssql         # the database's app.kubernetes.io/name label: db-mssql or db-postgres by default

  sts=$(kubectl --context "${ctx:?}" get statefulset -n "$namespace" \
    -l "app.kubernetes.io/instance=$release,app.kubernetes.io/name=$app" \
    -o jsonpath='{.items[*].metadata.name}')
  printf 'statefulset: %s\n' "$sts"   # continue only when it shows exactly one name
  ```

  - MSSQL: the image keeps its scripts in `/my-app`, and `SA_PASSWORD` is the pod's
    secret-backed environment variable, which reaches `sqlcmd` through `SQLCMDPASSWORD`, not
    its command line. The MSSQL scripts always use `TradeManagement`:
    `create-database.sql` creates it and every script starts with `USE [TradeManagement]`.

    ```bash
    kubectl --context "$ctx" exec -n "$namespace" "$sts-0" -- bash -c \
      'SQLCMDPASSWORD="$SA_PASSWORD" /opt/mssql-tools/bin/sqlcmd -S localhost -U sa -b -I -i /my-app/sql-alerts.sql'
    ```

  - PostgreSQL: the image keeps its scripts in `/docker-entrypoint-initdb.d`, and the database
    is the pod's `POSTGRES_DB`, which the chart sets from `global.database.name`:

    ```bash
    kubectl --context "$ctx" exec -n "$namespace" "$sts-0" -- sh -c \
      'psql -v ON_ERROR_STOP=1 -U postgres -d "$POSTGRES_DB" -f /docker-entrypoint-initdb.d/13-alerts.sql'
    ```

  - A pod still running an older image has no such file. Copy the dialect's script in from a
    checkout first, then pass its `/tmp` path (`/tmp/sql-alerts.sql` or `/tmp/13-alerts.sql`)
    instead of the image path in the command above:

    ```bash
    # MSSQL
    kubectl --context "$ctx" cp src/db/mssql/sql-scripts/sql-alerts.sql "$namespace/$sts-0:/tmp/sql-alerts.sql"
    # PostgreSQL
    kubectl --context "$ctx" cp src/db/postgres/sql-scripts/13-alerts.sql "$namespace/$sts-0:/tmp/13-alerts.sql"
    ```

The per-dialect script layout is in [`src/db/README.md`](../../src/db/README.md), and the
general procedure in the root README's [Database](../../README.md#database) section.

#### Service with RBAC

```yaml
background-service:
  enabled: true
  rbac:
    create: true
    rules:
      - apiGroups: [""]
        resources: ["services", "pods", "events"]
        verbs: ["get", "list", "watch", "create", "delete", "patch", "update"]
      - apiGroups: ["apps"]
        resources: ["deployments", "replicasets"]
        verbs: ["get", "list", "watch", "create", "delete", "patch", "update"]
```

#### Multiple ports configuration

```yaml
<service>:
  enabled: true
  service:
    enabled: true
    ports:
      - port: 8080
        targetPort: 8080
        protocol: TCP
        name: http
      - port: 9090
        targetPort: 9090
        protocol: TCP
        name: metrics
```

## Upgrading

```bash
helm upgrade easytrade ./helm/easytrade -n easytrade -f custom-values.yaml
```

## Uninstalling

```bash
helm uninstall easytrade -n easytrade
```

## Development

The root `Makefile` wraps install and uninstall:

```bash
make k8s-install          # upgrade --install from this local chart
make k8s-install-remote   # upgrade --install from the published OCI chart
make k8s-uninstall
```

Release name, namespace and chart path are overridable:
`make k8s-install HELM_RELEASE=easytrade-test HELM_NAMESPACE=easytrade-test`.

> **NOTE:** These targets do **not** resolve subchart dependencies for you. Run
> `helm dependency update helm/easytrade` yourself after changing `Chart.yaml`.

### Update dependencies

Required before linting, templating or installing — the umbrella chart declares 13
`file://./charts/app` dependencies that must be packaged into `charts/` first.

```bash
helm dependency update helm/easytrade
```

This writes `Chart.lock` and `charts/app-0.1.0.tgz`; both are build artifacts and
are gitignored.

### Lint the chart

```bash
helm lint helm/easytrade
```

### Template rendering

```bash
# Render templates to verify output (values.yaml is the chart's default values file)
helm template easytrade helm/easytrade

# The same render on PostgreSQL instead of MSSQL
helm template easytrade helm/easytrade --set global.database.type=postgres --set db-mssql.enabled=false --set db-postgres.enabled=true

# Debug mode
helm install easytrade ./helm/easytrade --dry-run --debug
```

[Verifying a stack](../../README.md#verifying-a-stack) in the root README checks the three
Portfolio Insights variables in the rendered Deployments on both dialects, and installs each
dialect into its own disposable namespace.

## References
- https://helm.sh/docs/howto/charts_tips_and_tricks/#complex-charts-with-many-dependencies
- [Helm Documentation](https://helm.sh/docs/)
- [Kubernetes Documentation](https://kubernetes.io/docs/home/)
