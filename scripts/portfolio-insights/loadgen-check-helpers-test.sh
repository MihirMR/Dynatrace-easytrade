#!/usr/bin/env bash
# Unit tests of the helpers in scripts/portfolio-insights/loadgen-check.sh that its own suite,
# scripts/portfolio-insights/loadgen-check-test.sh, and scripts/portfolio-insights/harness-test.sh
# leave uncovered, run without a stack:
#   - option parsing, the count rule of --weight and --minutes, and the tool check with its
#     bounded compose plugin probe;
#   - the HTTP wrapper and the curl policy that keeps an ambient curl configuration out of its
#     requests, the bounded poll and loadgen's output read through Compose;
#   - the stats-line parser, the visit-family rules applied to its breakdown, the family, failRate
#     and run A/B comparison checks built on them, and the per-minute progress lines;
#   - setup's stack checks, its target check of a base URL another stack serves, and the loadgen
#     image it pins, the flag switch, the weighted, bounded
#     loadgen recreate that neither builds nor pulls and its image check, the wait for the first
#     visit and run A;
#   - the per-project run lock: taking it, refusing a run another run's lock stops, naming that
#     run from a regular owner file read within its time limit, and releasing it;
#   - the created, resolved and unresolved ids of loadgen's output, the ids it owns for cleanup,
#     and the count of visits between opening the page and their create outcome;
#   - the read-only Alerts count: SQL, client and client time limits per dialect, refusal of
#     non-canonical ids, chunking, aggregation across chunks, client failures and timeouts;
#   - run B's outcomes check, the per-family table, the end of the run and the cleanup run on
#     exit: owned alerts deleted, a DELETE retried after a transport error, owned and deleted
#     lists that cannot be read or written, the flag restored, and the exit status;
#   - the recovery record of a run directory and the --resume-cleanup run that deletes the owned
#     alerts a cleanup left and the run saw created, once the run directory's files pass the
#     ownership, link, write and Windows ACL checks, every directory above it and each link on
#     its way passes the location checks, each file is still the one checked once copied, and
#     Docker shows the project's reverse proxy published on the address --base-url names, under
#     the project's run lock, which it releases however it ends, working only in the directory it
#     makes for its copies.
# loadgen-check-test.sh covers the rest: run B's drain and owned-id audit, loadgen's log
# sanitizer, setup's restorability check, the drain of the loadgen found at start, the restore
# of loadgen and the flag-off window. harness-test.sh covers container_env, the time limits of
# the bounded Docker calls and the cleanup of a window still open.
# The script is sourced, which defines its functions without running it. docker, curl, date and
# sleep are then replaced by bash functions that record each call and answer from files the case
# writes: loadgen's output, a reverse-proxy log, a fake Alerts table, HTTP responses and a fake
# clock; od gives the target check fixed random bytes. timeout is
# replaced too, so the Docker calls the script bounds with timeout(1) reach the docker stub.
# The Windows ACL reads are replaced as well (path_dacl, windows_user_sid), so a resume case
# reads the ACL it sets up; one case alone reads a real ACL, on Windows only, and one runs the
# script's own path_dacl against a stub cygpath and icacls.exe, to see where it saves the ACL.
# The lock_refusal cases alone source the script in a fresh bash run under the real timeout(1),
# since the time limit of the owner read is what they test. The ambient curl configuration case
# alone runs the real curl, against closed loopback ports, since curl's reading of that
# configuration is what it tests.
# Nothing reaches Docker, the network or a database, and no case waits in real time but the
# owner read that never ends, for the one second its lowered limit allows. The
# harness itself starts as few processes as it can, since each one is slow to start under Git
# Bash.
#
# Usage: scripts/portfolio-insights/loadgen-check-helpers-test.sh [--help]
#   --help  Show this help and exit
#
# Needs bash, jq and coreutils. Prints one PASS or FAIL line per case, where a matrix case names
# each failing row, and a final SUMMARY line. Exits 0 when every case passes, 1 when any case
# fails, and 2 on a usage error, a missing tool or a loadgen-check.sh that cannot be sourced. The
# run's temporary directory is removed on exit.

set -euo pipefail

T_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
T_SCRIPT="$T_DIR/loadgen-check.sh"

t_usage() {
    cat <<'EOF'
Usage: scripts/portfolio-insights/loadgen-check-helpers-test.sh [--help]
  --help  Show this help and exit
EOF
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --help)
            t_usage
            exit 0
            ;;
        *)
            echo "Unknown option: $1" >&2
            t_usage >&2
            exit 2
            ;;
    esac
done

for t_tool in jq awk sed grep sort comm paste tr wc mktemp cmp head timeout mkfifo ln chmod stat; do
    if ! command -v "$t_tool" >/dev/null 2>&1; then
        echo "$t_tool is required on PATH." >&2
        exit 2
    fi
done
if [[ ! -f "$T_SCRIPT" ]]; then
    echo "loadgen-check.sh not found next to this test: $T_SCRIPT" >&2
    exit 2
fi

T_TMP=""
t_cleanup() {
    local status=$?
    trap - EXIT
    if [[ -n "$T_TMP" ]]; then
        rm -rf "$T_TMP"
    fi
    exit "$status"
}
trap t_cleanup EXIT
trap 'exit 130' INT TERM

if ! T_TMP="$(mktemp -d "${TMPDIR:-/tmp}/loadgen-check-helpers-test.XXXXXX")"; then
    echo "Could not create a temporary directory under ${TMPDIR:-/tmp}." >&2
    exit 2
fi
# Its physical path, the one a resume names a run directory by once it checked it
# (trusted_location).
if ! t_physical="$(cd -P -- "$T_TMP" && pwd -P)"; then
    echo "Could not resolve the temporary directory $T_TMP." >&2
    exit 2
fi
T_TMP="$t_physical"
# The case directories, made in one process rather than one per case.
mkdir -p "$T_TMP"/case-{1..100}/{run,stub}

# shellcheck source-path=SCRIPTDIR source=loadgen-check.sh
if ! source "$T_SCRIPT"; then
    echo "Sourcing $T_SCRIPT failed." >&2
    exit 2
fi

# Bounds of the first-visit wait and of run B's drain, shortened so a case that never gets there
# takes two or three polls of the fake clock.
START_TIMEOUT_SECONDS=10
START_STEP_SECONDS=5
QUIESCE_TIMEOUT_SECONDS=5
QUIESCE_STEP_SECONDS=5

# Synthetic image ids, as docker image inspect and docker inspect print them: the loadgen image
# setup resolves, which every stub container runs, and another build.
T_IMAGE_ID="sha256:0123456789ab0123456789ab0123456789ab0123456789ab0123456789ab0123"
printf -v T_OTHER_IMAGE_ID 'sha256:%064d' 2
# The start of a compose call bounded by DOCKER_CALL_TIMEOUT_SECONDS, as the timeout stub records
# it: hard_timeout's TERM LOG_PROBE_KILL_SECONDS before the limit, then docker compose for the
# project and its compose file.
T_BOUNDED_COMPOSE="-k 5 55 docker compose -p et-test -f compose.dev.yaml"
# Synthetic canonical alert ids.
ID1="00000001-0000-4000-8000-000000000001"
ID2="00000002-0000-4000-8000-000000000002"
ID3="00000003-0000-4000-8000-000000000003"
ID4="00000004-0000-4000-8000-000000000004"
ID5="00000005-0000-4000-8000-000000000005"
# 36 dashes: as long as a UUID, but not one.
printf -v T_DASHES '%36s' ''
T_DASHES="${T_DASHES// /-}"
# The message the stub curl prints on a transport error.
T_CURL_REFUSED="curl: (7) Failed to connect to stub.invalid port 80: Connection refused"
# The flag as feature-flag-service serializes flag/model.go's Flag, off and on: every field, with
# enabledAt only while it is on, as SetEnabled sets it.
T_FLAG_OFF='{"id":"portfolio-insights-enabled","enabled":false,"name":"Portfolio insights","description":"When enabled, shows the simulated Portfolio Insights page and alerts and enables alert evaluation in broker-service. Demo feature, not financial advice.","isModifiable":true,"tag":"feature"}'
T_FLAG_ON='{"id":"portfolio-insights-enabled","enabled":true,"name":"Portfolio insights","description":"When enabled, shows the simulated Portfolio Insights page and alerts and enables alert evaluation in broker-service. Demo feature, not financial advice.","isModifiable":true,"tag":"feature","enabledAt":"2026-01-01T00:00:00Z"}'

# ---------------------------------------------------------------------------------------------
# Reporting

cases_passed=0
cases_failed=0
t_reasons=()

# t_text TEXT: TEXT on one line, for a FAIL reason.
t_text() {
    local text="${1//$'\r'/\\r}"
    printf '%s' "${text//$'\n'/\\n}"
}

# t_expect WHAT ACTUAL EXPECTED: records a reason when ACTUAL is not EXPECTED.
t_expect() {
    if [[ "$2" != "$3" ]]; then
        t_reasons+=("$1: got [$(t_text "$2")], expected [$(t_text "$3")]")
    fi
}

# t_has_line FILE LINE: whether FILE holds LINE as a whole line.
t_has_line() {
    local line
    while IFS= read -r line || [[ -n "$line" ]]; do
        if [[ "$line" == "$2" ]]; then
            return 0
        fi
    done <"$1"
    return 1
}

# t_has_match FILE ERE: whether a line of FILE matches ERE.
t_has_match() {
    local line
    while IFS= read -r line || [[ -n "$line" ]]; do
        if [[ "$line" =~ $2 ]]; then
            return 0
        fi
    done <"$1"
    return 1
}

# t_expect_line WHAT FILE LINE: FILE holds LINE as a whole line.
t_expect_line() {
    if ! t_has_line "$2" "$3"; then
        t_reasons+=("$1: no line [$3] in ${2##*/} [$(t_text "$(<"$2")")]")
    fi
}

# t_expect_match WHAT FILE ERE: a line of FILE matches ERE.
t_expect_match() {
    if ! t_has_match "$2" "$3"; then
        t_reasons+=("$1: no line matching [$3] in ${2##*/} [$(t_text "$(<"$2")")]")
    fi
}

# t_expect_no_match WHAT FILE ERE: no line of FILE matches ERE.
t_expect_no_match() {
    if t_has_match "$2" "$3"; then
        t_reasons+=("$1: a line of ${2##*/} matches [$3]: [$(t_text "$(<"$2")")]")
    fi
}

# t_conclude CASE: one PASS or FAIL line for CASE from the reasons recorded since the last call.
t_conclude() {
    local joined
    if [[ ${#t_reasons[@]} -eq 0 ]]; then
        cases_passed=$((cases_passed + 1))
        echo "PASS $1"
    else
        printf -v joined '%s; ' "${t_reasons[@]}"
        cases_failed=$((cases_failed + 1))
        echo "FAIL $1: ${joined%; }"
    fi
    t_reasons=()
}

# t_count FILE: the number of lines in FILE.
t_count() {
    local -a lines=()
    mapfile -t lines <"$1"
    echo "${#lines[@]}"
}

# t_lines FILE: the lines of FILE separated by spaces.
t_lines() {
    local -a lines=()
    mapfile -t lines <"$1"
    echo "${lines[*]}"
}

# ---------------------------------------------------------------------------------------------
# Case state and stubs

T_CASE_NO=0

# t_new_case: a fresh run directory and stub directory, and the globals main and setup would
# have set, for the next case or matrix row.
t_new_case() {
    T_CASE_NO=$((T_CASE_NO + 1))
    T_CASE_DIR="$T_TMP/case-$T_CASE_NO"
    RUN_DIR="$T_CASE_DIR/run"
    STUB_DIR="$T_CASE_DIR/stub"
    if [[ ! -d "$RUN_DIR" || ! -d "$STUB_DIR" ]]; then
        mkdir -p "$RUN_DIR" "$STUB_DIR"
    fi
    : >"$RUN_DIR/owned"
    : >"$RUN_DIR/deleted"
    : >"$RUN_DIR/new-owned"
    : >"$RUN_DIR/verdicts"
    : >"$STUB_DIR/loadgen.log"
    : >"$STUB_DIR/alerts.rows"
    : >"$STUB_DIR/http.responses"
    : >"$STUB_DIR/http.calls"
    : >"$STUB_DIR/docker.calls"
    : >"$STUB_DIR/timeout.calls"
    : >"$STUB_DIR/queries"
    : >"$STUB_DIR/sleeps"
    : >"$STUB_DIR/proxy.log"
    : >"$STUB_DIR/other-proxy.log"
    # The log of the stack that serves the base URL, where the stub curl adds the access line of
    # each target-check probe: the named project's own reverse-proxy log, or another stack's.
    STUB_SERVED_LOG="$STUB_DIR/proxy.log"
    PROJECT="et-test"
    COMPOSE_FILES=("compose.dev.yaml")
    COMPOSE_ARGS=(-f compose.dev.yaml)
    BASE_URL="http://stub.invalid"
    FLAG_URL="$BASE_URL/feature-flag-service/v1/flags/$FLAG_ID"
    ALERTS_URL="$BASE_URL/broker-service/v1/alerts"
    DIALECT="postgres"
    WEIGHT="1"
    MINUTES="35"
    OUT_FILE="$RUN_DIR/loadgen-families.md"
    passed=0
    failed=0
    FLAG_INITIAL=""
    FLAG_TOUCHED=0
    LOADGEN_WAS_RUNNING=0
    LOADGEN_TOUCHED=0
    LOADGEN_AT_START=""
    LOADGEN_IMAGE_AT_START=""
    LOADGEN_HASH_AT_START=""
    LOADGEN_CONFIG_AT_START=""
    LOADGEN_STARTED_AT=""
    LOADGEN_PAUSED=0
    RESTORE_ERROR=""
    LOADGEN_IMAGE="et-test-loadgen"
    LOADGEN_IMAGE_ID="$T_IMAGE_ID"
    LOADGEN_ID_AT_START=""
    LOADGEN_TWIN=""
    TWIN_ERROR=""
    TWIN_REMOVED=""
    TWIN_DETAIL=""
    LOADGEN_CID_AT_START=""
    AT_START_DRAINING=0
    RECOVER_ERROR=""
    WINDOW_OPEN=0
    WINDOW_UNREAD=0
    WINDOW_LABEL="B"
    WINDOW_SINCE="2026-01-01T00:00:00Z"
    WINDOW_START="2026-01-01T00:00:30Z"
    WINDOW_START_EPOCH=1767225630
    TABLE_WRITTEN=0
    STARTED_AT="2026-01-01T00:00:00Z"
    PROBE_DEADLINE=""
    LOG_PROBE_DETAIL=""
    POLL_DETAIL=""
    DB_COUNT=""
    DB_ERROR=""
    CLEANUP_LEFT=""
    CLOSE_ERROR=""
    STUB_DB_FAIL_AT=0
    STUB_DB_OUTPUT=""
    STUB_LOGS_STATUS=0
    STUB_STOP_STATUS=0
    STUB_PS_STATUS=0
    STUB_PORT_STATUS=0
    STUB_UP_STATUS=0
    STUB_LOADGEN_WEIGHT=""
    STUB_UP_IMAGE_ID="$T_IMAGE_ID"
    STUB_VERSION_STATUS=0
    STUB_CONFIG_STATUS=0
    STUB_CONFIG_JSON_STATUS=0
    STUB_IMAGE_STATUS=0
    STUB_ENV_STATUS=0
    STUB_ENV_SERVICE=""
    STUB_CONTAINER_IMAGE_STATUS=0
    STUB_EXEC_STATUS=0
    STARTED_DETAIL=""
    FAKE_NOW=1767225600
    # The run lock under this case's directory, never the shared /tmp the script's LOCK_ROOT names.
    LOCK_ROOT="$T_CASE_DIR"
    LOCK_DIR=""
    LOCK_HELD=0
    LOCK_ERROR=""
    T_SYSTEM=""
    T_SID_FAILS=0
    T_REAL_ACL=0
    T_DACLS=()
}

# t_run_sub COMMAND [ARGS...]: runs COMMAND in a subshell with errexit on, as the script runs its
# steps, with stdout in T_CASE_DIR/out and stderr in T_CASE_DIR/err, and sets T_STATUS. A step
# that calls exit ends only the subshell.
t_run_sub() {
    set +e
    (
        set -e
        "$@"
    ) >"$T_CASE_DIR/out" 2>"$T_CASE_DIR/err"
    T_STATUS=$?
    set -e
}

# t_print_file FILE: the lines of FILE; nothing for an empty or missing FILE.
t_print_file() {
    local -a lines=()
    if [[ -f "$1" ]]; then
        mapfile -t lines <"$1"
    fi
    if [[ ${#lines[@]} -gt 0 ]]; then
        printf '%s\n' "${lines[@]}"
    fi
}

# The config hash the stub's Compose gives loadgen and labels every container with, invented. Every
# stub container runs T_IMAGE_ID, which its image reference names wherever STUB_DIR/images maps
# that reference to it, as t_ready_stack does, so every loadgen container is restorable
# (loadgen-check-test.sh covers the refusals).
T_STUB_HASH="fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210"

# docker: records each call in STUB_DIR/docker.calls, its MSYS_NO_PATHCONV value and then one
# argument per line, ended by "--". docker inspect --format '{{json .Config.Env}}' cid-SERVICE
# exits STUB_ENV_STATUS when it is not 0, for every SERVICE or, when STUB_ENV_SERVICE is set, for
# that one only, and otherwise prints the entries of STUB_DIR/env.SERVICE as the JSON array
# container_env and container_env_entry read; docker inspect --format '{{.Image}}' cid-SERVICE
# exits STUB_CONTAINER_IMAGE_STATUS when it is not 0, and otherwise prints the image id in
# STUB_DIR/image.SERVICE, failing without that file; --format '{{json .}}' prints the container as
# loadgen_identity reads it: T_IMAGE_ID, created from et-test-SERVICE, labelled with T_STUB_HASH;
# any other format fails. docker image inspect --format '{{.Id}}' NAME exits STUB_IMAGE_STATUS when
# it is not 0, and otherwise prints the id STUB_DIR/images, lines "NAME ID", gives NAME, failing as
# Docker does for an image it does not hold. The compose subcommand after the -p and -f options
# plays as follows: config --hash SERVICE prints SERVICE and T_STUB_HASH, config --no-interpolate
# the declaration of loadgen's weight, config --format json exits STUB_CONFIG_JSON_STATUS when it
# is not 0 and otherwise prints STUB_DIR/config.json, and any other config exits
# STUB_CONFIG_STATUS when it is not 0 and otherwise prints STUB_DIR/services; ps ... --services
# exits STUB_PS_STATUS when it is not 0 and otherwise prints STUB_DIR/running, and ps ... SERVICE
# prints cid-SERVICE when STUB_DIR/env.SERVICE exists; port SERVICE PORT prints
# STUB_DIR/port.SERVICE, the published HOST:PORT, or, when STUB_PORT_STATUS is not 0, prints
# Compose's error and exits with it; logs of reverse-proxy prints STUB_DIR/proxy.log, the
# project's reverse-proxy log, and any other logs prints STUB_DIR/loadgen.log and exits
# STUB_LOGS_STATUS; up records the PORTFOLIO_INSIGHTS_ALERT_WEIGHT it gets in STUB_DIR/up.env and
# exits STUB_UP_STATUS, giving loadgen that weight, or STUB_LOADGEN_WEIGHT when set, and the image
# STUB_UP_IMAGE_ID, none when it is empty, on success; stop, and the kill that ends a paused
# loadgen, exit STUB_STOP_STATUS; pause and unpause succeed; version exits STUB_VERSION_STATUS;
# exec exits STUB_EXEC_STATUS when it is not 0, as a call the time limit cut off, and otherwise
# runs the db client stub on its last argument; anything else succeeds without output. The twin
# the restorability check creates, up ... --scale loadgen=2, records its weight in
# STUB_DIR/twin.env and becomes container cid-loadgen-twin, answered as loadgen's own container is
# and listed after it by ps ... loadgen, until docker rm --force --volumes cid-loadgen-twin
# removes it.
docker() {
    local -a args=("$@")
    local i=1 last="${*: -1}" name id service
    {
        printf 'MSYS_NO_PATHCONV=%s\n' "${MSYS_NO_PATHCONV:-}"
        printf '%s\n' "$@"
        printf -- '--\n'
    } >>"$STUB_DIR/docker.calls"
    if [[ "${args[0]:-}" == "rm" ]]; then
        if [[ "$last" == "cid-loadgen-twin" ]]; then
            rm -f "$STUB_DIR/twin.loadgen"
        fi
        return 0
    fi
    if [[ "${args[0]:-}" == "inspect" ]]; then
        service="${last#cid-}"
        service="${service%-twin}"
        case "${args[2]:-}" in
            "{{json .Config.Env}}")
                if [[ $STUB_ENV_STATUS -ne 0 && (-z "$STUB_ENV_SERVICE" || "$last" == "cid-$STUB_ENV_SERVICE") ]]; then
                    return "$STUB_ENV_STATUS"
                fi
                t_print_file "$STUB_DIR/env.$service" | jq -c -R -s 'split("\n") | map(select(length > 0))'
                ;;
            "{{.Image}}")
                if [[ $STUB_CONTAINER_IMAGE_STATUS -ne 0 ]]; then
                    return "$STUB_CONTAINER_IMAGE_STATUS"
                fi
                if [[ ! -f "$STUB_DIR/image.${last#cid-}" ]]; then
                    echo "Error: No such object: $last" >&2
                    return 1
                fi
                t_print_file "$STUB_DIR/image.${last#cid-}"
                ;;
            "{{json .}}")
                jq -c -n --arg image "$T_IMAGE_ID" --arg ref "et-test-$service" --arg hash "$T_STUB_HASH" \
                    '{Image: $image, Config: {Image: $ref, Labels: {"com.docker.compose.config-hash": $hash}},
                        State: {StartedAt: "2026-01-01T00:00:00.5Z"}}'
                ;;
            *)
                echo "stub docker: unexpected inspect format [${args[2]:-}]" >&2
                return 1
                ;;
        esac
        return 0
    fi
    if [[ "${args[0]:-}" == "image" ]]; then
        if [[ "${args[1]:-} ${args[2]:-} ${args[3]:-}" != "inspect --format {{.Id}}" ]]; then
            echo "stub docker: unexpected image call [$*]" >&2
            return 1
        fi
        if [[ $STUB_IMAGE_STATUS -ne 0 ]]; then
            return "$STUB_IMAGE_STATUS"
        fi
        while read -r name id; do
            if [[ "$name" == "$last" ]]; then
                echo "$id"
                return 0
            fi
        done < <(t_print_file "$STUB_DIR/images")
        echo "Error response from daemon: No such image: $last" >&2
        return 1
    fi
    while [[ $i -lt ${#args[@]} && ("${args[i]}" == "-p" || "${args[i]}" == "-f") ]]; do
        i=$((i + 2))
    done
    case "${args[i]:-}" in
        config)
            # shellcheck disable=SC2016 # Compose's declaration text, never expanded.
            case "${args[i + 1]:-}" in
                --hash) echo "$last $T_STUB_HASH" ;;
                --no-interpolate) echo '{"services":{"loadgen":{"environment":{"PORTFOLIO_INSIGHTS_ALERT_WEIGHT":"${PORTFOLIO_INSIGHTS_ALERT_WEIGHT:-0}"}}}}' ;;
                --format)
                    if [[ $STUB_CONFIG_JSON_STATUS -ne 0 ]]; then
                        return "$STUB_CONFIG_JSON_STATUS"
                    fi
                    t_print_file "$STUB_DIR/config.json"
                    ;;
                *)
                    if [[ $STUB_CONFIG_STATUS -ne 0 ]]; then
                        return "$STUB_CONFIG_STATUS"
                    fi
                    t_print_file "$STUB_DIR/services"
                    ;;
            esac
            ;;
        ps)
            if [[ "$last" == "--services" ]]; then
                if [[ $STUB_PS_STATUS -ne 0 ]]; then
                    return "$STUB_PS_STATUS"
                fi
                t_print_file "$STUB_DIR/running"
                return "$STUB_PS_STATUS"
            elif [[ -f "$STUB_DIR/env.$last" ]]; then
                echo "cid-$last"
                if [[ "$last" == loadgen && -f "$STUB_DIR/twin.loadgen" ]]; then
                    echo "cid-loadgen-twin"
                fi
            fi
            ;;
        port)
            if [[ $STUB_PORT_STATUS -ne 0 ]]; then
                echo "service \"${args[i + 1]:-}\" is not running" >&2
                return "$STUB_PORT_STATUS"
            fi
            t_print_file "$STUB_DIR/port.${args[i + 1]:-}"
            ;;
        logs)
            if [[ "$last" == reverse-proxy ]]; then
                t_print_file "$STUB_DIR/proxy.log"
                return 0
            fi
            t_print_file "$STUB_DIR/loadgen.log"
            return "$STUB_LOGS_STATUS"
            ;;
        up)
            if [[ " ${args[*]} " == *" --scale loadgen=2 "* ]]; then
                printf 'PORTFOLIO_INSIGHTS_ALERT_WEIGHT=%s\n' "${PORTFOLIO_INSIGHTS_ALERT_WEIGHT-unset}" >>"$STUB_DIR/twin.env"
                : >"$STUB_DIR/twin.loadgen"
                return 0
            fi
            printf 'PORTFOLIO_INSIGHTS_ALERT_WEIGHT=%s\n' "${PORTFOLIO_INSIGHTS_ALERT_WEIGHT-unset}" >>"$STUB_DIR/up.env"
            if [[ $STUB_UP_STATUS -ne 0 ]]; then
                return "$STUB_UP_STATUS"
            fi
            printf 'PATH=/usr/local/bin\nPORTFOLIO_INSIGHTS_ALERT_WEIGHT=%s\n' \
                "${STUB_LOADGEN_WEIGHT:-${PORTFOLIO_INSIGHTS_ALERT_WEIGHT:-0}}" >"$STUB_DIR/env.loadgen"
            if [[ -n "$STUB_UP_IMAGE_ID" ]]; then
                echo "$STUB_UP_IMAGE_ID" >"$STUB_DIR/image.loadgen"
            else
                rm -f "$STUB_DIR/image.loadgen"
            fi
            ;;
        stop | kill) return "$STUB_STOP_STATUS" ;;
        pause | unpause) return 0 ;;
        version) return "$STUB_VERSION_STATUS" ;;
        exec)
            if [[ $STUB_EXEC_STATUS -ne 0 ]]; then
                return "$STUB_EXEC_STATUS"
            fi
            t_db_client "$last"
            ;;
        *) return 0 ;;
    esac
}

# timeout: stands in for timeout(1), which hard_timeout runs for every bounded Docker call and
# which would start the docker binary instead of the stub. It records each call, its arguments
# joined by spaces, in STUB_DIR/timeout.calls, so a case can see that a Docker call was bounded
# and by what. It takes the two forms hard_timeout uses, -k GRACE LIMIT and -s KILL LIMIT, and
# runs the command at once without a time limit, so the stub docker answers it with the
# MSYS_NO_PATHCONV value hard_timeout set. Any other form fails with 125, timeout(1)'s status for
# its own failure. harness-test.sh runs hard_timeout under the real timeout(1).
timeout() {
    local call="$*"
    printf '%s\n' "$call" >>"$STUB_DIR/timeout.calls"
    if [[ "${1:-}" == "-k" && "${2:-}" =~ ^[0-9]+$ ]] || [[ "${1:-}" == "-s" && "${2:-}" == "KILL" ]]; then
        shift 2
    fi
    if [[ $# -lt 2 || ! "$1" =~ ^[0-9]+$ ]]; then
        echo "stub timeout: unexpected arguments [$call]" >&2
        return 125
    fi
    shift
    "$@"
}

# t_db_client SQL: the db container's client. Appends SQL to STUB_DIR/queries and prints, with a
# carriage return and a blank line, how many of the quoted ids in SQL the fake Alerts table
# STUB_DIR/alerts.rows holds. Query number STUB_DB_FAIL_AT fails with a client error, which is a
# non-empty STUB_DB_OUTPUT printed on stdout, as sqlcmd prints SQL errors, or else a line on
# stderr; on any other query a non-empty STUB_DB_OUTPUT is printed instead of the count.
# It stands in for the database. The same count query runs against real SQL Server and
# PostgreSQL databases in scripts/portfolio-insights/harness-sql-test.sh; these cases, which need
# no stack, cover the script's own handling of it: the query text per dialect, chunking, refusal
# before any query and the propagation of the client's exit status and error text.
t_db_client() {
    local rest="$1" row count=0
    local -a queries=()
    local -A table=()
    printf '%s\n' "$1" >>"$STUB_DIR/queries"
    mapfile -t queries <"$STUB_DIR/queries"
    if [[ ${#queries[@]} -eq $STUB_DB_FAIL_AT ]]; then
        if [[ -n "$STUB_DB_OUTPUT" ]]; then
            printf '%s\r\n' "$STUB_DB_OUTPUT"
        else
            echo "stub client: query ${#queries[@]} failed" >&2
        fi
        return 1
    fi
    if [[ -n "$STUB_DB_OUTPUT" ]]; then
        printf '\r\n%s\r\n\r\n' "$STUB_DB_OUTPUT"
        return 0
    fi
    while IFS= read -r row; do
        if [[ -n "$row" ]]; then
            table["$row"]=1
        fi
    done <"$STUB_DIR/alerts.rows"
    while [[ "$rest" =~ \'([0-9a-f-]{36})\' ]]; do
        if [[ -n "${table[${BASH_REMATCH[1]}]:-}" ]]; then
            count=$((count + 1))
        fi
        rest="${rest#*"${BASH_REMATCH[0]}"}"
    done
    printf '%s\r\n\r\n' "$count"
}

# curl: answers http()'s request from STUB_DIR/http.responses, lines METHOD<TAB>URL<TAB>STATUS
# <TAB>BODY whose first match on METHOD and URL answers; BODY @request echoes the request body.
# BODY @flag plays feature-flag-service: it answers T_FLAG_ON or T_FLAG_OFF for the state in
# STUB_DIR/flag.enabled, false while that file is absent, which a PUT first sets to the enabled
# value of its request body. Status 000, or no matching line, is a transport error. A request
# STUB_DIR/http.transient lists as METHOD URL is a transport error first, once per such line
# (t_respond_transient). Each request is recorded in STUB_DIR/http.calls as METHOD URL [BODY],
# and its --max-time in STUB_DIR/http.max-times; the latest request's arguments are in
# STUB_DIR/http.argv, one per line. A target-check probe, a readyz URL with a pi-target query,
# gets the answer of its URL without the query and adds its access line, with that status, to
# STUB_SERVED_LOG, as nginx logs it.
curl() {
    local method="GET" out="" url="" body="" status="" reply="" r_method r_url r_status r_body lookup
    local state=false flag_re='"enabled": (true|false)'
    printf '%s\n' "$@" >"$STUB_DIR/http.argv"
    while [[ $# -gt 0 ]]; do
        case "$1" in
            -X)
                method="$2"
                shift 2
                ;;
            -o)
                out="$2"
                shift 2
                ;;
            -D | -w | -H | --proto | --max-redirs | --noproxy)
                shift 2
                ;;
            --max-time)
                printf '%s\n' "$2" >>"$STUB_DIR/http.max-times"
                shift 2
                ;;
            --data-binary)
                IFS= read -r -d '' body || true
                shift 2
                ;;
            -*)
                shift
                ;;
            *)
                url="$1"
                shift
                ;;
        esac
    done
    printf '%s %s%s\n' "$method" "$url" "${body:+ $body}" >>"$STUB_DIR/http.calls"
    if [[ -s "$STUB_DIR/http.transient" ]] && t_take_transient "$method $url"; then
        echo "$T_CURL_REFUSED" >&2
        return 7
    fi
    lookup="$url"
    if [[ "$url" == *"?pi-target="* ]]; then
        lookup="${url%%\?*}"
    fi
    while IFS=$'\t' read -r r_method r_url r_status r_body; do
        if [[ "$r_method" == "$method" && "$r_url" == "$lookup" ]]; then
            status="$r_status"
            reply="$r_body"
            break
        fi
    done <"$STUB_DIR/http.responses"
    if [[ -z "$status" || "$status" == "000" ]]; then
        echo "$T_CURL_REFUSED" >&2
        return 7
    fi
    if [[ "$reply" == "@request" ]]; then
        reply="$body"
    fi
    if [[ "$lookup" != "$url" ]]; then
        printf '172.23.0.1 - [01/Jan/2026:00:00:00 +0000] "GET %s HTTP/1.1" %s 2 "-" "curl/8.21.0"\n' \
            "${url#"$BASE_URL"}" "$status" >>"$STUB_SERVED_LOG"
    fi
    if [[ "$reply" == "@flag" ]]; then
        if [[ "$method" == "PUT" && "$body" =~ $flag_re ]]; then
            printf '%s\n' "${BASH_REMATCH[1]}" >"$STUB_DIR/flag.enabled"
        fi
        if [[ -f "$STUB_DIR/flag.enabled" ]]; then
            read -r state <"$STUB_DIR/flag.enabled"
        fi
        reply="$T_FLAG_OFF"
        if [[ "$state" == "true" ]]; then
            reply="$T_FLAG_ON"
        fi
    fi
    printf '%s' "$reply" >"$out"
    printf '%s' "$status"
}

# date: the fake clock FAKE_NOW for date -u +%s, the system date for anything else.
date() {
    if [[ $# -eq 2 && "$1" == "-u" && "$2" == "+%s" ]]; then
        echo "$FAKE_NOW"
    else
        command date "$@"
    fi
}

# sleep: advances the fake clock, and the shell's SECONDS that the target check reads, by its
# argument instead of waiting, and records the step.
sleep() {
    printf '%s\n' "$1" >>"$STUB_DIR/sleeps"
    FAKE_NOW=$((FAKE_NOW + $1))
    SECONDS=$((SECONDS + $1))
}

# od: the 16 random bytes of the target check, fixed so that its probe URLs are known; any other
# use of od runs the real one.
T_NONCE="0f1e2d3c4b5a69788796a5b4c3d2e1f0"
# The target check's two probes, as the stub curl records them, on t_new_case's base URL.
T_PROBES="GET http://stub.invalid/broker-service/readyz?pi-target=$T_NONCE GET http://stub.invalid/feature-flag-service/readyz?pi-target=$T_NONCE"
od() {
    if [[ "$*" == "-An -N16 -tx1 /dev/urandom" ]]; then
        echo " 0f 1e 2d 3c 4b 5a 69 78 87 96 a5 b4 c3 d2 e1 f0"
        return 0
    fi
    command od "$@"
}

# The checks of a resumed run directory read no real Windows ACL. on_windows answers windows
# when T_SYSTEM is "windows", POSIX when it is "posix", and as the host is otherwise, as the
# script's own answered once at the start. windows_user_sid prints T_SID, or fails when
# T_SID_FAILS is 1. path_dacl prints the SDDL T_DACLS maps the path to, a link's own under
# "link:PATH", by default T_PRIVATE_SDDL, which only this user, SYSTEM and Administrators may
# change, and fails for "fail". With T_REAL_ACL at 1 both are the script's own, which read the
# real ACL with whoami.exe and icacls.exe. Off Windows, cygpath -m, which the ancestor walk runs on
# Windows, prints an absolute path after C:, as for a path on that drive.
eval "t_real_$(declare -f windows_user_sid)"
eval "t_real_$(declare -f path_dacl)"
T_HOST_WINDOWS=0
if on_windows; then
    T_HOST_WINDOWS=1
fi
T_SYSTEM=""
T_SID="S-1-5-21-1000000001-1000000002-1000000003-1001"
T_SID_FAILS=0
T_REAL_ACL=0
T_PRIVATE_SDDL="D:(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FA;;;$T_SID)"
# As icacls shows a file, and a directory, under a folder that grants Users modify access.
T_SHARED_SDDL="D:AI(A;ID;0x1301bf;;;BU)(A;ID;FA;;;BA)(A;ID;FA;;;SY)(A;ID;FA;;;$T_SID)"
T_SHARED_DIR_SDDL="D:AI(A;OICIID;0x1301bf;;;BU)(A;OICIID;FA;;;BA)(A;OICIID;FA;;;SY)(A;OICIIOID;GA;;;CO)"
declare -A T_DACLS=()
on_windows() {
    case "$T_SYSTEM" in
        windows) return 0 ;;
        posix) return 1 ;;
    esac
    [[ $T_HOST_WINDOWS -eq 1 ]]
}
windows_user_sid() {
    if [[ $T_REAL_ACL -eq 1 ]]; then
        t_real_windows_user_sid
        return
    fi
    if [[ $T_SID_FAILS -eq 1 ]]; then
        return 1
    fi
    printf '%s\n' "$T_SID"
}
path_dacl() {
    local key="$1" sddl
    if [[ $T_REAL_ACL -eq 1 ]]; then
        t_real_path_dacl "$@"
        return
    fi
    if [[ "${2:-}" == "link" ]]; then
        key="link:$1"
    fi
    sddl="${T_DACLS[$key]:-$T_PRIVATE_SDDL}"
    if [[ "$sddl" == "fail" ]]; then
        return 1
    fi
    printf '%s\n' "$sddl"
}
if [[ $T_HOST_WINDOWS -eq 0 ]]; then
    # shellcheck disable=SC2329 # Invoked by trusted_ancestors.
    cygpath() {
        if [[ $# -eq 3 && "$1" == "-m" && "$2" == "--" && "$3" == /* ]]; then
            printf 'C:%s\n' "$3"
            return 0
        fi
        return 1
    }
fi

# t_win_path PATH: PATH as the Windows ancestor walk names it (cygpath -m).
t_win_path() {
    cygpath -m -- "$1"
}

# t_respond METHOD URL STATUS [BODY]: the stub curl's answer to METHOD URL.
t_respond() {
    printf '%s\t%s\t%s\t%s\n' "$1" "$2" "$3" "${4:-}" >>"$STUB_DIR/http.responses"
}

# t_respond_transient METHOD URL COUNT: the next COUNT requests METHOD URL end in a transport
# error before the stub curl answers them from STUB_DIR/http.responses.
t_respond_transient() {
    local i
    for ((i = 0; i < $3; i++)); do
        printf '%s %s\n' "$1" "$2" >>"$STUB_DIR/http.transient"
    done
}

# t_take_transient KEY: removes the first line KEY from STUB_DIR/http.transient; fails when no
# line is KEY. The stub curl runs in http()'s command substitution, so the count lives in a file.
t_take_transient() {
    local i
    local -a lines=()
    mapfile -t lines <"$STUB_DIR/http.transient"
    for i in "${!lines[@]}"; do
        if [[ "${lines[i]}" == "$1" ]]; then
            unset 'lines[i]'
            if [[ ${#lines[@]} -gt 0 ]]; then
                printf '%s\n' "${lines[@]}" >"$STUB_DIR/http.transient"
            else
                : >"$STUB_DIR/http.transient"
            fi
            return 0
        fi
    done
    return 1
}

# t_query_sizes: the number of quoted ids in each recorded query, separated by spaces.
t_query_sizes() {
    local query quotes
    local -a sizes=()
    while IFS= read -r query; do
        quotes="${query//[^\']/}"
        sizes+=("$((${#quotes} / 2))")
    done <"$STUB_DIR/queries"
    echo "${sizes[*]}"
}

# t_ids FIRST LAST: canonical lower-case alert ids numbered FIRST to LAST, one per line.
t_ids() {
    local i
    for ((i = $1; i <= $2; i++)); do
        printf '%08x-0000-4000-8000-%012x\n' "$i" "$i"
    done
}

# t_visit_line vN MESSAGE [VISIT_NAME]: a loadgen-core line of visit number N, by default of
# portfolio_insights_alert. Its worker tag and canonical visit id are the tags loadgen_logs keeps.
t_visit_line() {
    printf '[2026-01-01 00:01:00+00:00][worker:1][visit:%s][id:5e1f2a3b-0000-4000-9000-%012d][INFO]: %s\n' \
        "${3:-portfolio_insights_alert}" "${1#v}" "$2"
}

# t_resolved_visit vN ID: the lines of visit number N that created alert ID and deleted it via
# the UI.
t_resolved_visit() {
    t_visit_line "$1" "Opening portfolio insights page"
    t_visit_line "$1" "Created alert [$2] threshold [1000000.12345671]"
    t_visit_line "$1" "Deleted alert [$2] via ui"
}

# t_stats_line JSON: a cumulative loadgen-core stats line whose detailed breakdown is JSON.
t_stats_line() {
    printf '[2026-01-01 00:35:00+00:00][stats:runner][INFO]: The loadgen has been running since [Thu, 01 Jan 2026 00:00:00 GMT] and generated [7] visits with fail rate [0.14] and a rate of [0.20/m], detailed breakdown [%s]\n' "$1"
}

# t_timeframe_line SPAN JSON: a loadgen-core stats line of the last SPAN, with breakdown JSON.
t_timeframe_line() {
    printf '[2026-01-01 00:35:00+00:00][stats:runner][INFO]: In the last [%s] loadgen has generated [9] visits with fail rate [0.00] and a rate of [1.80/m], detailed breakdown [%s]\n' "$1" "$2"
}

# t_settings ARGS...: parse_options ARGS, then the settings it leaves, one NAME=VALUE per line.
t_settings() {
    parse_options "$@"
    printf 'BASE_URL=%s\nPROJECT=%s\nWEIGHT=%s\nMINUTES=%s\nOUT_FILE=%s\nCOMPOSE_ARGS=%s\n' \
        "$BASE_URL" "$PROJECT" "$WEIGHT" "$MINUTES" "$OUT_FILE" "${COMPOSE_ARGS[*]}"
}

# t_settings_in DIR ARGS...: t_settings ARGS from the directory DIR.
t_settings_in() {
    cd "$1"
    shift
    t_settings "$@"
}

# t_expect_usage_error ROW MESSAGE ARGS...: parse_options ARGS exits 2 with stderr starting with
# MESSAGE.
t_expect_usage_error() {
    local row="$1" message="$2" first=""
    shift 2
    t_run_sub parse_options "$@"
    IFS= read -r first <"$T_CASE_DIR/err" || true
    if [[ $T_STATUS -ne 2 || "$first" != "$message"* ]]; then
        t_reasons+=("$row: exit $T_STATUS with [$(t_text "$first")], expected 2 with [$message...]")
    fi
}

# t_succeed_on N: a poll attempt that fails, leaving POLL_DETAIL, until its Nth call.
t_attempts=0
t_succeed_on() {
    t_attempts=$((t_attempts + 1))
    POLL_DETAIL="attempt $t_attempts"
    [[ $t_attempts -ge $1 ]]
}

# t_attempt_lasting SECONDS STATUS: a poll attempt that takes SECONDS of the fake clock, leaves
# POLL_DETAIL and returns STATUS.
t_attempt_lasting() {
    t_attempts=$((t_attempts + 1))
    FAKE_NOW=$((FAKE_NOW + $1))
    POLL_DETAIL="attempt $t_attempts"
    return "$2"
}

# t_succeed_lasting N SECONDS: t_succeed_on N, whose succeeding Nth attempt takes SECONDS of the
# fake clock.
t_succeed_lasting() {
    t_succeed_on "$1" || return 1
    FAKE_NOW=$((FAKE_NOW + $2))
}

# t_poll_outcome TIMEOUT STEP COMMAND [ARGS...]: poll "readiness" TIMEOUT STEP COMMAND ARGS in a
# fresh case. Sets T_OUTCOME to STATUS|ATTEMPTS|SLEEPS|REPORT: the poll's status, the attempts
# COMMAND counted, the sleeps the poll took and the lines it printed.
t_poll_outcome() {
    local status=0
    t_new_case
    t_attempts=0
    poll "readiness" "$@" >"$T_CASE_DIR/poll.out" || status=$?
    T_OUTCOME="$status|$t_attempts|$(t_lines "$STUB_DIR/sleeps")|$(<"$T_CASE_DIR/poll.out")"
}

# t_readiness_outcome: readiness_once with the case's PROBE_DEADLINE. Sets T_OUTCOME to
# STATUS|MAX_TIMES|REQUESTS|DETAIL: its status, the --max-time of each request it sent, those
# requests and the POLL_DETAIL it left.
t_readiness_outcome() {
    local status=0
    : >"$STUB_DIR/http.calls"
    : >"$STUB_DIR/http.max-times"
    readiness_once || status=$?
    T_OUTCOME="$status|$(t_lines "$STUB_DIR/http.max-times")|$(t_lines "$STUB_DIR/http.calls")|$POLL_DETAIL"
}

# t_readiness_ticking: prints the T_OUTCOME of t_readiness_outcome under a clock that each
# date -u +%s moves on by 7 s, as when the broker-service request takes 7 s. Run it in a subshell,
# so that only the subshell keeps that clock.
t_readiness_ticking() {
    echo "$FAKE_NOW" >"$STUB_DIR/clock"
    # shellcheck disable=SC2329 # Invoked by readiness_once.
    date() {
        local now
        now="$(<"$STUB_DIR/clock")"
        echo $((now + 7)) >"$STUB_DIR/clock"
        echo "$now"
    }
    t_readiness_outcome
    echo "$T_OUTCOME"
}

# t_exit_through_cleanup STATUS: ends a subshell with STATUS through the script's EXIT trap, as
# a run of the script ends.
t_exit_through_cleanup() {
    trap cleanup EXIT
    exit "$1"
}

# t_check_tools_without_path: check_tools with a PATH of one missing directory, where only the
# stub functions resolve, without the timeout stub: timeout(1) is a program check_tools requires.
# Run it in a subshell, so that only the subshell loses the stub.
t_check_tools_without_path() {
    local PATH="$T_TMP/no-tools"
    unset -f timeout
    check_tools
}

# The ambient configuration case's two loopback endpoints, where nothing listens: TCP port 9
# (discard) is the request's target, TCP port 1 (tcpmux) the proxy the ambient setting names. A
# connection error names the port curl dialled, so it tells a direct request from a proxied one.
T_CLOSED_URL="http://127.0.0.1:9/"
T_AMBIENT_PROXY="http://127.0.0.1:1"

# t_ambient_curl SOURCE MODE: the real curl in T_CASE_DIR, with HOME and CURL_HOME there and one
# ambient SOURCE that would send its request through T_AMBIENT_PROXY: "curlrc" is a .curlrc that
# names that proxy and an ambient-trace file, "variables" is every proxy variable curl reads,
# beside an empty .curlrc. MODE "http" runs http GET T_CLOSED_URL and prints HTTP_STATUS and
# HTTP_ERROR on two lines; MODE "plain" runs curl -sS on that URL, the control showing the SOURCE
# takes effect, and prints its error. Run it in a subshell, so that only the subshell loses the
# curl stub and changes its directory and environment.
t_ambient_curl() {
    unset -f curl
    unset http_proxy https_proxy HTTPS_PROXY ALL_PROXY all_proxy no_proxy NO_PROXY XDG_CONFIG_HOME
    cd "$T_CASE_DIR"
    export HOME="$PWD" CURL_HOME="$PWD"
    if [[ "$1" == "curlrc" ]]; then
        printf '%s\n' "proxy = \"$T_AMBIENT_PROXY\"" 'trace-ascii = "ambient-trace"' >.curlrc
    else
        : >.curlrc
        export http_proxy="$T_AMBIENT_PROXY" https_proxy="$T_AMBIENT_PROXY" \
            HTTPS_PROXY="$T_AMBIENT_PROXY" ALL_PROXY="$T_AMBIENT_PROXY" all_proxy="$T_AMBIENT_PROXY"
    fi
    if [[ "$2" == "http" ]]; then
        http GET "$T_CLOSED_URL"
        printf '%s\n%s\n' "$HTTP_STATUS" "$HTTP_ERROR"
    else
        curl -sS --max-time "$HTTP_TIMEOUT_SECONDS" -o /dev/null "$T_CLOSED_URL" 2>&1 </dev/null || true
    fi
}

# t_ready_stack: the stub answers of a ready PostgreSQL stack whose services, loadgen included,
# all run, with the flag modifiable and off. Its loadgen service only declares a build, as in
# compose.dev.yaml, and that build's image is held locally under Compose's default name. Answers
# a row adds before calling it take precedence.
t_ready_stack() {
    printf '%s\n' broker-service db db-adapter feature-flag-service frontend loadgen offer-service \
        reverse-proxy >"$STUB_DIR/services"
    cp "$STUB_DIR/services" "$STUB_DIR/running"
    printf '%s\n' '{"name":"et-test","services":{"loadgen":{"build":{"context":"src/loadgen"}}}}' \
        >"$STUB_DIR/config.json"
    printf '%s\n' "et-test-loadgen $T_IMAGE_ID" >"$STUB_DIR/images"
    printf '%s\n' "PATH=/usr/local/bin" "DB_TYPE=postgres" >"$STUB_DIR/env.db-adapter"
    printf '%s\n' "PATH=/usr/local/bin" "PORTFOLIO_INSIGHTS_ALERT_WEIGHT=0" >"$STUB_DIR/env.loadgen"
    t_respond GET "$BASE_URL/broker-service/readyz" 200 'ok'
    t_respond GET "$BASE_URL/feature-flag-service/readyz" 200 'ok'
    t_respond GET "$FLAG_URL" 200 "$T_FLAG_OFF"
}

# t_flag_body FILTER: T_FLAG_OFF after the jq FILTER, compact, with a string result printed raw,
# so a FILTER can also give a body that is no JSON object, or no JSON at all.
t_flag_body() {
    local body
    body="$(jq -r -c "$1" <<<"$T_FLAG_OFF")"
    printf '%s' "${body//$'\r'/}"
}

# t_setup_facts: setup, then the dialect and initial flag value it gathered.
t_setup_facts() {
    setup
    printf 'DIALECT=%s FLAG_INITIAL=%s\n' "$DIALECT" "$FLAG_INITIAL"
}

# t_setup_then_run_a: setup, then the pinned image it resolved, then run A, as main runs them, so
# a case sees whether setup ended the run before run A changed anything.
t_setup_then_run_a() {
    LOADGEN_IMAGE=""
    LOADGEN_IMAGE_ID=""
    setup
    printf 'LOADGEN_IMAGE=%s LOADGEN_IMAGE_ID=%s\n' "$LOADGEN_IMAGE" "$LOADGEN_IMAGE_ID"
    run_a
}

# t_set_flag_touch ARGS...: set_flag ARGS, printing FLAG_TOUCHED on the way out, whether set_flag
# returns or ends the run.
t_set_flag_touch() {
    trap 'echo "FLAG_TOUCHED=$FLAG_TOUCHED"' EXIT
    set_flag "$@"
}

# t_open_window_state ARGS...: open_window ARGS, printing on the way out whether the window is
# open, whether loadgen was touched, and the shell's own PORTFOLIO_INSIGHTS_ALERT_WEIGHT.
t_open_window_state() {
    trap 'echo "WINDOW_OPEN=$WINDOW_OPEN LOADGEN_TOUCHED=$LOADGEN_TOUCHED shell weight ${PORTFOLIO_INSIGHTS_ALERT_WEIGHT-unset}"' EXIT
    open_window "$@"
}

# ---------------------------------------------------------------------------------------------
# Options

check="isCount_candidates_acceptsPositiveIntegersOfAtMostNineDigits"
for value in 1 35 999999999; do
    if ! is_count "$value"; then
        t_reasons+=("[$value] rejected")
    fi
done
for value in 0 01 -1 +1 1.5 "" " 1" 1a 1234567890; do
    if is_count "$value"; then
        t_reasons+=("[$value] accepted")
    fi
done
t_conclude "$check"

check="parseOptions_invalidArguments_exitsTwoWithUsageError"
t_new_case
: >"$T_CASE_DIR/compose.yaml"
t_expect_usage_error "missing --project" "Option --project is required." --weight 2
t_expect_usage_error "unknown option" "Unknown option: --bogus" --project et-test --bogus
t_expect_usage_error "value missing at the end" "Option --project requires a value." --project
t_dash_refused="requires a value; the next argument starts with '-' and is not taken as one."
t_expect_usage_error "value is an option" "Option --minutes $t_dash_refused" --minutes --project et-test
t_expect_usage_error "empty value" "Option --out requires a value." --project et-test --out ""
t_expect_usage_error "dash-prefixed value" "Option --project $t_dash_refused" --project -x-not-shown-7d1e
t_expect_no_match "dash-prefixed value: not echoed" "$T_CASE_DIR/err" "not-shown-7d1e"
for option in --weight --minutes; do
    t_expect_usage_error "$option -x" "Option $option $t_dash_refused" --project et-test "$option" -x
    # A negative number is taken as the value, so the count rule names it.
    for value in -1 -5 0 1.5 1234567890; do
        t_expect_usage_error "$option $value" \
            "Option $option needs a positive integer of at most 9 digits, got: $value" \
            --project et-test "$option" "$value"
    done
done
t_expect_usage_error "missing compose file" "Compose file not found: $T_CASE_DIR/absent.yaml" \
    --project et-test --compose-file "$T_CASE_DIR/absent.yaml"
t_expect_usage_error "--out in a missing directory" \
    "Directory of --out is missing or not writable: $T_CASE_DIR/absent" \
    --project et-test --compose-file "$T_CASE_DIR/compose.yaml" --out "$T_CASE_DIR/absent/table.md"
t_conclude "$check"

check="parseOptions_repeatedComposeFile_layersFilesInOrder"
t_new_case
: >"$T_CASE_DIR/a.yaml"
: >"$T_CASE_DIR/b.yaml"
t_run_sub t_settings --project et-test --compose-file "$T_CASE_DIR/a.yaml" --compose-file "$T_CASE_DIR/b.yaml"
t_expect "exit status" "$T_STATUS" 0
t_expect_line "compose args" "$T_CASE_DIR/out" "COMPOSE_ARGS=-f $T_CASE_DIR/a.yaml -f $T_CASE_DIR/b.yaml"
t_conclude "$check"

check="parseOptions_projectOnly_appliesDefaults"
t_new_case
: >"$T_CASE_DIR/compose.dev.yaml"
t_run_sub t_settings_in "$T_CASE_DIR" --project et-test
t_expect "settings" "$T_STATUS|$(<"$T_CASE_DIR/out")" "0|BASE_URL=http://localhost
PROJECT=et-test
WEIGHT=1
MINUTES=35
OUT_FILE=
COMPOSE_ARGS=-f compose.dev.yaml"
t_conclude "$check"

check="parseOptions_shortOrLongHelp_printsUsageWithExamplesAndExitsZero"
for option in -h --help; do
    t_new_case
    t_run_sub parse_options --project et-test "$option"
    first=""
    IFS= read -r first <"$T_CASE_DIR/out" || true
    t_expect "$option" "$T_STATUS|$first|$(<"$T_CASE_DIR/err")" \
        "0|Usage: scripts/portfolio-insights/loadgen-check.sh --project NAME [--base-url URL]|"
    t_expect_line "$option: both spellings listed" "$T_CASE_DIR/out" \
        "  -h, --help           Show this help and exit"
    t_expect_line "$option: examples heading" "$T_CASE_DIR/out" "Examples:"
    t_expect_line "$option: full run example" "$T_CASE_DIR/out" \
        "    scripts/portfolio-insights/loadgen-check.sh --project pi-dev-mssql"
    t_expect_line "$option: override file example" "$T_CASE_DIR/out" \
        "        --compose-file compose.dev.yaml --compose-file OVERRIDE.yaml --out FILE"
done
t_conclude "$check"

# t_resume_settings ARGS...: parse_options ARGS, then the run directory to resume.
t_resume_settings() {
    parse_options "$@"
    printf 'RESUME_RUN_DIR=%s\n' "$RESUME_RUN_DIR"
}

check="parseOptions_resumeCleanup_takesRunDirAndRefusesNewRunOptions"
t_new_case
: >"$T_CASE_DIR/compose.yaml"
t_run_sub t_resume_settings --project et-test --compose-file "$T_CASE_DIR/compose.yaml" \
    --resume-cleanup "$T_CASE_DIR/run dir"
t_expect "run dir taken" "$T_STATUS|$(<"$T_CASE_DIR/out")" "0|RESUME_RUN_DIR=$T_CASE_DIR/run dir"
t_run_sub t_resume_settings --project et-test --compose-file "$T_CASE_DIR/compose.yaml"
t_expect "a new run by default" "$T_STATUS|$(<"$T_CASE_DIR/out")" "0|RESUME_RUN_DIR="
t_expect_usage_error "value missing" "Option --resume-cleanup requires a value." \
    --project et-test --resume-cleanup
for t_name in --weight --minutes --out; do
    case "$t_name" in
        --weight) t_value=2 ;;
        --minutes) t_value=5 ;;
        --out) t_value="$T_CASE_DIR/table.md" ;;
    esac
    t_expect_usage_error "$t_name" \
        "Option $t_name cannot be combined with --resume-cleanup, which takes only --project, --base-url and --compose-file." \
        --project et-test --compose-file "$T_CASE_DIR/compose.yaml" --resume-cleanup "$RUN_DIR" \
        "$t_name" "$t_value"
done
t_conclude "$check"

check="checkTools_toolsAndComposePlugin_exitsTwoWhenOneIsMissing"
t_new_case
t_run_sub check_tools
t_expect "all present" "$T_STATUS|$(<"$T_CASE_DIR/err")" "0|"
t_run_sub t_check_tools_without_path
t_expect "tools missing" "$T_STATUS|$(<"$T_CASE_DIR/err")" "2|Missing required tools: bash jq timeout"
STUB_VERSION_STATUS=1
t_run_sub check_tools
t_expect "compose plugin missing" "$T_STATUS|$(<"$T_CASE_DIR/err")" \
    "2|The docker compose plugin is required (docker compose version failed)."
t_expect "compose plugin probe bounded" "$(<"$STUB_DIR/timeout.calls")" \
    "-k 5 55 docker compose version
-k 5 55 docker compose version"
t_conclude "$check"

check="checkTools_composeVersionTimesOut_exitsTwoNamingTheTimeout"
# 124 is timeout(1)'s status for a call ended by TERM, 137 for one it had to KILL.
for t_status in 124 137; do
    t_new_case
    STUB_VERSION_STATUS="$t_status"
    t_run_sub check_tools
    t_expect "status $t_status" "$T_STATUS|$(<"$T_CASE_DIR/err")" \
        "2|The docker compose plugin is required: docker compose version timed out after 60 s (Docker did not answer)."
done
t_conclude "$check"

# ---------------------------------------------------------------------------------------------
# Run lock

# t_lock_dir: the lock directory of project et-test under the LOCK_ROOT t_new_case sets.
t_lock_dir() {
    printf '%s' "$T_CASE_DIR/pi-loadgen-check.et-test.lock"
}

# t_lock_presence PATH: present or absent.
t_lock_presence() {
    if [[ -e "$1" ]]; then
        echo present
    else
        echo absent
    fi
}

# t_setup_lock_state: setup, printing LOCK_HELD on the way out, whether setup returns or ends the
# run.
t_setup_lock_state() {
    trap 'echo "LOCK_HELD=$LOCK_HELD"' EXIT
    setup
}

# t_setup_through_cleanup: setup, ending through the script's EXIT trap as a run of the script ends.
t_setup_through_cleanup() {
    trap cleanup EXIT
    setup
}

# t_lock_through_cleanup [EXTRA]: acquire_run_lock, then the end of the run through the script's
# EXIT trap; with EXTRA, a file of that name is left in the lock directory first.
t_lock_through_cleanup() {
    trap cleanup EXIT
    acquire_run_lock
    if [[ -n "${1:-}" ]]; then
        : >"$LOCK_DIR/$1"
    fi
    exit 0
}

# t_lock_through_resume_exit [EXTRA]: acquire_run_lock, then the end of a --resume-cleanup run
# before cleanup takes over, through resume_exit; with EXTRA, a file of that name is left in the
# lock directory first.
t_lock_through_resume_exit() {
    trap resume_exit EXIT
    acquire_run_lock
    if [[ -n "${1:-}" ]]; then
        : >"$LOCK_DIR/$1"
    fi
    exit 0
}

# t_exit_through_resume_exit: the end of a --resume-cleanup run through resume_exit, without its
# run lock, as when the lock is refused.
t_exit_through_resume_exit() {
    trap resume_exit EXIT
    exit 0
}

# t_unrecordable_lock: acquire_run_lock with an mv that fails, ending through the EXIT trap.
t_unrecordable_lock() {
    mv() {
        echo "mv: simulated failure" >&2
        return 1
    }
    trap cleanup EXIT
    acquire_run_lock
}

# t_expect_refused LABEL HOLDER [ENDED_PID]: setup on a ready stack whose lock another run holds
# fails the run lock check naming the holder as HOLDER, saying the holder has ended when its pid
# ENDED_PID is given, reads and requests nothing more, and leaves that run's lock as it was.
t_expect_refused() {
    local dir hint before="none" after="none"
    dir="$(t_lock_dir)"
    if [[ -f "$dir/owner" ]]; then
        before="$(<"$dir/owner")"
    fi
    if [[ -n "${3:-}" ]]; then
        hint="Pid $3 no longer runs on this host, so that run has ended and left the lock stale: remove $dir once no run on the project is active, and start again."
    else
        hint="If no run on the project is active, as after a run killed before its cleanup, remove $dir and start again."
    fi
    t_ready_stack
    t_run_sub t_setup_through_cleanup
    t_expect "$1: exit status" "$T_STATUS" 1
    t_expect_line "$1: verdict" "$T_CASE_DIR/out" \
        "FAIL run lock: project [et-test] is in use by another run, which holds $dir ($2). One invocation per project runs at a time, so this run stops before it reads or changes anything. $hint"
    t_expect_line "$1: summary" "$T_CASE_DIR/out" "SUMMARY 1 passed, 1 failed"
    t_expect_no_match "$1: no later check" "$T_CASE_DIR/out" 'readiness|runtime facts|flag modifiable|released'
    t_expect "$1: no request" "$(<"$STUB_DIR/http.calls")" ""
    t_expect_no_match "$1: no container read" "$STUB_DIR/docker.calls" '^(ps|inspect)$'
    if [[ -f "$dir/owner" ]]; then
        after="$(<"$dir/owner")"
    fi
    t_expect "$1: holder's lock kept" "$(t_lock_presence "$dir")|$after" "present|$before"
}

check="acquireRunLock_lockFree_holdsLockRecordingThisRunBeforeReadiness"
t_new_case
t_ready_stack
t_run_sub t_setup_lock_state
first=""
IFS= read -r first <"$T_CASE_DIR/out" || true
t_expect "exit status and first check" "$T_STATUS|$first" "0|PASS run lock: $(t_lock_dir)"
t_expect_line "readiness follows" "$T_CASE_DIR/out" "PASS readiness"
t_expect_line "lock held" "$T_CASE_DIR/out" "LOCK_HELD=1"
t_expect "owner file" "$(<"$(t_lock_dir)/owner")" "pid=$$
host=$HOSTNAME
started=$STARTED_AT
run_dir=$RUN_DIR"
t_expect "no partial owner file" "$(t_lock_presence "$(t_lock_dir)/owner.new")" absent
t_conclude "$check"

check="acquireRunLock_lockHeld_failsNamingHolderAndLeavesItsLock"
# A pid that has just ended: a subshell, waited for.
(exit 0) &
t_ended_pid=$!
wait "$t_ended_pid" || true
# The first run is this test's shell: alive, on this host.
t_new_case
t_run_sub acquire_run_lock
t_expect "first run: exit status" "$T_STATUS" 0
t_expect_refused "holder running here" "started $STARTED_AT, pid $$, host $HOSTNAME, run dir $RUN_DIR"
t_new_case
mkdir "$(t_lock_dir)"
printf '%s\n' "pid=$t_ended_pid" "host=$HOSTNAME" "started=2026-01-01T00:00:00Z" \
    "run_dir=/tmp/pi-loadgen.AbC123" >"$(t_lock_dir)/owner"
t_expect_refused "holder ended here" \
    "started 2026-01-01T00:00:00Z, pid $t_ended_pid, host $HOSTNAME, run dir /tmp/pi-loadgen.AbC123" \
    "$t_ended_pid"
t_new_case
mkdir "$(t_lock_dir)"
printf '%s\n' "pid=$t_ended_pid" "host=other-host.invalid" "started=2026-01-01T00:00:00Z" \
    "run_dir=/tmp/pi-loadgen.AbC123" >"$(t_lock_dir)/owner"
t_expect_refused "holder on another host" \
    "started 2026-01-01T00:00:00Z, pid $t_ended_pid, host other-host.invalid, run dir /tmp/pi-loadgen.AbC123"
t_new_case
mkdir "$(t_lock_dir)"
printf '%s\n' "pid=1; touch probe-7d1e" $'host=\e[31mprobe-7d1e' "started=probe-7d1e" \
    $'run_dir=/tmp/a\tprobe-7d1e' "probe-7d1e" >"$(t_lock_dir)/owner"
t_expect_refused "owner fields in another form" \
    "started unknown, pid unknown, host unknown, run dir unknown"
t_expect_no_match "owner fields in another form: file text not shown" "$T_CASE_DIR/out" $'probe-7d1e|\e'
t_new_case
mkdir "$(t_lock_dir)"
t_expect_refused "no owner file" "started unknown, pid unknown, host unknown, run dir unknown"
t_conclude "$check"

# The bound of each lock_refusal run under the real timeout(1), far above the fraction of a
# second a run takes, so only an owner read that never ends reaches it. tests.md rules out sleeps
# and arbitrary timeouts as a way to wait for asynchronous work: this bound waits for nothing,
# and only turns a read that hangs into a failing case rather than a suite that never ends.
T_LOCK_BOUND_SECONDS=20

# t_owner_fields: the text of an owner file, as acquire_run_lock writes it, of a run on another
# host.
t_owner_fields() {
    printf '%s\n' "pid=1" "host=other-host.invalid" "started=2026-01-01T00:00:00Z" \
        "run_dir=/tmp/pi-loadgen.AbC123"
}

# t_entry_kind PATH: what PATH is, a symlink not followed: symlink, fifo, file, other or absent.
t_entry_kind() {
    if [[ -L "$1" ]]; then
        echo symlink
    elif [[ -p "$1" ]]; then
        echo fifo
    elif [[ -f "$1" ]]; then
        echo file
    elif [[ -e "$1" ]]; then
        echo other
    else
        echo absent
    fi
}

# t_refusal HOLDER: lock_refusal's text for project et-test over t_lock_dir, naming HOLDER, a run
# not known to have ended.
t_refusal() {
    printf '%s' "project [et-test] is in use by another run, which holds $(t_lock_dir) ($1). One invocation per project runs at a time, so this run stops before it reads or changes anything. If no run on the project is active, as after a run killed before its cleanup, remove $(t_lock_dir) and start again."
}

# t_lock_refusal_within READ_LIMIT [BIN_DIR]: lock_refusal for project et-test over t_lock_dir,
# with LOCK_READ_TIMEOUT_SECONDS at READ_LIMIT and BIN_DIR, when given, first on PATH. It runs in
# a fresh bash that sources the script, so hard_timeout reaches the real timeout(1) rather than
# the stub, and that bash runs under the real timeout(1) too, which kills it
# T_LOCK_BOUND_SECONDS after its start: T_STATUS is then 137, and each FIFO of the lock directory
# gets a writer, which ends a reader still blocked on it. Output goes to T_CASE_DIR/out.
t_lock_refusal_within() {
    local entry
    set +e
    # shellcheck disable=SC2016 # The fresh bash expands its own arguments.
    command timeout -s KILL "$T_LOCK_BOUND_SECONDS" bash -c '
        source "$1" || exit 2
        PROJECT=et-test
        LOCK_DIR="$2"
        LOCK_READ_TIMEOUT_SECONDS="$3"
        if [[ -n "$4" ]]; then
            PATH="$4:$PATH"
        fi
        lock_refusal' _ "$T_SCRIPT" "$(t_lock_dir)" "$1" "${2:-}" \
        >"$T_CASE_DIR/out" 2>"$T_CASE_DIR/err" </dev/null
    T_STATUS=$?
    set -e
    if [[ $T_STATUS -eq 137 ]]; then
        for entry in "$(t_lock_dir)"/*; do
            if [[ -p "$entry" ]]; then
                # shellcheck disable=SC2016 # The writer's bash expands its own argument.
                command timeout -s KILL 2 bash -c ': >"$1"' _ "$entry" || true
            fi
        done
    fi
}

# t_hanging_head DIR: a head in DIR that never answers within T_LOCK_BOUND_SECONDS. This is the
# stimulus, a read that never ends, as harness-test.sh's fake docker hangs: it outlasts the bound,
# so a broken read limit fails the case, and then ends by itself, so it leaves no process behind.
t_hanging_head() {
    mkdir -p "$1"
    printf '#!/usr/bin/env bash\nexec sleep %s\n' "$((T_LOCK_BOUND_SECONDS + 10))" >"$1/head"
    chmod +x "$1/head"
}

check="lockRefusal_ownerEntryKinds_namesHolderOnlyFromARegularFileAndKeepsTheLock"
# The read limit lies beyond the bound, so only the entry-type test can end in time a run whose
# owner is a FIFO. Under Git Bash, ln makes a real symlink only with winsymlinks:sys; other
# systems ignore MSYS.
for t_kind in "regular file" FIFO "symlink to a regular file" "symlink to a FIFO"; do
    t_new_case
    mkdir "$(t_lock_dir)"
    t_owner="$(t_lock_dir)/owner"
    t_holder="started unknown, pid unknown, host unknown, run dir unknown"
    t_made="symlink"
    case "$t_kind" in
        "regular file")
            t_owner_fields >"$t_owner"
            t_holder="started 2026-01-01T00:00:00Z, pid 1, host other-host.invalid, run dir /tmp/pi-loadgen.AbC123"
            t_made="file"
            ;;
        FIFO)
            mkfifo "$t_owner"
            t_made="fifo"
            ;;
        "symlink to a regular file")
            t_owner_fields >"$T_CASE_DIR/owner.target"
            MSYS=winsymlinks:sys ln -s "$T_CASE_DIR/owner.target" "$t_owner"
            ;;
        "symlink to a FIFO")
            mkfifo "$T_CASE_DIR/owner.target"
            MSYS=winsymlinks:sys ln -s "$T_CASE_DIR/owner.target" "$t_owner"
            ;;
    esac
    t_expect "[$t_kind]: entry made" "$(t_entry_kind "$t_owner")" "$t_made"
    t_lock_refusal_within $((T_LOCK_BOUND_SECONDS * 3))
    t_expect "[$t_kind]: status and refusal" "$T_STATUS|$(<"$T_CASE_DIR/out")" "0|$(t_refusal "$t_holder")"
    t_expect "[$t_kind]: lock kept" "$(t_lock_presence "$(t_lock_dir)")|$(t_entry_kind "$t_owner")" \
        "present|$t_made"
done
t_conclude "$check"

check="lockRefusal_ownerReadNeverEnds_namesUnknownHolderAtTheReadLimit"
t_new_case
mkdir "$(t_lock_dir)"
t_owner_fields >"$(t_lock_dir)/owner"
t_hanging_head "$T_CASE_DIR/bin"
t_lock_refusal_within 1 "$T_CASE_DIR/bin"
t_expect "status and refusal" "$T_STATUS|$(<"$T_CASE_DIR/out")" \
    "0|$(t_refusal "started unknown, pid unknown, host unknown, run dir unknown")"
t_expect "lock kept" "$(t_lock_presence "$(t_lock_dir)")|$(<"$(t_lock_dir)/owner")" "present|$(t_owner_fields)"
t_conclude "$check"

check="acquireRunLock_notComposeProjectName_failsWithoutTakingLock"
for t_name in Et-test _et et.test et/../x "et test"; do
    t_new_case
    PROJECT="$t_name"
    t_run_sub acquire_run_lock
    t_expect "[$t_name]: exit status" "$T_STATUS" 1
    t_expect_line "[$t_name]: verdict" "$T_CASE_DIR/out" \
        "FAIL run lock: project name [$(printf '%q' "$t_name")] is not a Compose project name (lower-case letters, digits, - and _, starting with a letter or digit), so no lock is taken for it"
    t_expect "[$t_name]: no lock" "$(compgen -G "$T_CASE_DIR/*.lock" || true)" ""
done
t_conclude "$check"

check="acquireRunLock_lockNotCreatable_failsNamingTheError"
t_new_case
LOCK_ROOT="$T_CASE_DIR/absent"
t_run_sub acquire_run_lock
first=""
IFS= read -r first <"$T_CASE_DIR/out" || true
t_expect "exit status" "$T_STATUS" 1
if [[ "$first" != "FAIL run lock: could not create $T_CASE_DIR/absent/pi-loadgen-check.et-test.lock: mkdir: "* ]]; then
    t_reasons+=("verdict: got [$(t_text "$first")]")
fi
t_conclude "$check"

check="acquireRunLock_ownerNotRecorded_failsAndCleanupRemovesTheLock"
t_new_case
t_run_sub t_unrecordable_lock
t_expect "exit status" "$T_STATUS" 1
t_expect_line "verdict" "$T_CASE_DIR/out" \
    "FAIL run lock: created $(t_lock_dir) but could not record this run in it: mv: simulated failure"
t_expect_line "released" "$T_CASE_DIR/out" "INFO cleanup: run lock $(t_lock_dir) released"
t_expect "lock removed" "$(t_lock_presence "$(t_lock_dir)")" absent
t_conclude "$check"

check="cleanup_runLock_releasesOnlyALockThisRunHolds"
t_new_case
t_run_sub t_lock_through_cleanup
t_expect "held: exit status" "$T_STATUS" 0
t_expect_line "held: released" "$T_CASE_DIR/out" "INFO cleanup: run lock $(t_lock_dir) released"
t_expect_line "held: cleanup passes" "$T_CASE_DIR/out" "PASS cleanup"
t_expect "held: lock removed" "$(t_lock_presence "$(t_lock_dir)")" absent
t_new_case
mkdir "$(t_lock_dir)"
echo "pid=1" >"$(t_lock_dir)/owner"
t_run_sub t_exit_through_cleanup 0
t_expect "not held: exit status" "$T_STATUS" 0
t_expect_no_match "not held: nothing released" "$T_CASE_DIR/out" 'run lock'
t_expect "not held: other run's lock kept" "$(<"$(t_lock_dir)/owner")" "pid=1"
t_new_case
t_run_sub t_lock_through_cleanup extra
t_expect "removal fails: exit status" "$T_STATUS" 1
t_expect_match "removal fails: verdict" "$T_CASE_DIR/out" \
    '^FAIL cleanup: run lock not released: removing .*/pi-loadgen-check[.]et-test[.]lock failed: rmdir: '
t_expect "removal fails: unknown file kept" "$(t_lock_presence "$(t_lock_dir)/extra")" present
t_conclude "$check"

check="resumeExit_runLock_releasesOnlyALockThisRunHolds"
# resume_exit ends a --resume-cleanup run that stops before cleanup takes over: it removes the
# lock the run took, fails the cleanup check when that removal fails, and prints the SUMMARY line.
t_new_case
t_run_sub t_lock_through_resume_exit
t_expect "held: exit status" "$T_STATUS" 0
t_expect_line "held: released" "$T_CASE_DIR/out" "INFO cleanup: run lock $(t_lock_dir) released"
t_expect_line "held: summary" "$T_CASE_DIR/out" "SUMMARY 1 passed, 0 failed"
t_expect "held: lock removed" "$(t_lock_presence "$(t_lock_dir)")" absent
t_new_case
mkdir "$(t_lock_dir)"
echo "pid=1" >"$(t_lock_dir)/owner"
t_run_sub t_exit_through_resume_exit
t_expect "not held: exit status" "$T_STATUS" 0
t_expect_no_match "not held: nothing released" "$T_CASE_DIR/out" 'run lock'
t_expect_line "not held: summary" "$T_CASE_DIR/out" "SUMMARY 0 passed, 0 failed"
t_expect "not held: other run's lock kept" "$(<"$(t_lock_dir)/owner")" "pid=1"
t_new_case
t_run_sub t_lock_through_resume_exit extra
t_expect "removal fails: exit status" "$T_STATUS" 1
t_expect_match "removal fails: verdict" "$T_CASE_DIR/out" \
    '^FAIL cleanup: run lock not released: removing .*/pi-loadgen-check[.]et-test[.]lock failed: rmdir: '
t_expect_line "removal fails: summary" "$T_CASE_DIR/out" "SUMMARY 1 passed, 1 failed"
t_expect "removal fails: unknown file kept" "$(t_lock_presence "$(t_lock_dir)/extra")" present
t_conclude "$check"

# ---------------------------------------------------------------------------------------------
# HTTP, polling and logs

check="http_responses_setsStatusAndBodyOrTransportError"
t_new_case
t_respond GET "$FLAG_URL" 200 "$T_FLAG_ON"
t_respond PUT "$FLAG_URL" 200 '@request'
http GET "$FLAG_URL"
t_expect "GET" "$HTTP_STATUS|$HTTP_BODY" "200|$T_FLAG_ON"
http PUT "$FLAG_URL" '{"enabled": false}'
t_expect "PUT body through stdin" "$HTTP_STATUS|$HTTP_BODY" '200|{"enabled": false}'
http DELETE "$ALERTS_URL/$ID1"
t_expect "transport error" "$HTTP_STATUS|$HTTP_BODY|$(status_text)" \
    "000||transport error ($T_CURL_REFUSED)"
t_conclude "$check"

check="http_curlArguments_disableConfigFirstAndPinTransportPolicy"
# LABEL|METHOD|BODY|OPTIONS: http METHOD URL, with BODY as its third argument unless BODY is
# empty, passes curl the transport policy first, then the request's options, ending with
# OPTIONS, and the URL.
t_new_case
t_policy="--disable --proto =http,https --max-redirs 0 --noproxy *"
for row in 'body|PUT|{"enabled": true}|-H Content-Type: application/json --data-binary @-' \
    'no body, GET|GET||' \
    'no body, DELETE|DELETE||' \
    'no body, PUT|PUT||-H Content-Length: 0'; do
    IFS='|' read -r t_label t_method t_body t_options <<<"$row"
    if [[ -n "$t_body" ]]; then
        http "$t_method" "$FLAG_URL" "$t_body"
    else
        http "$t_method" "$FLAG_URL"
    fi
    first=""
    IFS= read -r first <"$STUB_DIR/http.argv" || true
    t_expect "$t_label: first argument" "$first" "--disable"
    t_expect "$t_label: arguments" "$(t_lines "$STUB_DIR/http.argv")" \
        "$t_policy -sS --max-time $HTTP_TIMEOUT_SECONDS -X $t_method -o $RUN_DIR/body -D $RUN_DIR/headers -w %{http_code} -H Accept: application/json${t_options:+ $t_options} $FLAG_URL"
done
t_conclude "$check"

check="http_ambientCurlConfiguration_ignoredSoTheRequestGoesStraightToItsUrl"
# The real curl, under one ambient SOURCE of t_ambient_curl per row. http() fails to connect to
# the closed target port itself, names no proxy and writes no trace file; plain curl under the
# same SOURCE, the control, dials the proxy's port instead.
t_direct_re='127[.]0[.]0[.]1( port |:)9([^0-9]|$)'
t_proxied_re='127[.]0[.]0[.]1( port |:)1([^0-9]|$)'
for t_source in curlrc variables; do
    t_new_case
    t_run_sub t_ambient_curl "$t_source" http
    t_reply=()
    mapfile -t t_reply <"$T_CASE_DIR/out"
    t_expect "$t_source: exit status" "$T_STATUS" 0
    t_expect "$t_source: status" "${t_reply[0]:-}" "000"
    if [[ ! "${t_reply[1]:-}" =~ $t_direct_re || "${t_reply[1]:-}" == *proxy* ]]; then
        t_reasons+=("$t_source: error [$(t_text "${t_reply[1]:-}")] is not a direct connection failure to $T_CLOSED_URL")
    fi
    t_expect "$t_source: no trace file" "$(compgen -G "$T_CASE_DIR/ambient-trace" || true)" ""
    t_run_sub t_ambient_curl "$t_source" plain
    if [[ ! "$(<"$T_CASE_DIR/out")" =~ $t_proxied_re ]]; then
        t_reasons+=("$t_source control: plain curl did not dial $T_AMBIENT_PROXY: [$(t_text "$(<"$T_CASE_DIR/out")")]")
    fi
    if [[ "$t_source" == "curlrc" ]]; then
        t_expect "$t_source control: trace file" "$(compgen -G "$T_CASE_DIR/ambient-trace" || true)" \
            "$T_CASE_DIR/ambient-trace"
    fi
done
t_conclude "$check"

check="flagReply_bodies_normalizesTheFlagOrNamesTheFirstBrokenRule"
# LABEL;FILTER;RESULT: the body is T_FLAG_OFF after FILTER (t_flag_body). RESULT is
# "ENABLED MODIFIABLE" for an accepted flag, otherwise the fixed reason.
for row in 'flag off;.;false true' \
    'flag on since a time;.enabled = true | .enabledAt = "2026-01-01T00:00:00Z";true true' \
    'flag on since a time in nanoseconds;.enabled = true | .enabledAt = "2026-11-26T19:42:31.989559443Z";true true' \
    'flag on since a time with an offset;.enabled = true | .enabledAt = "2026-11-26T19:42:31+01:00";true true' \
    'flag locked;.isModifiable = false;false false' \
    'enabled quoted true;.enabled = "true";enabled is not a boolean' \
    'enabled quoted false;.enabled = "false";enabled is not a boolean' \
    'enabled null;.enabled = null;enabled is not a boolean' \
    'enabled missing;del(.enabled);enabled is not a boolean' \
    'another id;.id = "db_not_responding";id is not portfolio-insights-enabled' \
    'id a number;.id = 7;id is not a string' \
    'id missing;del(.id);id is not a string' \
    'isModifiable quoted;.isModifiable = "true";isModifiable is not a boolean' \
    'name missing;del(.name);name is not a string' \
    'description missing;del(.description);description is not a string' \
    'tag missing;del(.tag);tag is not a string' \
    'enabledAt a number;.enabledAt = 1767225600;enabledAt is not a string' \
    'enabledAt null;.enabledAt = null;enabledAt is not a string' \
    'enabledAt not a time;.enabledAt = "not-a-time";enabledAt is not an RFC 3339 time' \
    'enabledAt a date only;.enabledAt = "2026-11-26";enabledAt is not an RFC 3339 time' \
    'enabledAt a space for T;.enabledAt = "2026-11-26 19:42:31Z";enabledAt is not an RFC 3339 time' \
    'enabledAt ten fraction digits;.enabledAt = "2026-11-26T19:42:31.1234567890Z";enabledAt is not an RFC 3339 time' \
    'enabledAt a trailing newline;.enabledAt = "2026-11-26T19:42:31Z\n";enabledAt is not an RFC 3339 time' \
    'enabledAt empty;.enabledAt = "";enabledAt is not an RFC 3339 time' \
    'two JSON values;., .;not one JSON value' \
    'empty body;empty;not one JSON value' \
    'array of the flag;[.];not a JSON object' \
    'bare boolean;"true";not a JSON object' \
    'invalid JSON;"{\"id\":";not valid JSON' \
    'trailing text;tojson + " x";not valid JSON'; do
    IFS=';' read -r t_label t_filter t_result <<<"$row"
    t_body="$(t_flag_body "$t_filter")"
    set +e
    flag_reply "$t_body"
    status=$?
    set -e
    if [[ "$t_result" == "true "* || "$t_result" == "false "* ]]; then
        t_expect "$t_label" "$status|$FLAG_ENABLED $FLAG_MODIFIABLE|$FLAG_REASON" "0|$t_result|"
    else
        t_expect "$t_label" "$status|$FLAG_ENABLED$FLAG_MODIFIABLE|$FLAG_REASON" "1||$t_result"
    fi
done
t_conclude "$check"

check="poll_attempts_returnsOnSuccessOrFailsAtDeadlineWithoutWaiting"
t_new_case
t_attempts=0
set +e
poll "readiness" 60 5 t_succeed_on 3 >"$T_CASE_DIR/poll.out"
status=$?
set -e
t_expect "success on the third attempt" \
    "$status|$t_attempts|$(t_lines "$STUB_DIR/sleeps")|$(<"$T_CASE_DIR/poll.out")" "0|3|5 5|"
t_new_case
t_attempts=0
set +e
poll "readiness" 10 5 t_succeed_on 99 >"$T_CASE_DIR/poll.out"
status=$?
set -e
# The second attempt leaves 5 s, one step: the poll ends there rather than sleep into its deadline
# and start an attempt with no time left.
t_expect "deadline expired" \
    "$status|$t_attempts|$(t_lines "$STUB_DIR/sleeps")|$(<"$T_CASE_DIR/poll.out")" \
    "1|2|5|FAIL readiness: deadline 10 s expired; attempt 2"
t_conclude "$check"

check="poll_attemptEndingAtOrAfterDeadline_failsAsLateSuccess"
t_poll_outcome 10 5 t_attempt_lasting 20 0
t_expect "success 10 s late" "$T_OUTCOME" \
    "1|1||FAIL readiness: attempt succeeded at or after the deadline of 10 s, 10 s late"
# Seen in the deadline's second, a success may have ended up to a second past TIMEOUT.
t_poll_outcome 10 5 t_attempt_lasting 10 0
t_expect "success at the deadline" "$T_OUTCOME" \
    "1|1||FAIL readiness: attempt succeeded at or after the deadline of 10 s"
t_conclude "$check"

check="poll_lastAttemptAfterSteps_acceptsSuccessOnlyBeforeDeadlineSecond"
# Three 3 s steps start the fourth attempt 9 s into a 10 s poll, the last second before the
# deadline. A success seen in that second counts. The same attempt taking one second more is
# seen in the deadline's second, as a last request capped at the one second left ends.
t_poll_outcome 10 3 t_succeed_lasting 4 0
t_expect "success one second before the deadline" "$T_OUTCOME" "0|4|3 3 3|"
t_poll_outcome 10 3 t_succeed_lasting 4 1
t_expect "success at the deadline second" "$T_OUTCOME" \
    "1|4|3 3 3|FAIL readiness: attempt succeeded at or after the deadline of 10 s"
t_conclude "$check"

check="poll_noTimeLeft_startsNoAttemptAndNoSleep"
t_poll_outcome 0 5 t_succeed_on 1
t_expect "deadline already reached" "$T_OUTCOME" "1|0||FAIL readiness: deadline 0 s expired"
t_poll_outcome 10 5 t_attempt_lasting 7 1
t_expect "failed attempt leaving less than a step" "$T_OUTCOME" \
    "1|1||FAIL readiness: deadline 10 s expired; attempt 1"
t_conclude "$check"

check="readinessOnce_timeLeft_capsEachRequestAndSendsNoneWithoutTime"
t_new_case
t_respond GET "$BASE_URL/broker-service/readyz" 200 'ok'
t_respond GET "$BASE_URL/feature-flag-service/readyz" 200 'ok'
T_BROKER_READYZ="GET $BASE_URL/broker-service/readyz"
T_READYZ_CALLS="$T_BROKER_READYZ GET $BASE_URL/feature-flag-service/readyz"
T_READYZ_200="broker-service readyz gave status 200, feature-flag-service readyz gave status 200"
T_NO_TIME="readyz not requested: no time left before the readiness deadline"
t_readiness_outcome
t_expect "outside a poll" "$T_OUTCOME" "0|15 15|$T_READYZ_CALLS|$T_READYZ_200"
PROBE_DEADLINE=$((FAKE_NOW + 300))
t_readiness_outcome
t_expect "300 s left" "$T_OUTCOME" "0|15 15|$T_READYZ_CALLS|$T_READYZ_200"
PROBE_DEADLINE=$((FAKE_NOW + 7))
t_readiness_outcome
t_expect "7 s left" "$T_OUTCOME" "0|7 7|$T_READYZ_CALLS|$T_READYZ_200"
t_run_sub t_readiness_ticking
t_expect "time runs out during the first request" "$T_STATUS|$(<"$T_CASE_DIR/out")" \
    "0|1|7|$T_BROKER_READYZ|broker-service readyz gave status 200, feature-flag-service $T_NO_TIME"
PROBE_DEADLINE="$FAKE_NOW"
t_readiness_outcome
t_expect "no time left" "$T_OUTCOME" "1|||broker-service $T_NO_TIME"
PROBE_DEADLINE=""
: >"$STUB_DIR/http.max-times"
set +e
poll "readiness" 7 5 readiness_once >"$T_CASE_DIR/poll.out"
status=$?
set -e
t_expect "through a 7 s poll" "$status|$(t_lines "$STUB_DIR/http.max-times")|$PROBE_DEADLINE" "0|7 7|"
t_new_case
t_respond GET "$BASE_URL/broker-service/readyz" 503 'unhealthy'
t_respond GET "$BASE_URL/feature-flag-service/readyz" 200 'ok'
t_readiness_outcome
t_expect "broker-service not ready" "$T_OUTCOME" \
    "1|15 15|$T_READYZ_CALLS|broker-service readyz gave status 503, feature-flag-service readyz gave status 200"
t_conclude "$check"

check="loadgenLogs_colouredCrlfOutput_printsPlainLines"
t_new_case
t_line_1="$(t_visit_line v1 "Running visit [long_sell_success]" long_sell_success)"
t_line_2="$(t_timeframe_line 5m '{"long_sell_success":{"total":1,"avgDurationMs":900,"failRate":0}}')"
# A single and a multi-parameter colour code around lines that loadgen_logs keeps.
printf '\033[32m%s\033[39m\r\n\033[1;33m%s\033[0m\r\n' "$t_line_1" "$t_line_2" >"$STUB_DIR/loadgen.log"
t_expect "output" "$(loadgen_logs "$WINDOW_SINCE")" "$t_line_1"$'\n'"$t_line_2"
t_conclude "$check"

# ---------------------------------------------------------------------------------------------
# Stats breakdowns and visit families

J_FIRST='{"deposit_and_buy_success":{"total":1,"avgDurationMs":900,"failRate":0}}'
J_LAST='{"deposit_and_buy_success":{"total":4,"avgDurationMs":900,"failRate":0.25},"long_sell_error":{"total":2,"avgDurationMs":300,"failRate":1}}'
J_TIMEFRAME='{"deposit_and_buy_success":{"total":9,"avgDurationMs":900,"failRate":0}}'

check="extractBreakdown_statsLines_printsLastCumulativeBreakdownAndItsLine"
t_new_case
{
    t_stats_line "$J_FIRST"
    t_timeframe_line 5m "$J_TIMEFRAME"
    t_visit_line v1 "Running visit [deposit_and_buy_success]" deposit_and_buy_success
    t_stats_line "$J_LAST"
    t_timeframe_line 5m "$J_TIMEFRAME"
    t_timeframe_line 1h "$J_TIMEFRAME"
} >"$T_CASE_DIR/stats.log"
t_stats_line "$J_LAST" >"$T_CASE_DIR/expected.line"
status=0
json="$(extract_breakdown "$T_CASE_DIR/stats.log" "$T_CASE_DIR/stats.line")" || status=$?
t_expect "breakdown" "$status|$json" "0|$J_LAST"
t_expect "line file" "$(<"$T_CASE_DIR/stats.line")" "$(<"$T_CASE_DIR/expected.line")"
t_conclude "$check"

check="extractBreakdown_noUsableLastLine_failsWithoutLineFile"
t_new_case
t_row=0
# t_expect_no_breakdown ROW: extract_breakdown over T_CASE_DIR/row.log fails and writes no line
# file.
t_expect_no_breakdown() {
    local status=0 json line_file="none"
    t_row=$((t_row + 1))
    json="$(extract_breakdown "$T_CASE_DIR/row.log" "$T_CASE_DIR/row-$t_row.line")" || status=$?
    if [[ -e "$T_CASE_DIR/row-$t_row.line" ]]; then
        line_file="written"
    fi
    t_expect "$1" "$status|$json|$line_file" "1||none"
}
t_visit_line v1 "Opening portfolio insights page" >"$T_CASE_DIR/row.log"
t_expect_no_breakdown "no stats line"
{
    t_timeframe_line 5m "$J_TIMEFRAME"
    t_timeframe_line 1h "$J_TIMEFRAME"
} >"$T_CASE_DIR/row.log"
t_expect_no_breakdown "timeframe lines only"
t_stats_line '{"deposit_and_buy_success":{"total":1,' >"$T_CASE_DIR/row.log"
t_expect_no_breakdown "malformed JSON"
t_stats_line '[1,2]' >"$T_CASE_DIR/row.log"
t_expect_no_breakdown "array"
t_stats_line '{"deposit_and_buy_success":3}' >"$T_CASE_DIR/row.log"
t_expect_no_breakdown "entry not an object"
t_stats_line '{"deposit_and_buy_success":{"total":"3","avgDurationMs":1,"failRate":0}}' >"$T_CASE_DIR/row.log"
t_expect_no_breakdown "total not a number"
t_stats_line '{"deposit_and_buy_success":{"total":3,"avgDurationMs":1}}' >"$T_CASE_DIR/row.log"
t_expect_no_breakdown "failRate missing"
t_stats_line '{"deposit_and_buy_success":{"total":3,"avgDurationMs":1,"failRate":null}}' >"$T_CASE_DIR/row.log"
t_expect_no_breakdown "failRate null"
{
    t_stats_line "$J_FIRST"
    t_stats_line '{"a":'
} >"$T_CASE_DIR/row.log"
t_expect_no_breakdown "malformed after a valid line"
echo "[2026-01-01 00:35:00+00:00][stats:runner][INFO]: The loadgen has been running since [Thu, 01 Jan 2026 00:00:00 GMT] and generated [0] visits" \
    >"$T_CASE_DIR/row.log"
t_expect_no_breakdown "no breakdown"
t_conclude "$check"

FAMILY_JSON='{"deposit_and_buy_success":{"total":2,"avgDurationMs":1,"failRate":0},"deposit_and_long_buy_success":{"total":5,"avgDurationMs":1,"failRate":0},"deposit_and_long_buy_error":{"total":4,"avgDurationMs":1,"failRate":0.25},"long_sell_success":{"total":3,"avgDurationMs":1,"failRate":0},"long_sell_timeout":{"total":2,"avgDurationMs":1,"failRate":0.5},"long_sell_error":{"total":4,"avgDurationMs":1,"failRate":1},"order_credit_card":{"total":1,"avgDurationMs":1,"failRate":0},"portfolio_insights_alert":{"total":1,"avgDurationMs":1,"failRate":2.220446049250313e-16}}'

check="familyNames_breakdown_listsNamesEqualToFamilyOrPrefixedByIt"
t_expect "deposit_and_buy never takes deposit_and_long_buy_*" \
    "$(family_names deposit_and_buy "$FAMILY_JSON")" "deposit_and_buy_success"
t_expect "deposit_and_long_buy" "$(family_names deposit_and_long_buy "$FAMILY_JSON")" \
    $'deposit_and_long_buy_error\ndeposit_and_long_buy_success'
t_expect "long_sell" "$(family_names long_sell "$FAMILY_JSON")" \
    $'long_sell_error\nlong_sell_success\nlong_sell_timeout'
t_expect "exact name" "$(family_names order_credit_card "$FAMILY_JSON")" "order_credit_card"
t_expect "family absent" "$(family_names sell_and_withdraw "$FAMILY_JSON")" ""
t_expect "malformed JSON" "$(family_names long_sell '{')" ""
t_conclude "$check"

check="familyCompletions_breakdown_sumsRoundedCompletionsPerFamily"
t_expect "deposit_and_buy never takes deposit_and_long_buy_*" \
    "$(family_completions deposit_and_buy "$FAMILY_JSON")" 2
t_expect "deposit_and_long_buy 5 + 4 x 0.75" "$(family_completions deposit_and_long_buy "$FAMILY_JSON")" 8
t_expect "long_sell 3 + 1 + 0" "$(family_completions long_sell "$FAMILY_JSON")" 4
t_expect "0.9999999999999998 rounds to 1" "$(family_completions portfolio_insights_alert "$FAMILY_JSON")" 1
t_expect "6.999999999999999 rounds to 7" \
    "$(family_completions long_sell '{"long_sell_success":{"total":10,"avgDurationMs":1,"failRate":0.30000000000000004}}')" 7
t_expect "every visit failed" \
    "$(family_completions long_sell '{"long_sell_error":{"total":3,"avgDurationMs":1,"failRate":1}}')" 0
t_expect "family absent" "$(family_completions sell_and_withdraw "$FAMILY_JSON")" 0
t_conclude "$check"

check="familyFailing_breakdown_listsSortedNamesWithPositiveFailRate"
t_expect "long_sell" "$(family_failing long_sell "$FAMILY_JSON")" $'long_sell_error\nlong_sell_timeout'
t_expect "deposit_and_buy never takes deposit_and_long_buy_*" "$(family_failing deposit_and_buy "$FAMILY_JSON")" ""
t_expect "deposit_and_long_buy" "$(family_failing deposit_and_long_buy "$FAMILY_JSON")" \
    "deposit_and_long_buy_error"
t_expect "failRate 0" "$(family_failing order_credit_card "$FAMILY_JSON")" ""
t_conclude "$check"

check="failRate_visitName_printsItsRateOrNothing"
t_expect "failRate 0" "$(fail_rate order_credit_card "$FAMILY_JSON")" 0
t_expect "failRate 0.5" "$(fail_rate long_sell_timeout "$FAMILY_JSON")" 0.5
t_expect "name absent" "$(fail_rate sell_and_withdraw_success "$FAMILY_JSON")" ""
t_conclude "$check"

check="familyOf_visitNames_mapsToExpectedFamilyOrOther"
for row in deposit_and_buy_success:deposit_and_buy deposit_and_long_buy_timeout:deposit_and_long_buy \
    long_sell_error:long_sell sell_and_withdraw_success:sell_and_withdraw \
    order_credit_card:order_credit_card portfolio_insights_alert:portfolio_insights_alert \
    long_sellx:other deposit_and:other unknown_visit:other; do
    t_expect "${row%%:*}" "$(family_of "${row%%:*}")" "${row#*:}"
done
t_conclude "$check"

check="errorCountsFile_visitErrorLines_countsLinesPerVisitName"
t_new_case
{
    t_visit_line v1 "Worker had error when running visit: [Error: timeout]" long_sell_error
    t_visit_line v2 "Running visit [long_sell_success]" long_sell_success
    t_visit_line v3 "Worker had error when running visit: [TimeoutError: waiting for selector]"
    t_visit_line v4 "Worker had error getting browser context [Error: closed]" deposit_and_buy_success
    t_visit_line v5 "Worker had error when running visit: [Error: 500]" long_sell_error
} >"$T_CASE_DIR/errors.log"
: >"$T_CASE_DIR/empty.log"
t_expect "error lines" "$(error_counts_file "$T_CASE_DIR/errors.log")" \
    $'2 long_sell_error\n1 portfolio_insights_alert'
t_expect "no error line" "$(error_counts_file "$T_CASE_DIR/empty.log")" ""
t_conclude "$check"

check="errorCounts_loadgenOutputSince_printsErrorCountsOrFailsWhenLogsFail"
t_new_case
{
    t_visit_line v1 "Worker had error when running visit: [Error: timeout]" long_sell_error
    t_visit_line v2 "Running visit [long_sell_success]" long_sell_success
    t_visit_line v3 "Worker had error when running visit: [TimeoutError: waiting for selector]"
    t_visit_line v4 "Worker had error when running visit: [Error: 500]" long_sell_error
} >"$STUB_DIR/loadgen.log"
status=0
out="$(error_counts "$WINDOW_SINCE")" || status=$?
t_expect "counts" "$status|$out" $'0|2 long_sell_error\n1 portfolio_insights_alert'
t_expect "loadgen logs since SINCE" "$(<"$STUB_DIR/docker.calls")" "MSYS_NO_PATHCONV=1
compose
-p
et-test
-f
compose.dev.yaml
logs
--no-color
--no-log-prefix
--since
$WINDOW_SINCE
loadgen
--"
t_new_case
t_visit_line v1 "Worker had error when running visit: [Error: timeout]" long_sell_error >"$STUB_DIR/loadgen.log"
STUB_LOGS_STATUS=1
status=0
out="$(error_counts "$WINDOW_SINCE")" || status=$?
t_expect "loadgen logs fail" "$status|$out" "1|"
t_conclude "$check"

# ---------------------------------------------------------------------------------------------
# Checks on breakdowns

check="checkFamilies_breakdown_passesOnlyFamiliesWithACompletion"
t_new_case
check_families "run B" B "$FAMILY_JSON" long_sell sell_and_withdraw >"$T_CASE_DIR/out"
check_families "run A" A '{"long_sell_error":{"total":3,"avgDurationMs":1,"failRate":1}}' long_sell \
    >>"$T_CASE_DIR/out"
t_expect "verdict lines" "$(<"$T_CASE_DIR/out")" \
    "PASS run B family long_sell: 4 completed visits (names: long_sell_error long_sell_success long_sell_timeout)
FAIL run B family sell_and_withdraw: 0 completed visits (names: none)
FAIL run A family long_sell: 0 completed visits (names: long_sell_error)"
t_expect "recorded verdicts" "$(<"$RUN_DIR/verdicts")" \
    $'B\tlong_sell\tPASS\nB\tsell_and_withdraw\tFAIL\nA\tlong_sell\tFAIL'
t_conclude "$check"

check="checkVisitFailRate_breakdown_passesOnlyAZeroFailRate"
t_new_case
check_visit_fail_rate "run B" B '{"portfolio_insights_alert":{"total":3,"avgDurationMs":1,"failRate":0}}' \
    >"$T_CASE_DIR/out"
check_visit_fail_rate "run B" B '{"portfolio_insights_alert":{"total":4,"avgDurationMs":1,"failRate":0.25}}' \
    >>"$T_CASE_DIR/out"
check_visit_fail_rate "run B" B "$J_FIRST" >>"$T_CASE_DIR/out"
t_expect "verdict lines" "$(<"$T_CASE_DIR/out")" "PASS run B portfolio_insights_alert failRate: 0 over 3 visits
FAIL run B portfolio_insights_alert failRate: failRate [0.25]
FAIL run B portfolio_insights_alert failRate: visit not drawn"
check_visit_fail_rate "run B" B "$FAMILY_JSON" >"$T_CASE_DIR/tiny.out"
t_expect_match "failRate 2.2e-16" "$T_CASE_DIR/tiny.out" '^FAIL run B portfolio_insights_alert failRate: failRate \['
t_conclude "$check"

check="compareFailures_runBreakdowns_failsOnlyNamesNewlyFailingInRunB"
t_new_case
printf '%s\n' "$FAMILY_JSON" >"$RUN_DIR/breakdown-A.json"
printf '%s\n' '{"long_sell_error":{"total":1,"avgDurationMs":1,"failRate":1},"long_sell_success":{"total":2,"avgDurationMs":1,"failRate":0}}' \
    >"$RUN_DIR/breakdown-B.json"
compare_failures >"$T_CASE_DIR/out"
t_expect_no_match "failing names a subset of run A's" "$T_CASE_DIR/out" '^FAIL '
t_expect "one check per existing family" "$(t_count "$T_CASE_DIR/out")" 5
t_new_case
printf '%s\n' '{"long_sell_error":{"total":1,"avgDurationMs":1,"failRate":1}}' >"$RUN_DIR/breakdown-A.json"
printf '%s\n' '{"long_sell_error":{"total":1,"avgDurationMs":1,"failRate":1},"long_sell_timeout":{"total":2,"avgDurationMs":1,"failRate":0.5},"deposit_and_buy_success":{"total":5,"avgDurationMs":1,"failRate":0.2}}' \
    >"$RUN_DIR/breakdown-B.json"
compare_failures >"$T_CASE_DIR/out"
t_expect_line "new long_sell failure" "$T_CASE_DIR/out" \
    "FAIL run B no new failures long_sell: failing in run B but not in run A: long_sell_timeout"
t_expect_line "new deposit_and_buy failure" "$T_CASE_DIR/out" \
    "FAIL run B no new failures deposit_and_buy: failing in run B but not in run A: deposit_and_buy_success"
t_expect_line "family without failures" "$T_CASE_DIR/out" \
    "PASS run B no new failures order_credit_card: failing [none], run A failing [none]"
t_new_case
printf '%s\n' "$FAMILY_JSON" >"$RUN_DIR/breakdown-B.json"
compare_failures >"$T_CASE_DIR/out"
t_expect "run A without breakdown" "$(<"$T_CASE_DIR/out")" \
    "FAIL run B comparison: run A has no breakdown to compare with"
t_conclude "$check"

check="watchProgress_untilDeadline_printsTotalsAndErrorLinesEachMinute"
t_new_case
WINDOW_START_EPOCH="$FAKE_NOW"
{
    t_stats_line "$J_LAST"
    t_visit_line v1 "Worker had error when running visit: [Error: 500]" long_sell_error
} >"$STUB_DIR/loadgen.log"
# A window of 150 s: reads at minutes 1 and 2, then a last step of the 30 s left, at whose end
# the due read is skipped.
watch_progress A $((FAKE_NOW + 150)) >"$T_CASE_DIR/out"
t_expect "progress lines and steps" "$(<"$T_CASE_DIR/out")|$(t_lines "$STUB_DIR/sleeps")" \
    "INFO run A progress 1/35 min: totals [deposit_and_buy_success=4 long_sell_error=2] error lines [long_sell_error=1]
INFO run A progress 2/35 min: totals [deposit_and_buy_success=4 long_sell_error=2] error lines [long_sell_error=1]
INFO run A progress 2/35 min: read skipped at the window end; the breakdown and the window's closing read follow|60 60 30"
t_conclude "$check"

# ---------------------------------------------------------------------------------------------
# Alerts loadgen created

check="createdIds_createdLines_printsCanonicalLowerCaseUniqueIds"
t_new_case
{
    t_visit_line v1 "Created alert [ABCDEF01-0000-4000-8000-00000000000A] threshold [1000000.12345671]"
    t_visit_line v2 "Created alert [$ID2] threshold [1000000.12345672]"
    t_visit_line v2 "Created alert [$ID2] threshold [1000000.12345672]"
    t_visit_line v3 "Created alert [{$ID3}] threshold [1000000.12345673]"
    t_visit_line v4 "Created alert [$T_DASHES] threshold [1000000.12345674]"
    t_visit_line v5 "Created alert [00000005000040008000000000000005abcd] threshold [1000000.12345675]"
    t_visit_line v6 "Created alert output for threshold [1000000.12345676] unreadable, retrying"
    t_visit_line v7 "Deleted alert [$ID4] via ui"
    t_visit_line v8 "Create unconfirmed threshold [1000000.12345678], outcome unknown"
} >"$T_CASE_DIR/loadgen.log"
t_expect "created ids" "$(created_ids "$T_CASE_DIR/loadgen.log")" \
    "$ID2"$'\n'"abcdef01-0000-4000-8000-00000000000a"
t_conclude "$check"

check="resolvedIds_resolutionLines_printsIdsDeletedViaUiOrApiOrAlreadyAbsent"
t_new_case
{
    t_visit_line v1 "Deleted alert [$ID1] via ui"
    t_visit_line v2 "Deleted alert [$ID2] via api"
    t_visit_line v3 "Alert [$ID3] already absent"
    t_visit_line v4 "Alert [$ID4] left in place: 500"
    t_visit_line v5 "Deleted alert [$ID5] via smoke"
    t_visit_line v6 "Deleted alert [ABCDEF01-0000-4000-8000-00000000000A] via ui"
} >"$T_CASE_DIR/loadgen.log"
t_expect "resolved ids" "$(resolved_ids "$T_CASE_DIR/loadgen.log")" \
    "$ID1"$'\n'"$ID2"$'\n'"$ID3"$'\n'"abcdef01-0000-4000-8000-00000000000a"
t_conclude "$check"

check="unresolvedIds_log_printsCreatedIdsWithoutResolution"
t_new_case
{
    t_resolved_visit v1 "$ID1"
    t_visit_line v2 "Created alert [$ID2] threshold [1000000.12345672]"
    t_visit_line v2 "Alert [$ID2] left in place: 500"
    t_visit_line v3 "Created alert [$ID3] threshold [1000000.12345673]"
    t_visit_line v3 "Alert [$ID3] already absent"
    t_visit_line v4 "Deleted alert [$ID4] via api"
} >"$T_CASE_DIR/loadgen.log"
t_expect "unresolved ids" "$(unresolved_ids "$T_CASE_DIR/loadgen.log")" "$ID2"
t_conclude "$check"

check="ownUnresolved_ownedList_addsOnlyNewUnresolvedIds"
t_new_case
printf '%s\n' "$ID2" >"$RUN_DIR/owned"
{
    t_resolved_visit v1 "$ID1"
    t_visit_line v2 "Created alert [$ID2] threshold [1000000.12345672]"
    t_visit_line v4 "Created alert [$ID4] threshold [1000000.12345674]"
} >"$T_CASE_DIR/loadgen.log"
own_unresolved "$T_CASE_DIR/loadgen.log"
t_expect "owned and new-owned" "$(t_lines "$RUN_DIR/owned")|$(t_lines "$RUN_DIR/new-owned")" "$ID2 $ID4|$ID4"
t_conclude "$check"

check="ownUnresolved_windowOutputRewrittenLater_keepsCreationEvidenceOfOwnedIds"
# A later close of run B rewrites its kept output from a cut-off read that lost the create of an
# id owned from the first: run B's observed set still shows it created (creation_evidence).
t_new_case
{
    t_resolved_visit v1 "$ID1"
    t_visit_line v2 "Created alert [$ID2] threshold [1000000.12345672]"
} >"$RUN_DIR/B.log"
own_unresolved "$RUN_DIR/B.log"
t_resolved_visit v1 "$ID1" >"$RUN_DIR/B.log"
creation_evidence "$RUN_DIR" | LC_ALL=C sort -u >"$T_CASE_DIR/evidence"
t_expect "owned, observed set and creation evidence" \
    "$(t_lines "$RUN_DIR/owned")|$(t_lines "$RUN_DIR/observed-created-B")|$(t_lines "$T_CASE_DIR/evidence")" \
    "$ID2|$ID2|$ID1 $ID2"
t_conclude "$check"

check="ownUnresolved_evidenceAppendFails_stillOwnsIdsAndFails"
# Run B's observed set cannot take its unresolved ids, here because it is a symbolic link into a
# directory that does not exist, while its final output reads and the owned list takes writes:
# the call fails, yet the id it saw created and not resolved is owned, and cleanup counts it for
# deletion. Under Git Bash, ln makes a real symlink only with winsymlinks:sys; other systems
# ignore MSYS.
t_new_case
{
    t_resolved_visit v1 "$ID1"
    t_visit_line v2 "Created alert [$ID2] threshold [1000000.12345672]"
} >"$RUN_DIR/B.log"
MSYS=winsymlinks:sys ln -s "$T_CASE_DIR/missing/observed-created-B" "$RUN_DIR/observed-created-B"
t_run_sub own_unresolved "$RUN_DIR/B.log"
t_expect "status, owned and new-owned" \
    "$T_STATUS|$(t_lines "$RUN_DIR/owned")|$(t_lines "$RUN_DIR/new-owned")" "1|$ID2|$ID2"
t_run_sub remaining_owned
t_expect "cleanup candidates: status, count and to-delete" \
    "$T_STATUS|$(<"$T_CASE_DIR/out")|$(t_lines "$RUN_DIR/to-delete")" "0|1|$ID2"
t_conclude "$check"

# ---------------------------------------------------------------------------------------------
# Database (read only)

check="dbQuery_dialects_runsDialectClientInDbContainer"
# Each client gets a 15 s login and a 30 s query timeout of its own, and the exec the 60 s call
# limit: TERM at 55 s, KILL at 60 s. sqlcmd, which does not exit after its query timeout, is
# killed in the container at 50 s, and that kill is reported as its failure, status 1.
t_new_case
DIALECT="mssql"
STUB_DB_OUTPUT="7"
t_expect "mssql output" "$(db_query "SELECT 1")" 7
# shellcheck disable=SC2016 # The client command is expected unexpanded, as the container gets it.
t_expect "mssql client" "$(<"$STUB_DIR/docker.calls")" 'MSYS_NO_PATHCONV=1
compose
-p
et-test
-f
compose.dev.yaml
exec
-T
db
sh
-c
SQLCMDPASSWORD="$SA_PASSWORD" timeout -s KILL 50 /opt/mssql-tools/bin/sqlcmd -S localhost -U sa -d TradeManagement -l 15 -t 30 -b -h -1 -W -Q "$1"; rc=$?; if [ "$rc" -eq 137 ]; then echo "sqlcmd had not exited 50 s after it started" >&2; rc=1; fi; exit "$rc"
sh
SET NOCOUNT ON; SELECT 1
--'
t_expect_match "mssql exec bounded" "$STUB_DIR/timeout.calls" "^$T_BOUNDED_COMPOSE exec -T db sh -c "
t_new_case
STUB_DB_OUTPUT="7"
t_expect "postgres output" "$(db_query "SELECT 1")" 7
t_expect "postgres client" "$(<"$STUB_DIR/docker.calls")" 'MSYS_NO_PATHCONV=1
compose
-p
et-test
-f
compose.dev.yaml
exec
-T
db
psql
-v
ON_ERROR_STOP=1
-U
postgres
-d
dbname=TradeManagement connect_timeout=15 options='"'"'-c statement_timeout=30000'"'"'
-At
-F
,
-c
SELECT 1
--'
t_expect_match "postgres exec bounded" "$STUB_DIR/timeout.calls" "^$T_BOUNDED_COMPOSE exec -T db psql "
t_conclude "$check"

check="dbCountIds_queryTimesOut_failsNamingTheTimeoutNotASqlError"
for dialect in mssql postgres; do
    for t_status in 124 137; do
        t_new_case
        DIALECT="$dialect"
        STUB_EXEC_STATUS="$t_status"
        printf '%s\n' "$ID1" >"$T_CASE_DIR/ids"
        set +e
        db_count_ids "$T_CASE_DIR/ids"
        status=$?
        set -e
        t_expect "$dialect status $t_status" "$status|$DB_ERROR|$(t_count "$STUB_DIR/queries")" \
            "1|count query timed out after 60 s (Docker did not answer)|0"
    done
done
t_conclude "$check"

check="dbQuery_clientFails_exitsNonZeroWithClientError"
for dialect in mssql postgres; do
    t_new_case
    DIALECT="$dialect"
    STUB_DB_FAIL_AT=1
    status=0
    db_query "SELECT 1" >/dev/null || status=$?
    if [[ $status -ne 0 ]]; then
        status="non-zero"
    fi
    t_expect "$dialect" "$status|$(<"$RUN_DIR/db-error.log")" "non-zero|stub client: query 1 failed"
done
t_new_case
DIALECT="sqlite"
status=0
db_query "SELECT 1" >/dev/null || status=$?
t_expect "unknown dialect" "$status|$(<"$RUN_DIR/db-error.log")|$(t_count "$STUB_DIR/docker.calls")" \
    "1|unknown dialect [sqlite]|0"
t_conclude "$check"

check="dbCountChunk_dialects_countsWithExactDialectSql"
t_new_case
DIALECT="mssql"
printf '%s\n' "$ID2" >"$STUB_DIR/alerts.rows"
t_expect "mssql" "$(db_count_chunk "'$ID1'" "'$ID2'")|$(<"$STUB_DIR/queries")" \
    "1|SET NOCOUNT ON; SELECT COUNT(*) FROM [dbo].[Alerts] WHERE [Id] IN ('$ID1','$ID2')"
t_new_case
printf '%s\n' "$ID2" >"$STUB_DIR/alerts.rows"
t_expect "postgres" "$(db_count_chunk "'$ID1'" "'$ID2'")|$(<"$STUB_DIR/queries")" \
    "1|SELECT COUNT(*) FROM \"Alerts\" WHERE \"Id\" IN ('$ID1','$ID2')"
t_conclude "$check"

check="dbCountChunk_nonNumericOutput_failsWithDbErrorLine"
for row in "Msg 208, Level 16:msg 208, level 16" $'3\r\n4:3\n4'; do
    t_new_case
    STUB_DB_OUTPUT="${row%%:*}"
    status=0
    out="$(db_count_chunk "'$ID1'")" || status=$?
    t_expect "$(t_text "${row%%:*}")" "$status|$out|$(<"$RUN_DIR/db-error.log")" \
        "1||unexpected count output [${row#*:}]"
done
t_conclude "$check"

check="dbCountIds_noId_countsZeroWithoutQuery"
for row in "empty file" "blank lines"; do
    t_new_case
    if [[ "$row" == "empty file" ]]; then
        : >"$T_CASE_DIR/ids"
    else
        printf '\n\n\n' >"$T_CASE_DIR/ids"
    fi
    set +e
    db_count_ids "$T_CASE_DIR/ids"
    status=$?
    set -e
    t_expect "$row" "$status|$DB_COUNT|$DB_ERROR|$(t_count "$STUB_DIR/queries")" "0|0||0"
done
t_conclude "$check"

check="dbCountIds_populatedFile_countsMatchingRowsInOneQuery"
t_new_case
printf '%s\n\n%s\n\n%s' "$ID1" "$ID2" "$ID3" >"$T_CASE_DIR/ids"
printf '%s\n' "$ID1" "$ID3" "$ID5" >"$STUB_DIR/alerts.rows"
set +e
db_count_ids "$T_CASE_DIR/ids"
status=$?
set -e
t_expect "count" "$status|$DB_COUNT|$DB_ERROR|$(t_query_sizes)" "0|2||3"
t_conclude "$check"

check="dbCountIds_nonCanonicalId_refusesWithoutQuery"
for bad in "ABCDEF01-0000-4000-8000-00000000000A" "{$ID1}" "${ID1%?}" "${ID1%?}'" "x') OR 1=1 --" \
    "$ID1 " "$ID1"$'\r'; do
    t_new_case
    printf '%s\n' "$ID2" "$bad" "$ID3" >"$T_CASE_DIR/ids"
    set +e
    db_count_ids "$T_CASE_DIR/ids"
    status=$?
    set -e
    t_expect "$(t_text "$bad")" "$status|$DB_ERROR|$(t_count "$STUB_DIR/queries")" \
        "1|refusing id [$bad]: not a canonical UUID|0"
done
t_conclude "$check"

check="dbCountIds_chunkBoundaries_queriesAtMostChunkSizeIdsEach"
for row in "1:1" "99:99" "100:100" "101:100 1" "200:100 100"; do
    t_new_case
    t_ids 1 "${row%%:*}" >"$T_CASE_DIR/ids"
    set +e
    db_count_ids "$T_CASE_DIR/ids"
    status=$?
    set -e
    t_expect "${row%%:*} ids" "$status|$(t_query_sizes)" "0|${row#*:}"
done
t_conclude "$check"

check="dbCountIds_rowsInSeveralChunks_sumsChunkCounts"
t_new_case
t_ids 1 150 >"$T_CASE_DIR/ids"
{
    t_ids 1 1
    t_ids 100 101
    t_ids 150 150
    t_ids 999 999
} >"$STUB_DIR/alerts.rows"
set +e
db_count_ids "$T_CASE_DIR/ids"
status=$?
set -e
t_expect "count" "$status|$DB_COUNT|$(t_query_sizes)" "0|4|100 50"
t_conclude "$check"

check="dbCountIds_clientFailure_failsWithoutCountingAsSuccess"
for row in "only chunk:5:1:" "first full chunk:150:1:" "full chunk after a counted one:200:2:" \
    "last chunk after a counted one:150:2:" "non-numeric output:5:0:error" \
    "error on stdout:5:1:Invalid object name 'dbo.Alerts'."; do
    IFS=: read -r t_label t_n t_fail_at t_output <<<"$row"
    t_new_case
    t_ids 1 "$t_n" >"$T_CASE_DIR/ids"
    t_ids 1 1 >"$STUB_DIR/alerts.rows"
    STUB_DB_FAIL_AT="$t_fail_at"
    STUB_DB_OUTPUT="$t_output"
    set +e
    db_count_ids "$T_CASE_DIR/ids"
    status=$?
    set -e
    if [[ $t_fail_at -gt 0 && -n "$t_output" ]]; then
        # db_query lower-cases the client's output.
        expected="count query failed: ${t_output,,}"
    elif [[ -n "$t_output" ]]; then
        expected="count query failed: unexpected count output [$t_output]"
    else
        expected="count query failed: stub client: query $t_fail_at failed"
    fi
    t_expect "$t_label" "$status|$DB_ERROR" "1|$expected"
done
t_conclude "$check"

# ---------------------------------------------------------------------------------------------
# Setup, flag and loadgen windows

check="setup_stackStates_passesReadyStackAndEndsRunOtherwise"
t_new_case
t_ready_stack
t_run_sub t_setup_facts
t_expect "ready stack" "$T_STATUS" 0
t_expect_no_match "ready stack: no failure" "$T_CASE_DIR/out" '^FAIL '
t_expect_line "ready stack: target project" "$T_CASE_DIR/out" "PASS target project"
t_expect_line "ready stack: facts" "$T_CASE_DIR/out" "DIALECT=postgres FLAG_INITIAL=false"
t_expect "ready stack: loadgen's twin created with its weight at start, then removed" \
    "$(t_print_file "$STUB_DIR/twin.env")|$(t_lock_presence "$STUB_DIR/twin.loadgen")|$(t_print_file "$STUB_DIR/up.env")" \
    "PORTFOLIO_INSIGHTS_ALERT_WEIGHT=0|absent|"
t_new_case
t_ready_stack
grep -vxF offer-service "$STUB_DIR/services" >"$STUB_DIR/running"
t_run_sub t_setup_facts
t_expect "service stopped" "$T_STATUS" 1
t_expect_line "service stopped: verdict" "$T_CASE_DIR/out" \
    "FAIL readiness: services not running in project [et-test]: offer-service"
t_new_case
t_ready_stack
grep -vxF loadgen "$STUB_DIR/running" >"$STUB_DIR/services"
t_run_sub t_setup_facts
t_expect "no loadgen service" "$T_STATUS" 1
t_expect_line "no loadgen service: verdict" "$T_CASE_DIR/out" "FAIL readiness: the compose files define no loadgen service"
t_new_case
t_ready_stack
printf '%s\n' "DB_TYPE=sqlite" >"$STUB_DIR/env.db-adapter"
t_run_sub t_setup_facts
t_expect "unknown dialect" "$T_STATUS" 1
t_expect_line "unknown dialect: verdict" "$T_CASE_DIR/out" \
    "FAIL runtime facts: db-adapter DB_TYPE is [sqlite], expected mssql or postgres"
t_new_case
t_respond GET "$FLAG_URL" 200 "$(t_flag_body '.isModifiable = false')"
t_ready_stack
t_run_sub t_setup_facts
t_expect "flag locked" "$T_STATUS" 1
t_expect_line "flag locked: verdict" "$T_CASE_DIR/out" \
    "FAIL flag modifiable: isModifiable is [false]; a deployment with ENABLE_MODIFY=false cannot be toggled"
# LABEL;FILTER;RULE;PROBE: the flag read answers T_FLAG_OFF after FILTER; setup fails naming RULE,
# and no line of its output matches PROBE, a value only the reply holds.
for row in 'not the flag;{error: "feature_disabled"};id is not a string;feature_disabled' \
    'quoted enabled;.enabled = "true";enabled is not a boolean;\[true\]|"true"' \
    'another id;.id = "probe-7d1e";id is not portfolio-insights-enabled;probe-7d1e' \
    'quoted isModifiable;.isModifiable = "true";isModifiable is not a boolean;\[true\]|"true"'; do
    IFS=';' read -r t_label t_filter t_rule t_probe <<<"$row"
    t_new_case
    t_respond GET "$FLAG_URL" 200 "$(t_flag_body "$t_filter")"
    t_ready_stack
    t_run_sub t_setup_facts
    t_expect "$t_label" "$T_STATUS" 1
    t_expect_line "$t_label: verdict" "$T_CASE_DIR/out" \
        "FAIL flag modifiable: GET $FLAG_ID gave status 200 with a reply that is not the flag: $t_rule"
    t_expect_no_match "$t_label: reply not echoed" "$T_CASE_DIR/out" "$t_probe"
done
t_conclude "$check"

check="setup_composeConfigFailsOrTimesOut_failsReadinessBeforeAnyRequest"
# STATUS|DETAIL: config --services exits STATUS; @RUN_DIR@ stands for the case's run directory.
for row in "124|timed out after 60 s (Docker did not answer)" "137|timed out after 60 s (Docker did not answer)" \
    "1|failed, exit 1 (see @RUN_DIR@/compose.log)"; do
    t_new_case
    t_ready_stack
    STUB_CONFIG_STATUS="${row%%|*}"
    t_detail="${row#*|}"
    t_run_sub t_setup_facts
    t_expect "status ${row%%|*}: exit status" "$T_STATUS" 1
    t_expect_line "status ${row%%|*}: verdict" "$T_CASE_DIR/out" \
        "FAIL readiness: docker compose config for project [et-test] ${t_detail//@RUN_DIR@/$RUN_DIR}"
    t_expect "status ${row%%|*}: no request" "$(t_count "$STUB_DIR/http.calls")" 0
    t_expect "status ${row%%|*}: config bounded" "$(<"$STUB_DIR/timeout.calls")" "$T_BOUNDED_COMPOSE config --services"
done
t_conclude "$check"

check="setup_runningServicesReadFailsOrTimesOut_failsReadinessBeforeAnyRequest"
# STATUS|DETAIL: ps --services exits STATUS, 124 and 137 standing for a call its limit cut off;
# @RUN_DIR@ stands for the case's run directory. The failed read is never taken for a list of no
# running services.
for row in "124|timed out after 60 s (Docker did not answer)" "137|timed out after 60 s (Docker did not answer)" \
    "3|failed, exit 3 (see @RUN_DIR@/compose.log)"; do
    t_new_case
    t_ready_stack
    STUB_PS_STATUS="${row%%|*}"
    t_detail="${row#*|}"
    t_run_sub t_setup_facts
    t_expect "status ${row%%|*}: exit status" "$T_STATUS" 1
    t_expect_line "status ${row%%|*}: verdict" "$T_CASE_DIR/out" \
        "FAIL readiness: listing the running services of project [et-test] ${t_detail//@RUN_DIR@/$RUN_DIR}"
    t_expect_no_match "status ${row%%|*}: no missing services" "$T_CASE_DIR/out" 'services not running'
    t_expect "status ${row%%|*}: no request" "$(t_count "$STUB_DIR/http.calls")" 0
    t_expect_line "status ${row%%|*}: ps bounded" "$STUB_DIR/timeout.calls" "$T_BOUNDED_COMPOSE ps --status running --services"
done
t_conclude "$check"

check="setup_dbTypeReadFailsOrTimesOut_failsRuntimeFactsBeforeAnyFlagPut"
# STATUS|DETAIL: docker inspect of the db-adapter container exits STATUS, 124 and 137 standing for
# a call its limit cut off; @RUN_DIR@ stands for the case's run directory. Readiness has passed,
# and the run ends before the flag is read, run A PUTs it or loadgen is recreated. The failed read
# is never taken for an unset DB_TYPE.
for row in "124|timed out after 60 s (Docker did not answer)" "137|timed out after 60 s (Docker did not answer)" \
    "3|failed, exit 3 (see @RUN_DIR@/compose.log)"; do
    t_new_case
    t_ready_stack
    STUB_ENV_STATUS="${row%%|*}"
    STUB_ENV_SERVICE="db-adapter"
    t_detail="${row#*|}"
    t_run_sub t_setup_then_run_a
    t_expect "status ${row%%|*}: exit status" "$T_STATUS" 1
    t_expect_line "status ${row%%|*}: readiness" "$T_CASE_DIR/out" "PASS readiness"
    t_expect_line "status ${row%%|*}: verdict" "$T_CASE_DIR/out" \
        "FAIL runtime facts: reading DB_TYPE from the db-adapter container of project [et-test] ${t_detail//@RUN_DIR@/$RUN_DIR}"
    t_expect_no_match "status ${row%%|*}: no DB_TYPE value judged" "$T_CASE_DIR/out" 'DB_TYPE is \['
    t_expect_no_match "status ${row%%|*}: setup ended the run" "$T_CASE_DIR/out" '^LOADGEN_IMAGE='
    t_expect "status ${row%%|*}: only the readiness and target-check requests" "$(t_lines "$STUB_DIR/http.calls")" \
        "GET $BASE_URL/broker-service/readyz GET $BASE_URL/feature-flag-service/readyz $T_PROBES"
    # up.env records every up but the twin the restorability check creates and removes.
    t_expect "status ${row%%|*}: no recreate" "$(t_print_file "$STUB_DIR/up.env")" ""
    t_expect_line "status ${row%%|*}: inspect bounded" "$STUB_DIR/timeout.calls" \
        "-k 5 55 docker inspect --format {{json .Config.Env}} cid-db-adapter"
done
t_conclude "$check"

# t_setup_then_run_a_on_fake_clock: t_setup_then_run_a with SECONDS, the target check's clock,
# advanced by the sleep stub alone, so its deadline passes after a fixed number of reads.
t_setup_then_run_a_on_fake_clock() {
    unset SECONDS
    SECONDS=0
    t_setup_then_run_a
}

check="setup_baseUrlServedByOtherStack_failsTargetProjectBeforeAnyFlagReadOrRecreate"
# Two otherwise valid stacks: the base URL is served by another stack, whose reverse proxy logs
# the probes, while the named project's log never shows them. Over the 30 s deadline the log is
# read every 2 s, 15 times; then the run ends with readiness passed, before the runtime facts, the
# loadgen image, the flag read, run A's flag PUT and any recreate of loadgen.
t_new_case
t_ready_stack
STUB_SERVED_LOG="$STUB_DIR/other-proxy.log"
t_run_sub t_setup_then_run_a_on_fake_clock
t_expect "exit status" "$T_STATUS" 1
t_expect_line "readiness" "$T_CASE_DIR/out" "PASS readiness"
t_expect_line "verdict" "$T_CASE_DIR/out" \
    "FAIL target project: base url $BASE_URL is not served by the reverse-proxy of project [et-test]: its log shows no request carrying this run's probe within 30 s; give the --base-url and --project of one stack"
t_expect_no_match "no runtime facts" "$T_CASE_DIR/out" 'runtime facts'
t_expect_no_match "setup ended the run" "$T_CASE_DIR/out" '^LOADGEN_IMAGE='
t_expect "only the readiness and target-check requests" "$(t_lines "$STUB_DIR/http.calls")" \
    "GET $BASE_URL/broker-service/readyz GET $BASE_URL/feature-flag-service/readyz $T_PROBES"
t_expect "reverse-proxy log reads" "$(grep -cxF reverse-proxy "$STUB_DIR/docker.calls")" 15
t_expect "sleeps" "$(t_lines "$STUB_DIR/sleeps")" "2 2 2 2 2 2 2 2 2 2 2 2 2 2"
t_expect_no_match "no image resolved" "$STUB_DIR/timeout.calls" 'config --format json'
# up.env records every up but the twin the restorability check creates and removes.
t_expect "no recreate" "$(t_print_file "$STUB_DIR/up.env")" ""
t_conclude "$check"

check="setup_loadgenImage_pinsImageKeyOrComposeDefaultName"
# ROW|CONFIG|IMAGE: the resolved compose files CONFIG, whose loadgen image is IMAGE.
for row in "image key|{\"name\":\"et-test\",\"services\":{\"loadgen\":{\"image\":\"registry.invalid/easytrade/loadgen:latest\"}}}|registry.invalid/easytrade/loadgen:latest" \
    "build only|{\"name\":\"et-test\",\"services\":{\"loadgen\":{\"build\":{\"context\":\"src/loadgen\"}}}}|et-test-loadgen"; do
    IFS='|' read -r t_label t_config t_image <<<"$row"
    t_new_case
    t_ready_stack
    printf '%s\n' "$t_config" >"$STUB_DIR/config.json"
    # Added to the image t_ready_stack's loadgen container was created from, which the
    # restorability check reads first.
    printf '%s\n' "$t_image $T_IMAGE_ID" >>"$STUB_DIR/images"
    LOADGEN_IMAGE=""
    LOADGEN_IMAGE_ID=""
    t_run_sub t_setup_facts
    t_expect "$t_label: exit status" "$T_STATUS" 0
    t_expect_line "$t_label: verdict" "$T_CASE_DIR/out" "PASS loadgen image"
    t_expect_line "$t_label: image and id" "$T_CASE_DIR/out" \
        "INFO loadgen image $t_image, id $T_IMAGE_ID: every window recreates loadgen from it, without building or pulling"
    t_expect_line "$t_label: config bounded" "$STUB_DIR/timeout.calls" "$T_BOUNDED_COMPOSE config --format json"
    t_expect_line "$t_label: image read bounded" "$STUB_DIR/timeout.calls" "-k 5 55 docker image inspect --format {{.Id}} $t_image"
done
t_conclude "$check"

check="setup_loadgenImageUnavailable_failsBeforeAnyFlagPutOrRecreate"
# ROW|DETAIL: the stub answers of ROW make setup fail "loadgen image" with DETAIL, in which
# @RUN_DIR@ stands for the case's run directory. Run A would PUT the flag first, and the stub
# curl records that request whether or not it answers it.
for row in "image not built|docker image inspect of [et-test-loadgen] failed, exit 1 (see @RUN_DIR@/compose.log); build or pull that image before the run: every recreate of loadgen uses the local image, never building or pulling it" \
    "image read timed out|docker image inspect of [et-test-loadgen] timed out after 60 s (Docker did not answer)" \
    "config timed out|docker compose config --format json for project [et-test] timed out after 60 s (Docker did not answer)" \
    "no image name|docker compose config for project [et-test] names no image for loadgen" \
    "id not a digest|docker image inspect gave id [et-test-loadgen] for image [et-test-loadgen], expected sha256: and 64 hex digits"; do
    t_label="${row%%|*}"
    t_detail="${row#*|}"
    t_new_case
    t_ready_stack
    # A loadgen container at start makes the restorability check read that same image first
    # (loadgen-check-test.sh covers its refusals), so the image rows start without one.
    case "$t_label" in
        "image not built")
            : >"$STUB_DIR/images"
            rm -f "$STUB_DIR/env.loadgen"
            ;;
        "image read timed out")
            STUB_IMAGE_STATUS=124
            rm -f "$STUB_DIR/env.loadgen"
            ;;
        "config timed out") STUB_CONFIG_JSON_STATUS=137 ;;
        "no image name") printf '%s\n' '{"services":{"loadgen":{}}}' >"$STUB_DIR/config.json" ;;
        "id not a digest")
            printf '%s\n' "et-test-loadgen et-test-loadgen" >"$STUB_DIR/images"
            rm -f "$STUB_DIR/env.loadgen"
            ;;
    esac
    t_run_sub t_setup_then_run_a
    t_expect "$t_label: exit status" "$T_STATUS" 1
    t_expect_line "$t_label: verdict" "$T_CASE_DIR/out" "FAIL loadgen image: ${t_detail//@RUN_DIR@/$RUN_DIR}"
    t_expect_no_match "$t_label: setup ended the run" "$T_CASE_DIR/out" '^LOADGEN_IMAGE='
    t_expect_no_match "$t_label: no flag PUT" "$STUB_DIR/http.calls" '^PUT '
    # up.env records every up but the twin the restorability check creates and removes.
    t_expect "$t_label: no recreate" "$(t_print_file "$STUB_DIR/up.env")" ""
done
t_conclude "$check"

check="setFlag_responses_passesOnReadBackOrEndsRunWithFlagTouched"
t_new_case
t_respond PUT "$FLAG_URL" 200 '@flag'
t_respond GET "$FLAG_URL" 200 '@flag'
t_run_sub t_set_flag_touch "run B flag true" true
t_expect "read back" "$T_STATUS|$(<"$T_CASE_DIR/out")|$(<"$STUB_DIR/http.calls")" "0|PASS run B flag true
FLAG_TOUCHED=1|PUT $FLAG_URL {\"enabled\": true}
GET $FLAG_URL"
# LABEL;PUT_STATUS;PUT_FILTER;GET_FILTER;CALLS;REASON: the PUT answers PUT_STATUS with T_FLAG_OFF
# after PUT_FILTER, and the read-back, if any, T_FLAG_OFF after GET_FILTER, or a transport error
# for an empty GET_FILTER. set_flag makes CALLS requests and ends the run with REASON.
for row in 'PUT refused;500;{error: "internal"};.;1;PUT {"enabled": true} gave status 500' \
    'PUT gives the flag off;200;.;.enabled = true;1;PUT {"enabled": true} gave status 200 with enabled=false, expected true' \
    'PUT gives a quoted boolean;200;.enabled = "true";.enabled = true;1;PUT {"enabled": true} gave status 200 with a reply that is not the flag: enabled is not a boolean' \
    'read back differs;200;.enabled = true;.;2;read-back gave status 200 with enabled=false, expected true' \
    'read back quoted;200;.enabled = true;.enabled = "true";2;read-back gave status 200 with a reply that is not the flag: enabled is not a boolean' \
    'read back of another flag;200;.enabled = true;.enabled = true | .id = "db_not_responding";2;read-back gave status 200 with a reply that is not the flag: id is not portfolio-insights-enabled' \
    "read back unreachable;200;.enabled = true;;2;read-back gave transport error ($T_CURL_REFUSED)"; do
    IFS=';' read -r t_label t_put_status t_put_filter t_get_filter t_calls t_reason <<<"$row"
    t_new_case
    t_respond PUT "$FLAG_URL" "$t_put_status" "$(t_flag_body "$t_put_filter")"
    if [[ -n "$t_get_filter" ]]; then
        t_respond GET "$FLAG_URL" 200 "$(t_flag_body "$t_get_filter")"
    fi
    t_run_sub t_set_flag_touch "run B flag true" true
    t_expect "$t_label" "$T_STATUS|$(<"$T_CASE_DIR/out")|$(t_count "$STUB_DIR/http.calls")" \
        "1|FAIL run B flag true: $t_reason
FLAG_TOUCHED=1|$t_calls"
done
t_conclude "$check"

check="openWindow_recreatedWeights_passesOnlyTheRequestedWeight"
t_new_case
t_run_sub t_open_window_state "run B" B 3
t_expect "weight applied" "$T_STATUS|$(<"$T_CASE_DIR/out")|$(<"$STUB_DIR/up.env")" "0|PASS run B loadgen weight: 3
PASS run B loadgen image: $T_IMAGE_ID
WINDOW_OPEN=1 LOADGEN_TOUCHED=1 shell weight unset|PORTFOLIO_INSIGHTS_ALERT_WEIGHT=3"
t_expect_line "loadgen recreated alone, bounded, without building or pulling" "$STUB_DIR/timeout.calls" \
    "$T_BOUNDED_COMPOSE up -d --no-deps --force-recreate --no-build --pull never loadgen"
t_expect_line "recreated container's image read bounded" "$STUB_DIR/timeout.calls" \
    "-k 5 55 docker inspect --format {{.Image}} cid-loadgen"
t_new_case
STUB_LOADGEN_WEIGHT=1
t_run_sub t_open_window_state "run B" B 3
t_expect "weight overridden" "$T_STATUS|$(<"$T_CASE_DIR/out")" \
    "1|FAIL run B loadgen weight: the recreated container has PORTFOLIO_INSIGHTS_ALERT_WEIGHT [1], expected [3]
WINDOW_OPEN=1 LOADGEN_TOUCHED=1 shell weight unset"
t_new_case
STUB_UP_STATUS=1
t_run_sub t_open_window_state "run B" B 3
t_expect "recreate failed" "$T_STATUS|$(<"$T_CASE_DIR/out")" \
    "1|FAIL run B loadgen weight: recreating loadgen with weight 3 failed, exit 1 (see $RUN_DIR/compose.log)
WINDOW_OPEN=1 LOADGEN_TOUCHED=1 shell weight unset"
t_conclude "$check"

check="openWindow_callCutOffOrOtherImage_endsRunNamingTheCause"
# ROW|CHECK|DETAIL: the stub answers of ROW end open_window with FAIL "run B loadgen CHECK" and
# DETAIL, in which @RUN_DIR@ stands for the case's run directory. The window stays open and
# loadgen touched, so cleanup stops and restores it.
for row in "recreate timed out|weight|recreating loadgen with weight 3 timed out after 60 s (Docker did not answer)" \
    "weight read timed out|weight|reading the recreated loadgen's PORTFOLIO_INSIGHTS_ALERT_WEIGHT timed out after 60 s (Docker did not answer)" \
    "image read timed out|image|reading the recreated loadgen's image timed out after 60 s (Docker did not answer)" \
    "image unreadable|image|reading the recreated loadgen's image failed, exit 1 (see @RUN_DIR@/compose.log)" \
    "another image|image|the recreated container runs image [$T_OTHER_IMAGE_ID], expected [$T_IMAGE_ID] of et-test-loadgen as setup resolved it"; do
    IFS='|' read -r t_label t_check t_detail <<<"$row"
    t_new_case
    case "$t_label" in
        "recreate timed out") STUB_UP_STATUS=124 ;;
        "weight read timed out") STUB_ENV_STATUS=137 ;;
        "image read timed out") STUB_CONTAINER_IMAGE_STATUS=124 ;;
        "image unreadable") STUB_UP_IMAGE_ID="" ;;
        "another image") STUB_UP_IMAGE_ID="$T_OTHER_IMAGE_ID" ;;
    esac
    t_run_sub t_open_window_state "run B" B 3
    t_expect "$t_label: exit status" "$T_STATUS" 1
    t_expect_line "$t_label: verdict" "$T_CASE_DIR/out" "FAIL run B loadgen $t_check: ${t_detail//@RUN_DIR@/$RUN_DIR}"
    t_expect_line "$t_label: window left for cleanup" "$T_CASE_DIR/out" \
        "WINDOW_OPEN=1 LOADGEN_TOUCHED=1 shell weight unset"
    t_expect_no_match "$t_label: no image pass" "$T_CASE_DIR/out" '^PASS run B loadgen image'
done
t_conclude "$check"

check="windowStarted_loadgenLogs_succeedsOnFirstRunningVisit"
t_new_case
t_visit_line v1 "Setting up page for user [pi-user|10.0.0.1]" long_sell_success >"$STUB_DIR/loadgen.log"
set +e
window_started
status=$?
set -e
t_expect "no visit yet" "$status|$POLL_DETAIL" "1|no line contains [Running visit [] since $WINDOW_START"
t_new_case
{
    t_visit_line v1 "Running visit [long_sell_success]" long_sell_success
    t_visit_line v2 "Running visit [deposit_and_buy_success]" deposit_and_buy_success
} >"$STUB_DIR/loadgen.log"
set +e
window_started
status=$?
set -e
t_expect "first visit" "$status|$STARTED_DETAIL" "0|first visit [long_sell_success]"
t_conclude "$check"

check="breakdownSince_statsLines_savesBreakdownAndItsLineOrWaits"
t_new_case
{
    t_visit_line v1 "Running visit [deposit_and_buy_success]" deposit_and_buy_success
    t_stats_line "$J_LAST"
} >"$STUB_DIR/loadgen.log"
t_stats_line "$J_LAST" >"$T_CASE_DIR/expected.line"
set +e
breakdown_since "2026-01-01T00:35:00Z" "$RUN_DIR/breakdown-B.json"
status=$?
set -e
t_expect "stats line" "$status|$(<"$RUN_DIR/breakdown-B.json")" "0|$J_LAST"
t_expect "stats line file" "$(<"$RUN_DIR/breakdown-B.line")" "$(<"$T_CASE_DIR/expected.line")"
t_new_case
t_visit_line v1 "Running visit [deposit_and_buy_success]" deposit_and_buy_success >"$STUB_DIR/loadgen.log"
set +e
breakdown_since "2026-01-01T00:35:00Z" "$RUN_DIR/breakdown-B.json"
status=$?
set -e
saved="none"
if [[ -e "$RUN_DIR/breakdown-B.json" ]]; then
    saved="written"
fi
t_expect "no stats line" "$status|$POLL_DETAIL|$saved" \
    "1|no cumulative stats line stamped at or after 2026-01-01T00:35:00Z|none"
t_conclude "$check"

RUN_A_JSON='{"deposit_and_buy_success":{"total":2,"avgDurationMs":1,"failRate":0},"deposit_and_long_buy_success":{"total":1,"avgDurationMs":1,"failRate":0},"long_sell_success":{"total":1,"avgDurationMs":1,"failRate":0},"sell_and_withdraw_success":{"total":1,"avgDurationMs":1,"failRate":0},"order_credit_card":{"total":1,"avgDurationMs":1,"failRate":0}}'
RUN_A_VISIT_JSON='{"deposit_and_buy_success":{"total":2,"avgDurationMs":1,"failRate":0},"deposit_and_long_buy_success":{"total":1,"avgDurationMs":1,"failRate":0},"long_sell_success":{"total":1,"avgDurationMs":1,"failRate":0},"sell_and_withdraw_success":{"total":1,"avgDurationMs":1,"failRate":0},"order_credit_card":{"total":1,"avgDurationMs":1,"failRate":0},"portfolio_insights_alert":{"total":1,"avgDurationMs":1,"failRate":0}}'

# t_run_a_stack JSON: the stub answers of run A: the flag set off, and loadgen logging a first visit
# and then a cumulative breakdown JSON, or no visit for an empty JSON.
t_run_a_stack() {
    MINUTES=1
    t_respond PUT "$FLAG_URL" 200 '@flag'
    t_respond GET "$FLAG_URL" 200 '@flag'
    if [[ -n "$1" ]]; then
        {
            t_visit_line v1 "Running visit [deposit_and_buy_success]" deposit_and_buy_success
            t_stats_line "$1"
        } >"$STUB_DIR/loadgen.log"
    fi
}

check="runA_breakdowns_checksExistingFamiliesAndNoVisitAtWeightZero"
t_new_case
t_run_a_stack "$RUN_A_JSON"
t_run_sub run_a
t_expect "visit absent: exit status" "$T_STATUS" 0
t_expect_no_match "visit absent: no failure" "$T_CASE_DIR/out" '^FAIL '
for family in $EXISTING_FAMILIES; do
    t_expect_match "visit absent: family $family" "$T_CASE_DIR/out" "^PASS run A family $family: "
done
t_expect_line "visit absent: verdict" "$T_CASE_DIR/out" "PASS run A no $VISIT"
t_new_case
t_run_a_stack "$RUN_A_VISIT_JSON"
t_run_sub run_a
t_expect "visit drawn: exit status" "$T_STATUS" 0
t_expect_line "visit drawn: verdict" "$T_CASE_DIR/out" "FAIL run A no $VISIT: entries [$VISIT] at weight 0"
t_new_case
t_run_a_stack ""
t_run_sub run_a
t_expect "never started: exit status" "$T_STATUS" 0
t_expect_match "never started: verdict" "$T_CASE_DIR/out" '^FAIL run A started: deadline 10 s expired; '
t_expect_no_match "never started: no family check" "$T_CASE_DIR/out" '^(PASS|FAIL) run A family '
t_expect_line "never started: loadgen stopped" "$T_CASE_DIR/out" "PASS run A loadgen stopped"
t_conclude "$check"

# ---------------------------------------------------------------------------------------------
# Visits in flight and run B's outcome lines

OPEN1="$(t_visit_line v1 "Opening portfolio insights page")"
OPEN2="$(t_visit_line v2 "Opening portfolio insights page")"

check="createsInFlight_visitLogs_countsVisitsOpenedWithoutCreateOutcome"
t_new_case
# t_expect_in_flight ROW EXPECTED [MESSAGE...]: creates_in_flight prints EXPECTED over visit v1
# opening the page and then logging each MESSAGE.
t_expect_in_flight() {
    local row="$1" expected="$2" message
    shift 2
    printf '%s\n' "$OPEN1" >"$T_CASE_DIR/flight.log"
    for message in "$@"; do
        t_visit_line v1 "$message" >>"$T_CASE_DIR/flight.log"
    done
    t_expect "$row" "$(creates_in_flight "$T_CASE_DIR/flight.log")" "$expected"
}
t_expect_in_flight "page opened, no outcome" 1
t_expect_in_flight "created" 0 "Created alert [$ID1] threshold [1000000.12345671]"
t_expect_in_flight "unconfirmed" 0 "Create unconfirmed threshold [1000000.12345671], outcome unknown"
t_expect_in_flight "no instrument options" 0 "Alert instrument options did not load, no alert created"
t_expect_in_flight "visit error" 0 "Worker had error when running visit: [Error: x]"
{
    printf '%s\n%s\n' "$OPEN1" "$OPEN2"
    t_visit_line v1 "Created alert [$ID1] threshold [1000000.12345671]"
} >"$T_CASE_DIR/two.log"
t_expect "one of two visits open" "$(creates_in_flight "$T_CASE_DIR/two.log")" 1
t_visit_line v3 "Opening portfolio insights page" deposit_and_buy_success >"$T_CASE_DIR/other.log"
t_expect "another visit's line" "$(creates_in_flight "$T_CASE_DIR/other.log")" 0
: >"$T_CASE_DIR/empty.log"
t_expect "empty log" "$(creates_in_flight "$T_CASE_DIR/empty.log")" 0
t_conclude "$check"

check="auditOwnedIds_outcomeLines_failsOutcomesCheck"
# The unknown outcome closes its visit, so the drain reaches Q; the alert left in place stays
# unresolved, so the drain stops loadgen at its deadline. Either way the final output holds the
# outcome line.
for row in "outcome unknown" "left in place"; do
    t_new_case
    {
        t_resolved_visit v1 "$ID1"
        printf '%s\n' "$OPEN2"
        if [[ "$row" == "outcome unknown" ]]; then
            t_visit_line v2 "Create unconfirmed threshold [1000000.12345672], outcome unknown"
        else
            t_visit_line v2 "Created alert [$ID2] threshold [1000000.12345672]"
            t_visit_line v2 "Alert [$ID2] left in place: 500"
        fi
    } >"$STUB_DIR/loadgen.log"
    t_run_sub audit_owned_ids
    t_expect "$row exit status" "$T_STATUS" 0
    t_expect_line "$row" "$T_CASE_DIR/out" \
        "FAIL owned-id outcomes: 1 lines report an alert left in place or an unknown outcome since $WINDOW_START"
done
t_conclude "$check"

# ---------------------------------------------------------------------------------------------
# Table and end of run

check="tableRows_breakdowns_printsOneRowPerVisitNameAndUncheckedFamily"
t_new_case
printf '%s\n' '{"long_sell_error":{"total":2,"avgDurationMs":1,"failRate":0.5},"deposit_and_buy_success":{"total":3,"avgDurationMs":1,"failRate":0}}' \
    >"$RUN_DIR/breakdown-A.json"
echo "1 long_sell_error" >"$RUN_DIR/errors-A"
record_verdict A long_sell PASS
record_verdict A deposit_and_buy PASS
record_verdict A deposit_and_buy FAIL
t_expect "run A" "$(table_rows A)" "| A | long_sell | long_sell_error | 2 | 0.5 | 1 | 1 | PASS |
| A | deposit_and_buy | deposit_and_buy_success | 3 | 0 | 3 | 0 | FAIL |
| A | deposit_and_long_buy | - | 0 | - | 0 | 0 | not checked |
| A | sell_and_withdraw | - | 0 | - | 0 | 0 | not checked |
| A | order_credit_card | - | 0 | - | 0 | 0 | not checked |"
printf '%s\n' "{\"$VISIT\":{\"total\":1,\"avgDurationMs\":1,\"failRate\":0}}" >"$RUN_DIR/breakdown-B.json"
rows="$(table_rows B)"
t_expect "run B without error counts" "${rows%%$'\n'*}" "| B | $VISIT | $VISIT | 1 | 0 | 1 | ? | not checked |"
t_expect "no breakdown" "$(table_rows B-flag-off)" "| B-flag-off | - | - | - | - | - | - | no breakdown |"
t_conclude "$check"

check="writeTable_outFile_writesTableOrFailsTableCheck"
t_new_case
printf '%s\n' "$RUN_A_JSON" >"$RUN_DIR/breakdown-A.json"
write_table >"$T_CASE_DIR/out"
t_expect "written" "$(<"$T_CASE_DIR/out")" "PASS table: $OUT_FILE"
t_expect_line "title" "$OUT_FILE" "# Loadgen live run"
t_expect_line "settings" "$OUT_FILE" \
    "Project \`et-test\`, db type postgres, weight 1, runs of 35 minutes, started 2026-01-01T00:00:00Z."
t_expect_line "header" "$OUT_FILE" "| run | family | visit name | total | failRate | completions | error lines | verdict |"
t_expect_line "run A row" "$OUT_FILE" "| A | order_credit_card | order_credit_card | 1 | 0 | 1 | ? | not checked |"
t_expect_line "run B row" "$OUT_FILE" "| B | - | - | - | - | - | - | no breakdown |"
t_expect "temporary file renamed" "$(compgen -G "$OUT_FILE.*" || true)" ""
printf -v t_mode '%o' $((0666 & ~$(umask)))
t_expect "mode of a plain redirection" "$(stat -c '%a' "$OUT_FILE")" "$t_mode"
t_new_case
OUT_FILE="$T_CASE_DIR/absent/table.md"
write_table >"$T_CASE_DIR/out" 2>"$T_CASE_DIR/err"
t_expect "directory missing" "$(<"$T_CASE_DIR/out")" \
    "FAIL table: could not write $OUT_FILE (see $RUN_DIR/table-error.log)"
t_conclude "$check"

# t_with_fault FAULT COMMAND [ARGS...]: COMMAND with FAULT injected, failing one call as an I/O
# error would. Run it in a subshell, so that only the subshell gets the stub. FAULT is one of:
#   none            nothing injected;
#   verdicts-read   awk fails reading the verdicts file;
#   errors-read     awk fails reading run A's error counts;
#   breakdown-read  cat fails reading run A's breakdown;
#   full-disk       COMMAND writes to /dev/full, where every write fails;
#   copy            cat, copying the generated rows into the report, writes run A's rows and then
#                   fails, as a write to a full disk does;
#   mode            chmod fails setting the report's mode;
#   rename          mv fails publishing the report, as in a read-only directory;
#   rename-remove   mv fails publishing the report, and rm then fails removing it.
t_with_fault() {
    local fault="$1"
    shift
    case "$fault" in
        verdicts-read | errors-read)
            T_FAULT_FILE="$RUN_DIR/verdicts"
            if [[ "$fault" == "errors-read" ]]; then
                T_FAULT_FILE="$RUN_DIR/errors-A"
            fi
            # shellcheck disable=SC2329 # Invoked by the command under test.
            awk() {
                if [[ "${*: -1}" == "$T_FAULT_FILE" ]]; then
                    echo "awk: read error (Input/output error)" >&2
                    return 2
                fi
                command awk "$@"
            }
            ;;
        breakdown-read)
            # shellcheck disable=SC2329 # Invoked by the command under test.
            cat() {
                if [[ "${1:-}" == "$RUN_DIR/breakdown-A.json" ]]; then
                    echo "cat: $1: Input/output error" >&2
                    return 1
                fi
                command cat "$@"
            }
            ;;
        full-disk)
            "$@" >/dev/full
            return
            ;;
        copy)
            # shellcheck disable=SC2329 # Invoked by the command under test.
            cat() {
                if [[ "${1:-}" == "$RUN_DIR/table-A.rows" ]]; then
                    command cat "$1"
                    echo "cat: write error: No space left on device" >&2
                    return 1
                fi
                command cat "$@"
            }
            ;;
        mode)
            # shellcheck disable=SC2329 # Invoked by the command under test.
            chmod() {
                echo "chmod: changing permissions: Operation not permitted" >&2
                return 1
            }
            ;;
        rename | rename-remove)
            # shellcheck disable=SC2329 # Invoked by the command under test.
            mv() {
                echo "mv: cannot move to the table: Permission denied" >&2
                return 1
            }
            if [[ "$fault" == "rename-remove" ]]; then
                # shellcheck disable=SC2329 # Invoked by the command under test.
                rm() {
                    echo "rm: cannot remove: Permission denied" >&2
                    return 1
                }
            fi
            ;;
    esac
    "$@"
}

# t_write_table_failed: write_table, then the failed count it leaves.
t_write_table_failed() {
    write_table
    echo "failed=$failed"
}

check="verdictOf_verdictsFile_printsNotCheckedOrFailsWhenUnreadable"
# ROW:VERDICTS:FAULT:STATUS:OUTPUT. A family without a verdict is "not checked"; a verdicts file
# that is missing, a directory, which awk would skip with status 0, or unreadable fails the
# lookup.
for row in "no verdict of the family:file:none:0:not checked" "verdicts missing:missing:none:1:" \
    "verdicts a directory:directory:none:1:" "verdicts unreadable:file:verdicts-read:1:"; do
    IFS=: read -r t_label t_verdicts t_fault t_status t_output <<<"$row"
    t_new_case
    record_verdict A long_sell PASS
    case "$t_verdicts" in
        missing) rm -f "$RUN_DIR/verdicts" ;;
        directory) rm -f "$RUN_DIR/verdicts" && mkdir "$RUN_DIR/verdicts" ;;
    esac
    t_run_sub t_with_fault "$t_fault" verdict_of A deposit_and_buy
    t_expect "$t_label" "$T_STATUS|$(<"$T_CASE_DIR/out")" "$t_status|$t_output"
done
t_conclude "$check"

check="tableRows_failedStep_failsWithoutRows"
# ROW;FAULT: each row fails one step of run A's rows: jq on a breakdown that does not parse or a
# total it cannot multiply, reading the breakdown, the error counts or the verdicts, and writing
# a row. Before, the jq rows printed every family as missing and returned 0.
for row in "breakdown does not parse;none" "total is null;none" "breakdown not read;breakdown-read" \
    "error counts not read;errors-read" "verdicts missing;none" "verdicts unreadable;verdicts-read" \
    "row not written;full-disk"; do
    IFS=';' read -r t_label t_fault <<<"$row"
    t_new_case
    printf '%s\n' "$RUN_A_JSON" >"$RUN_DIR/breakdown-A.json"
    case "$t_label" in
        "breakdown does not parse") printf '%s\n' '{"long_sell_error":' >"$RUN_DIR/breakdown-A.json" ;;
        "total is null")
            printf '%s\n' '{"long_sell_error":{"total":null,"avgDurationMs":1,"failRate":0}}' \
                >"$RUN_DIR/breakdown-A.json"
            ;;
        "error counts not read") echo "1 order_credit_card" >"$RUN_DIR/errors-A" ;;
        "verdicts missing") rm -f "$RUN_DIR/verdicts" ;;
    esac
    t_run_sub t_with_fault "$t_fault" table_rows A
    t_expect "$t_label" "$T_STATUS|$(<"$T_CASE_DIR/out")" "1|"
done
t_conclude "$check"

check="writeTable_failedStep_failsTableCheckAndLeavesOutFileAsItWas"
# ROW;BEFORE;FAULT;LOG: BEFORE is what OUT_FILE is when write_table starts (absent, an earlier
# table, or a directory holding one), and must still be after it; LOG is a line the step that
# failed leaves in table-error.log. Only a temporary file rm could not remove may stay beside
# OUT_FILE, and the verdict then names it.
for row in "rows not generated;absent;none;^jq: " \
    "verdict not read;file;none;^verdict_of: .* is not a regular file$" \
    "mode not set;absent;mode;^chmod: " \
    "write fails mid-table;absent;copy;^cat: write error" \
    "out file is a directory;directory;none;^mv: " \
    "rename refused;file;rename;^mv: cannot move" \
    "partial file not removed;file;rename-remove;^rm: cannot remove"; do
    IFS=';' read -r t_label t_before t_fault t_log <<<"$row"
    t_new_case
    printf '%s\n' "$RUN_A_JSON" >"$RUN_DIR/breakdown-A.json"
    case "$t_label" in
        "rows not generated") printf '%s\n' '{"long_sell_error":' >"$RUN_DIR/breakdown-B.json" ;;
        "verdict not read") rm -f "$RUN_DIR/verdicts" ;;
        "out file is a directory") OUT_FILE="$T_CASE_DIR/table.md" ;;
    esac
    case "$t_before" in
        file) echo "earlier table" >"$OUT_FILE" ;;
        directory) mkdir "$OUT_FILE" && echo "earlier table" >"$OUT_FILE/kept.md" ;;
    esac
    t_run_sub t_with_fault "$t_fault" t_write_table_failed
    t_left="$(compgen -G "$OUT_FILE.*" || true)"
    t_left_expected=""
    case "$t_label" in
        "rows not generated") t_reason="could not generate the rows of run B" ;;
        "verdict not read") t_reason="could not generate the rows of run A" ;;
        "mode not set" | "write fails mid-table") t_reason="could not write $OUT_FILE" ;;
        "out file is a directory" | "rename refused") t_reason="could not publish $OUT_FILE" ;;
        "partial file not removed")
            t_left_expected="$t_left"
            t_reason="could not publish $OUT_FILE; partial file $t_left not removed"
            t_expect "$t_label: one partial file" \
                "$([[ "$t_left" == "$OUT_FILE".* && "$t_left" != *$'\n'* ]] && echo one)" one
            ;;
    esac
    t_expect "$t_label: verdict" "$T_STATUS|$(<"$T_CASE_DIR/out")" \
        "0|FAIL table: $t_reason (see $RUN_DIR/table-error.log)
failed=1"
    if [[ -d "$OUT_FILE" ]]; then
        t_after="directory $(compgen -G "$OUT_FILE/*" || true) $(<"$OUT_FILE/kept.md")"
        t_expected="directory $OUT_FILE/kept.md earlier table"
    elif [[ -f "$OUT_FILE" ]]; then
        t_after="file $(<"$OUT_FILE")"
        t_expected="file earlier table"
    else
        t_after="absent"
        t_expected="absent"
    fi
    t_expect "$t_label: out file" "$t_after" "$t_expected"
    t_expect "$t_label: partial file" "$t_left" "$t_left_expected"
    t_expect_match "$t_label: error log" "$RUN_DIR/table-error.log" "$t_log"
done
t_conclude "$check"

check="finishRun_endOfRun_writesTableAndRestoresFlagOrEndsRun"
t_new_case
FLAG_INITIAL="true"
t_respond PUT "$FLAG_URL" 200 '@flag'
t_respond GET "$FLAG_URL" 200 '@flag'
t_run_sub finish_run
t_expect "restored: exit status" "$T_STATUS" 0
t_expect_line "restored: table" "$T_CASE_DIR/out" "PASS table: $OUT_FILE"
t_expect_line "restored: flag" "$T_CASE_DIR/out" "PASS flag restored"
t_new_case
FLAG_INITIAL="true"
t_respond PUT "$FLAG_URL" 500 '{"error":"internal"}'
t_run_sub finish_run
t_expect "restore refused: exit status" "$T_STATUS" 1
t_expect_line "restore refused: verdict" "$T_CASE_DIR/out" \
    "FAIL flag restored: PUT {\"enabled\": true} gave status 500"
t_conclude "$check"

# t_finish_through_cleanup: finish_run, ended through the script's EXIT trap as a run ends.
t_finish_through_cleanup() {
    trap cleanup EXIT
    finish_run
}

check="finishRun_tableNotGenerated_failsTableAndExitsOne"
t_new_case
FLAG_INITIAL="true"
printf '%s\n' '{"long_sell_error":' >"$RUN_DIR/breakdown-B.json"
t_respond PUT "$FLAG_URL" 200 '@flag'
t_respond GET "$FLAG_URL" 200 '@flag'
t_run_sub t_finish_through_cleanup
t_expect "exit status" "$T_STATUS" 1
t_expect_line "table verdict" "$T_CASE_DIR/out" \
    "FAIL table: could not generate the rows of run B (see $RUN_DIR/table-error.log)"
t_expect_line "flag still restored" "$T_CASE_DIR/out" "PASS flag restored"
t_expect_line "summary" "$T_CASE_DIR/out" "SUMMARY 2 passed, 1 failed"
t_expect "no table" "$([[ -e "$OUT_FILE" ]] && echo present || echo absent)" "absent"
t_conclude "$check"

# ---------------------------------------------------------------------------------------------
# Cleanup

# t_remaining_owned_with_wc OUTPUT STATUS: remaining_owned with a wc that prints OUTPUT and
# returns STATUS, as a full disk or a broken tool would leave it. Run it in a subshell, so that
# only the subshell gets the stub.
t_remaining_owned_with_wc() {
    local output="$1" status="$2"
    # shellcheck disable=SC2329 # Invoked by remaining_owned.
    wc() {
        printf '%s' "$output"
        return "$status"
    }
    remaining_owned
}

check="remainingOwned_ledgerSteps_printsCountOrFailsWithoutOne"
# ROW|STATUS|OUTPUT: the lists of the run directory, or the wc, of ROW, and the status and output
# of remaining_owned. A list it cannot read or write and a count it cannot take each fail it with
# no number, so an unread owned list never passes for an empty one.
for row in "nothing owned|0|0" "one deleted, one owned twice|0|1" "all deleted|0|0" \
    "owned list a directory|1|" "deleted list a directory|1|" "sorted owned list not writable|1|" \
    "sorted deleted list not writable|1|" "to-delete not writable|1|" "count fails|1|" \
    "count not a number|1|"; do
    IFS='|' read -r t_label t_status t_output <<<"$row"
    t_new_case
    case "$t_label" in
        "one deleted, one owned twice")
            printf '%s\n' "$ID2" "$ID1" "$ID2" >"$RUN_DIR/owned"
            printf '%s\n' "$ID1" >"$RUN_DIR/deleted"
            ;;
        "all deleted")
            printf '%s\n' "$ID1" >"$RUN_DIR/owned"
            printf '%s\n' "$ID1" >"$RUN_DIR/deleted"
            ;;
        "owned list a directory") rm -f "$RUN_DIR/owned" && mkdir "$RUN_DIR/owned" ;;
        "deleted list a directory") rm -f "$RUN_DIR/deleted" && mkdir "$RUN_DIR/deleted" ;;
        "sorted owned list not writable") mkdir "$RUN_DIR/owned.sorted" ;;
        "sorted deleted list not writable") mkdir "$RUN_DIR/deleted.sorted" ;;
        "to-delete not writable") mkdir "$RUN_DIR/to-delete" ;;
    esac
    case "$t_label" in
        "count fails") t_run_sub t_remaining_owned_with_wc "" 1 ;;
        "count not a number") t_run_sub t_remaining_owned_with_wc "lines: 1" 0 ;;
        *) t_run_sub remaining_owned ;;
    esac
    t_expect "$t_label: status and output" "$T_STATUS|$(<"$T_CASE_DIR/out")" "$t_status|$t_output"
    if [[ "$t_label" == "one deleted, one owned twice" ]]; then
        t_expect "$t_label: to-delete" "$(t_lines "$RUN_DIR/to-delete")" "$ID2"
    fi
done
t_conclude "$check"

check="deleteRemaining_statuses_deletes204And404AndLeavesOthers"
t_new_case
printf '%s\n' "$ID1" "$ID2" "$ID3" "$ID4" "$ID5" >"$RUN_DIR/to-delete"
t_respond DELETE "$ALERTS_URL/$ID1" 204
t_respond DELETE "$ALERTS_URL/$ID2" 404 '{"error":"not_found"}'
t_respond DELETE "$ALERTS_URL/$ID3" 500 '{"error":"internal"}'
t_respond DELETE "$ALERTS_URL/$ID5" 403 '{"error":"feature_disabled"}'
delete_remaining 5 >"$T_CASE_DIR/out"
t_expect "deleted and left" "$(t_lines "$RUN_DIR/deleted")|$CLEANUP_LEFT" "$ID1 $ID2|3"
t_expect "left lines" "$(<"$T_CASE_DIR/out")" "INFO cleanup left alert $ID3: status 500
INFO cleanup left alert $ID4: transport error ($T_CURL_REFUSED)
INFO cleanup left alert $ID5: status 403"
t_conclude "$check"

check="deleteRemaining_consecutiveTransportErrors_stopsAttemptingAtLimit"
# Each id that meets only transport errors gets three attempts two seconds apart, so five such
# ids make 15 requests and 10 waits.
t_new_case
t_ids 1 7 >"$RUN_DIR/to-delete"
delete_remaining 7 >"$T_CASE_DIR/out"
t_expect "seven transport errors" "$(t_count "$STUB_DIR/http.calls")|$CLEANUP_LEFT" "15|7"
t_expect "waits" "$(t_lines "$STUB_DIR/sleeps")" "2 2 2 2 2 2 2 2 2 2"
for t_n in 6 7; do
    printf -v t_line 'INFO cleanup left alert %08x-0000-4000-8000-%012x: not attempted after 5 transport errors in a row' \
        "$t_n" "$t_n"
    t_expect_line "alert $t_n not attempted" "$T_CASE_DIR/out" "$t_line"
done
t_new_case
t_ids 1 14 >"$RUN_DIR/to-delete"
t_respond DELETE "$ALERTS_URL/$ID5" 204
t_respond DELETE "$ALERTS_URL/$(t_ids 10 10)" 500 '{"error":"internal"}'
delete_remaining 14 >"$T_CASE_DIR/out"
t_expect "four errors, a 204, four errors, a 500, four errors" \
    "$(t_count "$STUB_DIR/http.calls")|$CLEANUP_LEFT" "38|13"
t_conclude "$check"

check="deleteRemaining_transportErrorThenAnswer_retriesUntilAnsweredWithinAttempts"
# ROW:ERRORS:STATUS:CALLS:WAITS:LEFT: ERRORS transport errors come before the answer STATUS. A
# transport error is retried two seconds later, up to three attempts; any answer is final.
for row in "one error then 204:1:204:2:2:0" "two errors then 404:2:404:3:2 2:0" \
    "one error then 500:1:500:2:2:1" "500 at once:0:500:1::1" "errors on every attempt:3:204:3:2 2:1"; do
    IFS=: read -r t_label t_errors t_status t_calls t_waits t_left <<<"$row"
    t_new_case
    printf '%s\n' "$ID1" >"$RUN_DIR/to-delete"
    t_respond_transient DELETE "$ALERTS_URL/$ID1" "$t_errors"
    t_respond DELETE "$ALERTS_URL/$ID1" "$t_status" '{}'
    delete_remaining 1 >"$T_CASE_DIR/out"
    t_expect "$t_label: requests, waits, left" \
        "$(t_count "$STUB_DIR/http.calls")|$(t_lines "$STUB_DIR/sleeps")|$CLEANUP_LEFT" \
        "$t_calls|$t_waits|$t_left"
    case "$t_label" in
        "one error then 500" | "500 at once") t_expected="INFO cleanup left alert $ID1: status 500" ;;
        "errors on every attempt") t_expected="INFO cleanup left alert $ID1: transport error ($T_CURL_REFUSED)" ;;
        *) t_expected="" ;;
    esac
    t_expect "$t_label: output" "$(<"$T_CASE_DIR/out")" "$t_expected"
    if [[ "$t_left" == "0" ]]; then
        t_expect "$t_label: deleted" "$(t_lines "$RUN_DIR/deleted")" "$ID1"
    else
        t_expect "$t_label: deleted" "$(t_lines "$RUN_DIR/deleted")" ""
    fi
done
t_conclude "$check"

check="deleteRemaining_nonCanonicalLines_refusesThemWithoutRequest"
# Only an edited run directory can hold such lines; none may reach a URL.
t_new_case
printf '%s\n' "$ID1" "$T_DASHES" "../../feature-flag-service/v1/flags/$FLAG_ID" \
    "ABCDEF01-0000-4000-8000-000000000001" "" "$ID2" >"$RUN_DIR/to-delete"
t_respond DELETE "$ALERTS_URL/$ID1" 204
t_respond DELETE "$ALERTS_URL/$ID2" 404 '{"error":"not_found"}'
delete_remaining 6 >"$T_CASE_DIR/out"
t_expect "requests" "$(<"$STUB_DIR/http.calls")" "DELETE $ALERTS_URL/$ID1
DELETE $ALERTS_URL/$ID2"
t_expect "deleted, left, refused" "$(t_lines "$RUN_DIR/deleted")|$CLEANUP_LEFT|$CLEANUP_REFUSED" \
    "$ID1 $ID2|4|4"
for t_n in 2 3 4 5; do
    t_expect_line "line $t_n refused" "$T_CASE_DIR/out" \
        "INFO cleanup refused line $t_n of $RUN_DIR/to-delete: not a canonical alert id, never sent"
done
t_conclude "$check"

check="deleteRemaining_receiptNotRecorded_countsGoneIdAsLeft"
# The deleted list takes no line, here because it is a directory: an id a 204 or a 404 shows gone
# still counts as left, so the check fails and a resume sends its DELETE again.
t_new_case
rm -f "$RUN_DIR/deleted"
mkdir "$RUN_DIR/deleted"
printf '%s\n' "$ID1" "$ID2" >"$RUN_DIR/to-delete"
t_respond DELETE "$ALERTS_URL/$ID1" 204
t_respond DELETE "$ALERTS_URL/$ID2" 404 '{"error":"not_found"}'
delete_remaining 2 >"$T_CASE_DIR/out" 2>"$T_CASE_DIR/err"
t_expect "requests and left" "$(t_count "$STUB_DIR/http.calls")|$CLEANUP_LEFT|$CLEANUP_REFUSED" "2|2|0"
t_expect "left lines" "$(<"$T_CASE_DIR/out")" "INFO cleanup left alert $ID1: gone (status 204), but $RUN_DIR/deleted could not record it; a resume DELETEs it again
INFO cleanup left alert $ID2: gone (status 404), but $RUN_DIR/deleted could not record it; a resume DELETEs it again"
t_conclude "$check"

check="deleteRemaining_toDeleteNotReadToItsEnd_countsUnreadIdsAsLeft"
# ROW|REQUESTS|READ: remaining_owned counted 3 ids, but the read of to-delete fails at once, here
# because it is a directory, or ends after READ lines; every id it never reached counts as left.
for row in "to-delete unreadable|0|0" "to-delete ends after one id|1|1"; do
    IFS='|' read -r t_label t_calls t_read <<<"$row"
    t_new_case
    case "$t_label" in
        "to-delete unreadable") mkdir "$RUN_DIR/to-delete" ;;
        *) printf '%s\n' "$ID1" >"$RUN_DIR/to-delete" ;;
    esac
    t_respond DELETE "$ALERTS_URL/$ID1" 204
    delete_remaining 3 >"$T_CASE_DIR/out" 2>"$T_CASE_DIR/err"
    t_expect "$t_label: requests and left" "$(t_count "$STUB_DIR/http.calls")|$CLEANUP_LEFT" \
        "$t_calls|$((3 - t_read))"
    t_expect_line "$t_label: left line" "$T_CASE_DIR/out" \
        "INFO cleanup left $((3 - t_read)) owned alerts: $RUN_DIR/to-delete could not be read past line $t_read"
done
t_conclude "$check"

check="cleanup_flagOffWithOwnedAlerts_enablesFlagToDeleteThenRestoresIt"
t_new_case
FLAG_INITIAL="false"
printf '%s\n' "$ID1" >"$RUN_DIR/owned"
t_respond GET "$FLAG_URL" 200 '@flag'
t_respond PUT "$FLAG_URL" 200 '@flag'
t_respond DELETE "$ALERTS_URL/$ID1" 204
t_run_sub t_exit_through_cleanup 0
t_expect "requests" "$(<"$STUB_DIR/http.calls")" "GET $FLAG_URL
PUT $FLAG_URL {\"enabled\": true}
GET $FLAG_URL
DELETE $ALERTS_URL/$ID1
PUT $FLAG_URL {\"enabled\": false}
GET $FLAG_URL"
t_expect "exit status" "$T_STATUS" 0
t_expect_line "switched on" "$T_CASE_DIR/out" \
    "INFO cleanup: flag $FLAG_ID switched on to delete 1 owned alerts (status 200)"
t_expect_line "restored" "$T_CASE_DIR/out" "INFO cleanup: flag $FLAG_ID restored to enabled=false"
t_expect_line "cleanup verdict" "$T_CASE_DIR/out" "PASS cleanup"
t_conclude "$check"

check="cleanup_preDeleteFlagReplies_switchesFlagOnOnlyWhenTheFlagReadsOff"
# LABEL;GET_FILTER;PUT_FILTER;STATUS;METHODS;LINE: with one owned alert, the flag read answers
# T_FLAG_OFF after GET_FILTER and every PUT T_FLAG_OFF after PUT_FILTER. Cleanup exits STATUS
# after requests of METHODS in order, and reports INFO "cleanup: flag portfolio-insights-enabled
# LINE".
for row in 'quoted enabled;.enabled = "false";.;0;GET DELETE;not read before deleting 1 owned alerts: GET portfolio-insights-enabled gave status 200 with a reply that is not the flag: enabled is not a boolean' \
    'another flag;.id = "db_not_responding";.;0;GET DELETE;not read before deleting 1 owned alerts: GET portfolio-insights-enabled gave status 200 with a reply that is not the flag: id is not portfolio-insights-enabled' \
    'switch answered with a quoted boolean;.;.enabled = "true";1;GET PUT DELETE PUT;not confirmed switched on to delete 1 owned alerts: PUT {"enabled": true} gave status 200 with a reply that is not the flag: enabled is not a boolean'; do
    IFS=';' read -r t_label t_get_filter t_put_filter t_expected t_methods t_line <<<"$row"
    t_new_case
    FLAG_INITIAL="false"
    printf '%s\n' "$ID1" >"$RUN_DIR/owned"
    t_respond GET "$FLAG_URL" 200 "$(t_flag_body "$t_get_filter")"
    t_respond PUT "$FLAG_URL" 200 "$(t_flag_body "$t_put_filter")"
    t_respond DELETE "$ALERTS_URL/$ID1" 204
    t_run_sub t_exit_through_cleanup 0
    mapfile -t t_requests <"$STUB_DIR/http.calls"
    t_expect "$t_label" "$T_STATUS|${t_requests[*]%% *}" "$t_expected|$t_methods"
    t_expect_line "$t_label: flag line" "$T_CASE_DIR/out" "INFO cleanup: flag $FLAG_ID $t_line"
done
t_conclude "$check"

check="cleanup_flagRestore_restoresOnlyWhenPutAndReadBackGiveInitialValue"
# LABEL;PUT_STATUS;PUT_FILTER;GET_FILTER;REASON: the restore PUT answers PUT_STATUS with T_FLAG_OFF
# after PUT_FILTER, 000 being a transport error, and the read-back T_FLAG_OFF after GET_FILTER, or a
# transport error for an empty GET_FILTER. An empty REASON is a restore; any other fails cleanup.
for row in 'restored;200;.;.;' \
    'PUT refused;500;{error: "internal"};.;PUT {"enabled": false} gave status 500' \
    "flag service unreachable;000;.;;PUT {\"enabled\": false} gave transport error ($T_CURL_REFUSED)" \
    'PUT gives the flag on;200;.enabled = true;.;PUT {"enabled": false} gave status 200 with enabled=true, expected false' \
    'PUT gives a quoted boolean;200;.enabled = "false";.;PUT {"enabled": false} gave status 200 with a reply that is not the flag: enabled is not a boolean' \
    'read back differs;200;.;.enabled = true;read-back gave status 200 with enabled=true, expected false' \
    'read back quoted;200;.;.enabled = "false";read-back gave status 200 with a reply that is not the flag: enabled is not a boolean' \
    'read back of another flag;200;.;.id = "db_not_responding";read-back gave status 200 with a reply that is not the flag: id is not portfolio-insights-enabled' \
    "read back unreachable;200;.;;read-back gave transport error ($T_CURL_REFUSED)"; do
    IFS=';' read -r t_label t_put_status t_put_filter t_get_filter t_reason <<<"$row"
    t_new_case
    FLAG_TOUCHED=1
    FLAG_INITIAL="false"
    t_respond PUT "$FLAG_URL" "$t_put_status" "$(t_flag_body "$t_put_filter")"
    if [[ -n "$t_get_filter" ]]; then
        t_respond GET "$FLAG_URL" 200 "$(t_flag_body "$t_get_filter")"
    fi
    t_run_sub t_exit_through_cleanup 0
    if [[ -z "$t_reason" ]]; then
        t_expect "$t_label: exit status" "$T_STATUS" 0
        t_expect_line "$t_label: flag line" "$T_CASE_DIR/out" "INFO cleanup: flag $FLAG_ID restored to enabled=false"
        t_expect_line "$t_label: verdict" "$T_CASE_DIR/out" "PASS cleanup"
    else
        t_expect "$t_label: exit status" "$T_STATUS" 1
        t_expect_line "$t_label: verdict" "$T_CASE_DIR/out" \
            "FAIL cleanup: flag $FLAG_ID not restored to enabled=false: $t_reason"
        t_expect_no_match "$t_label: no restored line" "$T_CASE_DIR/out" '^INFO cleanup: flag .* restored to '
    fi
done
t_conclude "$check"

check="cleanup_failures_failsCleanupAndExitsOne"
t_new_case
FLAG_INITIAL="true"
printf '%s\n' "$ID1" "$ID2" >"$RUN_DIR/owned"
t_respond GET "$FLAG_URL" 200 "$T_FLAG_ON"
t_respond DELETE "$ALERTS_URL/$ID1" 500 '{"error":"internal"}'
t_run_sub t_exit_through_cleanup 0
t_expect "alerts left in place: exit status" "$T_STATUS" 1
t_expect_line "alerts left in place" "$T_CASE_DIR/out" "FAIL cleanup: 2 owned alerts left in place"
t_new_case
WINDOW_OPEN=1
STUB_STOP_STATUS=1
t_run_sub t_exit_through_cleanup 0
t_expect "loadgen not stopped: exit status" "$T_STATUS" 1
t_expect_line "loadgen not stopped" "$T_CASE_DIR/out" \
    "FAIL cleanup: loadgen not confirmed stopped: compose stop loadgen failed, exit 1 (see $RUN_DIR/compose.log)"
t_conclude "$check"

check="cleanup_ownedListUnreadable_failsWithoutDeletingAndRestoresFlagAndLoadgen"
# The owned list is a directory, so which owned alerts are left is unknown: no flag switch and no
# DELETE, the check fails and prints the resume command, and the flag and loadgen are restored.
t_new_case
rm -f "$RUN_DIR/owned"
mkdir "$RUN_DIR/owned"
FLAG_TOUCHED=1
FLAG_INITIAL="false"
t_respond PUT "$FLAG_URL" 200 '@flag'
t_respond GET "$FLAG_URL" 200 '@flag'
LOADGEN_TOUCHED=1
TABLE_WRITTEN=1
LOADGEN_WAS_RUNNING=1
LOADGEN_AT_START="running, PORTFOLIO_INSIGHTS_ALERT_WEIGHT=0"
echo loadgen >"$STUB_DIR/running"
# loadgen's container at start, with the image ID, config hash and effective configuration that
# check_loadgen_restorable records for restore_loadgen to verify.
printf '%s\n' "PATH=/usr/local/bin" "PORTFOLIO_INSIGHTS_ALERT_WEIGHT=0" >"$STUB_DIR/env.loadgen"
t_identity=""
if ! t_identity="$(loadgen_identity "$RUN_DIR/loadgen-at-start.config.json")" || [[ -z "$t_identity" ]]; then
    t_reasons+=("loadgen at start: loadgen_identity read no container")
fi
IFS=$'\t' read -r LOADGEN_IMAGE_AT_START LOADGEN_HASH_AT_START _ <<<"$t_identity"
LOADGEN_CONFIG_AT_START="$RUN_DIR/loadgen-at-start.config.json"
t_run_sub t_exit_through_cleanup 0
t_expect "exit status and requests" "$T_STATUS|$(<"$STUB_DIR/http.calls")" \
    "1|PUT $FLAG_URL {\"enabled\": false}
GET $FLAG_URL"
t_expect_line "verdict" "$T_CASE_DIR/out" \
    "FAIL cleanup: owned-alert lists of the run dir could not be read or written, owned alerts not deleted"
t_expect_line "flag restored" "$T_CASE_DIR/out" "INFO cleanup: flag $FLAG_ID restored to enabled=false"
t_expect "loadgen recreated" "$(t_lines "$STUB_DIR/up.env")" "PORTFOLIO_INSIGHTS_ALERT_WEIGHT=0"
t_expect_line "loadgen restored" "$T_CASE_DIR/out" \
    "INFO cleanup: loadgen restored as at start: running, PORTFOLIO_INSIGHTS_ALERT_WEIGHT=0, image ID 0123456789ab, config hash fedcba987654, effective configuration verified as recorded at start"
printf -v t_line '%s --resume-cleanup %q' \
    "INFO cleanup: to delete the owned alerts left, and only those, run: scripts/portfolio-insights/loadgen-check.sh --project et-test --base-url http://stub.invalid --compose-file compose.dev.yaml" \
    "$RUN_DIR"
t_expect_line "resume command" "$T_CASE_DIR/out" "$t_line"
t_expect_line "summary" "$T_CASE_DIR/out" "SUMMARY 0 passed, 1 failed"
t_conclude "$check"

check="cleanup_receiptNotRecorded_failsWithIdLeftAndRestoresFlag"
# The DELETE answers 204, but the read-only deleted list cannot record it: the id counts as left,
# the check fails and prints the resume command, and the flag is still restored.
t_new_case
FLAG_INITIAL="false"
printf '%s\n' "$ID1" >"$RUN_DIR/owned"
t_respond GET "$FLAG_URL" 200 '@flag'
t_respond PUT "$FLAG_URL" 200 '@flag'
t_respond DELETE "$ALERTS_URL/$ID1" 204
chmod a-w "$RUN_DIR/deleted"
# A user who can write a read-only file, as root can, cannot set up this case.
if [[ -w "$RUN_DIR/deleted" ]]; then
    t_reasons+=("chmod a-w left $RUN_DIR/deleted writable")
fi
t_run_sub t_exit_through_cleanup 0
chmod u+w "$RUN_DIR/deleted"
t_expect "exit status and requests" "$T_STATUS|$(<"$STUB_DIR/http.calls")" "1|GET $FLAG_URL
PUT $FLAG_URL {\"enabled\": true}
GET $FLAG_URL
DELETE $ALERTS_URL/$ID1
PUT $FLAG_URL {\"enabled\": false}
GET $FLAG_URL"
t_expect "deleted list" "$(t_count "$RUN_DIR/deleted")" 0
t_expect_line "id left" "$T_CASE_DIR/out" \
    "INFO cleanup left alert $ID1: gone (status 204), but $RUN_DIR/deleted could not record it; a resume DELETEs it again"
t_expect_line "count" "$T_CASE_DIR/out" "INFO cleanup: 0 of 1 owned alerts deleted or already absent"
t_expect_line "flag restored" "$T_CASE_DIR/out" "INFO cleanup: flag $FLAG_ID restored to enabled=false"
printf -v t_line '%s --resume-cleanup %q' \
    "INFO cleanup: to delete the owned alerts left, and only those, run: scripts/portfolio-insights/loadgen-check.sh --project et-test --base-url http://stub.invalid --compose-file compose.dev.yaml" \
    "$RUN_DIR"
t_expect_line "resume command" "$T_CASE_DIR/out" "$t_line"
t_expect_line "verdict" "$T_CASE_DIR/out" "FAIL cleanup: 1 owned alerts left in place"
t_conclude "$check"

check="cleanup_runStatus_exitsWithRunStatusOrOneAfterAFailedCheck"
for row in "clean run:0:0:0" "earlier check failed:0:1:1" "aborted run:1:1:1" "interrupt:130:0:130"; do
    IFS=: read -r t_label t_exit t_failed t_expected <<<"$row"
    t_new_case
    passed=2
    failed="$t_failed"
    t_run_sub t_exit_through_cleanup "$t_exit"
    t_expect "$t_label: exit status" "$T_STATUS" "$t_expected"
    t_expect_line "$t_label: cleanup verdict" "$T_CASE_DIR/out" "PASS cleanup"
    t_expect_line "$t_label: summary" "$T_CASE_DIR/out" "SUMMARY 3 passed, $t_failed failed"
done
t_conclude "$check"

# ---------------------------------------------------------------------------------------------
# Recovery record and --resume-cleanup

# t_main_in DIR ARGS...: main ARGS with TMPDIR set to DIR, where main creates its run directory.
t_main_in() {
    TMPDIR="$1"
    shift
    main "$@"
}

# t_main_in_without_jq DIR ARGS...: t_main_in DIR ARGS with a jq that fails, as on a full disk.
# Run it in a subshell, so that only the subshell gets the stub.
t_main_in_without_jq() {
    # shellcheck disable=SC2329 # Invoked by write_recovery_record.
    jq() {
        echo "jq: error: No space left on device" >&2
        return 2
    }
    t_main_in "$@"
}

check="main_newRun_writesRecoveryRecordOrExitsTwo"
t_new_case
mkdir -p "$T_CASE_DIR/tmp"
: >"$T_CASE_DIR/compose.yaml"
t_run_sub t_main_in "$T_CASE_DIR/tmp" --project et-test --base-url http://stub.invalid/ \
    --compose-file "$T_CASE_DIR/compose.yaml"
t_run_dirs=("$T_CASE_DIR"/tmp/pi-loadgen.*)
t_expect "run directories" "${#t_run_dirs[@]}" 1
t_expect "record" "$(jq -c . "${t_run_dirs[0]}/recovery" 2>&1 | tr -d '\r')" \
    "{\"project\":\"et-test\",\"baseUrl\":\"http://stub.invalid\",\"composeFiles\":[\"$T_CASE_DIR/compose.yaml\"]}"
t_expect "owned and deleted lists" \
    "$(t_count "${t_run_dirs[0]}/owned") $(t_count "${t_run_dirs[0]}/deleted")" "0 0"
t_new_case
mkdir -p "$T_CASE_DIR/tmp"
: >"$T_CASE_DIR/compose.yaml"
t_run_sub t_main_in_without_jq "$T_CASE_DIR/tmp" --project et-test --base-url http://stub.invalid \
    --compose-file "$T_CASE_DIR/compose.yaml"
t_expect "record not written: exit status and requests" "$T_STATUS|$(<"$STUB_DIR/http.calls")" "2|"
t_expect_match "record not written: message" "$T_CASE_DIR/err" \
    '^Could not write the recovery record .*/pi-loadgen\.[^/]+/recovery\.$'
t_conclude "$check"

# The base URL of the resume cases: the reverse proxy of project et-test publishes its port 80
# there, on every address, as docker compose port prints it.
T_RESUME_BASE="http://localhost:20480"
T_RESUME_PUBLISHED="0.0.0.0:20480"

# t_resumable_run_dir [BASE [PUBLISHED]]: the case's run directory as a run of project et-test
# against BASE (default T_RESUME_BASE) leaves it when its cleanup deleted ID1 of the owned ID1,
# ID2 and ID3, which run B's observed set shows created, as observe_window writes it; BASE_URL,
# FLAG_URL and ALERTS_URL as main derives them from BASE; and the stub answers of that project's
# stack, whose running reverse-proxy has its port 80 published at PUBLISHED (default
# T_RESUME_PUBLISHED). The run directory, the case directory holding it and the files a resume
# checks are writable by no one else, whatever the suite's umask.
t_resumable_run_dir() {
    BASE_URL="${1:-$T_RESUME_BASE}"
    FLAG_URL="$BASE_URL/feature-flag-service/v1/flags/$FLAG_ID"
    ALERTS_URL="$BASE_URL/broker-service/v1/alerts"
    : >"$T_CASE_DIR/compose.yaml"
    COMPOSE_FILES=("$T_CASE_DIR/compose.yaml")
    write_recovery_record
    printf '%s\n' "$ID3" "$ID1" "$ID2" "$ID1" >"$RUN_DIR/owned"
    printf '%s\n' "$ID1" >"$RUN_DIR/deleted"
    printf '%s\n' "$ID1" "$ID2" "$ID3" >"$RUN_DIR/observed-created-B"
    chmod go-w "$T_CASE_DIR" "$RUN_DIR" "$RUN_DIR/recovery" "$RUN_DIR/owned" "$RUN_DIR/deleted" \
        "$RUN_DIR/observed-created-B"
    printf '%s\n' broker-service db db-adapter feature-flag-service reverse-proxy >"$STUB_DIR/running"
    printf '%s\n' "${2:-$T_RESUME_PUBLISHED}" >"$STUB_DIR/port.reverse-proxy"
}

# t_main_checking ARGS...: main ARGS, for the subshell t_run_sub makes, with stat showing each
# path T_MODES maps with the mode it maps it to, as chmod sets it on Linux, where Git Bash's chmod
# cannot, or failing on a path mapped to "fail", and showing each path T_OWNERS maps as owned by
# the uid it maps it to, as only root could set it up, where stat is asked for the owner first;
# and with the step T_STEP_FAILS names failing as on a full disk: mktemp making the directory of
# a resume's copies, cat copying the deleted list there, comm comparing the copies, cygpath
# naming a directory's Windows path, or canonical_ids reading the creation evidence ("evidence").
# With T_STEP_FAILS at "swap", cat copying T_SWAP_FILE first moves T_SWAP_FILE.swap over it, as
# another process replacing the file between its check and its copy would; at "journal", mktemp
# makes the directory of the copies as RUN_DIR/resume.fixed, a name a row can give a mode. pwd
# fails in the directory T_PWD_FAILS names, as when a directory cannot be resolved.
declare -A T_MODES=()
declare -A T_OWNERS=()
T_STEP_FAILS=""
T_SWAP_FILE=""
T_PWD_FAILS=""
t_main_checking() {
    # shellcheck disable=SC2329 # Invoked by trusted_entry, trusted_ancestors and trusted_location.
    stat() {
        local out first rest path="${*: -1}"
        if [[ "${T_MODES[$path]:-}" == "fail" ]]; then
            return 1
        fi
        out="$(command stat "$@")" || return
        if [[ "$2" == "%u"* && -n "${T_OWNERS[$path]:-}" ]]; then
            read -r first rest <<<"$out"
            out="${T_OWNERS[$path]}${rest:+ $rest}"
        fi
        if [[ -n "${T_MODES[$path]:-}" ]]; then
            read -r first _ rest <<<"$out"
            out="$first ${T_MODES[$path]}${rest:+ $rest}"
        fi
        printf '%s\n' "$out"
    }
    # shellcheck disable=SC2329 # Invoked by open_resumed_run_dir.
    mktemp() {
        if [[ "$T_STEP_FAILS" == "mktemp" && "${*: -1}" == "$RUN_DIR/resume."* ]]; then
            return 1
        fi
        if [[ "$T_STEP_FAILS" == "journal" && "${*: -1}" == "$RUN_DIR/resume."* ]]; then
            command mkdir -- "$RUN_DIR/resume.fixed" && printf '%s\n' "$RUN_DIR/resume.fixed"
            return
        fi
        command mktemp "$@"
    }
    # shellcheck disable=SC2329 # Invoked by trusted_location.
    pwd() {
        if [[ -n "$T_PWD_FAILS" && "$PWD" == "$T_PWD_FAILS" ]]; then
            return 1
        fi
        builtin pwd "$@"
    }
    if [[ "$T_STEP_FAILS" == "evidence" ]]; then
        # shellcheck disable=SC2329 # Invoked by creation_evidence.
        canonical_ids() {
            return 1
        }
    fi
    # shellcheck disable=SC2329 # Invoked by trusted_copy.
    cat() {
        if [[ "$T_STEP_FAILS" == "cat" && "${*: -1}" == "$RUN_DIR/deleted" ]]; then
            return 1
        fi
        if [[ "$T_STEP_FAILS" == "swap" && "${*: -1}" == "$T_SWAP_FILE" ]]; then
            command mv -f -- "$T_SWAP_FILE.swap" "$T_SWAP_FILE"
        fi
        command cat "$@"
    }
    if [[ "$T_STEP_FAILS" == "cygpath" ]]; then
        # shellcheck disable=SC2329 # Invoked by trusted_ancestors.
        cygpath() {
            return 1
        }
    fi
    # shellcheck disable=SC2329 # Invoked by open_resumed_run_dir.
    comm() {
        if [[ "$T_STEP_FAILS" == "comm" && "${*: -1}" == "$RUN_DIR/resume."*/deleted.sorted ]]; then
            return 1
        fi
        command comm "$@"
    }
    main "$@"
}

# t_resume ARGS...: main ARGS --resume-cleanup RUN_DIR, with the case's compose file.
t_resume() {
    main --compose-file "$T_CASE_DIR/compose.yaml" "$@" --resume-cleanup "$RUN_DIR"
}

check="daclUntrustedRights_sddl_printsRightsOfOtherAccountsOrFails"
# ROW|SDDL|RIGHTS: the access rights the DACL in SDDL grants accounts other than T_SID, SYSTEM,
# Administrators and TrustedInstaller over the entry itself, as a mask, or fail when the text
# cannot be read in full.
t_trusted_installer="S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"
for row in "a file under a folder that grants Users modify access|$T_SHARED_SDDL|0x1301bf" \
    "only this user, SYSTEM and Administrators|$T_PRIVATE_SDDL|0" \
    "SYSTEM, Administrators and TrustedInstaller by SID|D:(A;;FA;;;S-1-5-18)(A;;FA;;;S-1-5-32-544)(A;;FA;;;$t_trusted_installer)|0" \
    "a deny ACE|D:(D;;FA;;;BU)(A;;FA;;;SY)|0" \
    "an inherit-only ACE|D:(A;OICIIO;GA;;;CO)(A;OICIIO;SDGXGWGR;;;AU)|0" \
    "every specific right code|D:(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;WD)|0xf01ff" \
    "the generic rights|D:(A;;GAGXGWGR;;;AU)|0xf0000000" \
    "the file rights|D:(A;;FRFX;;;BU)(A;;FW;;;AU)|0x1201bf" \
    "rights of two accounts together|D:(A;CIID;LC;;;BU)(A;CIID;DC;;;BU)(A;;0x1200a9;;;WD)|0x1200af" \
    "a hexadecimal mask in capitals|D:(A;;0X1F01FF;;;BU)|0x1f01ff" \
    "a null DACL|D:NO_ACCESS_CONTROL|0xffffffff" \
    "a protected DACL and a SACL after it|D:PAI(A;;FA;;;SY)S:PAI(ML;OINPIO;NW;;;HI)|0" \
    "no DACL|S:(ML;;NW;;;HI)|fail" "not SDDL|garbage|fail" \
    "a right code that is no file right|D:(A;;KA;;;BU)|fail" \
    "a conditional ACE|D:(XA;;FA;;;WD;(@User.x==1))|fail" \
    "an unknown ACE flag|D:(A;ZZ;FA;;;BU)|fail" "an audit ACE in the DACL|D:(AU;;FA;;;BU)|fail" \
    "text after the ACEs|D:(A;;FA;;;SY)junk|fail"; do
    IFS='|' read -r t_label t_sddl t_rights <<<"$row"
    if t_got="$(dacl_untrusted_rights "$t_sddl" "$T_SID")"; then
        t_expect "$t_label" "$t_got" "$((t_rights))"
    else
        t_expect "$t_label" fail "$t_rights"
    fi
done
t_conclude "$check"

check="pathDacl_localAppDataFolder_readsThroughItsTempOrFailsPrintingNothing"
# ROW|LOCAL|WANT: the script's own path_dacl, then trusted_entry on Windows, read the ACL of a
# file of the case, with TMPDIR, which no probe may use, a directory of the case, and cygpath
# answering -u -S with a directory whose icacls.exe records its arguments and saves
# T_PRIVATE_SDDL to its /save target, -w with the path it is given, and -F 28
# (CSIDL_LOCAL_APPDATA) as LOCAL says: absolute, a folder holding Temp; relative, that folder
# named from the current directory; no-temp, an absolute folder without Temp; empty, nothing, as
# cygpath prints with exit status 0 for a folder it cannot find; fail, an error. WANT is read, the
# DACL read through a pi-dacl.* directory made in that Temp folder and then removed, or refused,
# nothing printed, icacls not run and the file refused with its ACL unread.
t_probe_read() {
    local status=0
    # shellcheck disable=SC2329 # Invoked by path_dacl.
    cygpath() {
        case "$1 $2" in
            "-u -S") printf '%s\n' "$T_CASE_DIR/system" ;;
            "-w --") printf '%s\n' "$3" ;;
            "-u -F")
                if [[ "$3" != "28" ]]; then
                    return 1
                fi
                case "$t_local" in
                    absolute) printf '%s\n' "$T_CASE_DIR/local" ;;
                    relative) printf '%s\n' local ;;
                    no-temp) printf '%s\n' "$T_CASE_DIR/system" ;;
                    empty) ;;
                    *) return 1 ;;
                esac
                ;;
            *) return 1 ;;
        esac
    }
    # shellcheck disable=SC2329 # Invoked by windows_acl_trusted.
    path_dacl() {
        t_real_path_dacl "$@"
    }
    cd "$T_CASE_DIR"
    export TMPDIR="$T_CASE_DIR/tmpdir"
    T_SYSTEM="windows"
    path_dacl "$T_CASE_DIR/entry" >"$STUB_DIR/dacl" || status=$?
    printf 'path_dacl %s [%s]\n' "$status" "$(<"$STUB_DIR/dacl")"
    status=0
    trusted_entry "$T_CASE_DIR/entry" f || status=$?
    printf 'trusted_entry %s [%s]\n' "$status" "$TRUST_PROBLEM"
}
for row in "an absolute folder holding Temp|absolute|read" "cygpath failing|fail|refused" \
    "cygpath printing nothing|empty|refused" "a relative path|relative|refused" \
    "a folder without Temp|no-temp|refused"; do
    IFS='|' read -r t_label t_local t_want <<<"$row"
    t_new_case
    mkdir -p "$T_CASE_DIR"/{local/Temp,system,tmpdir}
    cat >"$T_CASE_DIR/system/icacls.exe" <<'EOF'
#!/usr/bin/env bash
printf '%s\n' "$*" >>"${0%/*}/calls"
printf '%s\r\n%s\r\n' "$1" "$(<"${0%/*}/sddl")" >"$3"
EOF
    chmod +x "$T_CASE_DIR/system/icacls.exe"
    printf '%s\n' "$T_PRIVATE_SDDL" >"$T_CASE_DIR/system/sddl"
    : >"$T_CASE_DIR/system/calls"
    : >"$T_CASE_DIR/entry"
    chmod go-w "$T_CASE_DIR/entry"
    t_run_sub t_probe_read
    t_saved=""
    mapfile -t t_call_lines <"$T_CASE_DIR/system/calls"
    for t_line in "${t_call_lines[@]}"; do
        if [[ "$t_line" == "$T_CASE_DIR/entry /save $T_CASE_DIR/local/Temp/pi-dacl."??????"/dacl /q" ]]; then
            t_saved+="local Temp "
        else
            t_saved+="[$t_line] "
        fi
    done
    if [[ "$t_want" == "read" ]]; then
        t_expect "$t_label: reads" "$T_STATUS|$(<"$T_CASE_DIR/out")" "0|path_dacl 0 [$T_PRIVATE_SDDL]
trusted_entry 0 []"
        t_expect "$t_label: /save targets" "$t_saved" "local Temp local Temp "
    else
        t_expect "$t_label: reads" "$T_STATUS|$(<"$T_CASE_DIR/out")" "0|path_dacl 1 []
trusted_entry 1 [has a Windows ACL that could not be read]"
        t_expect "$t_label: /save targets" "$t_saved" ""
    fi
    t_expect "$t_label: left in that Temp folder and in TMPDIR" \
        "$(compgen -G "$T_CASE_DIR/local/Temp/*")|$(compgen -G "$T_CASE_DIR/tmpdir/*")" "|"
done
t_conclude "$check"

check="trustedAncestors_windowsPaths_walksEveryDirectoryToTheRootOfTheDriveOrShare"
# ROW|PATH|VISITED: the Windows path cygpath -m gives a directory, and the directories whose ACL
# the walk reads, in order, each as an ancestor.
for row in "path on a drive|C:/Users/me/AppData/Local/Temp|C:/Users/me/AppData/Local/Temp C:/Users/me/AppData/Local C:/Users/me/AppData C:/Users/me C:/Users C:/" \
    "drive root|S:/|S:/" "path on a share|//server/share/runs/a|//server/share/runs/a //server/share/runs //server/share" \
    "share root|//server/share|//server/share" "no Windows path|/not/windows|"; do
    IFS='|' read -r t_label t_path t_visited <<<"$row"
    t_new_case
    t_walked() {
        # shellcheck disable=SC2329 # Invoked by trusted_ancestors.
        cygpath() {
            printf '%s\n' "$t_path"
        }
        # shellcheck disable=SC2329 # Invoked by trusted_ancestors.
        windows_acl_trusted() {
            printf '%s:%s\n' "$1" "$2" >>"$STUB_DIR/visited"
        }
        : >"$STUB_DIR/visited"
        T_SYSTEM="windows"
        trusted_ancestors "$T_CASE_DIR"
    }
    t_run_sub t_walked
    t_expected="${t_visited// /:ancestor }${t_visited:+:ancestor}"
    t_expect "$t_label: walk" "$(t_lines "$STUB_DIR/visited")" "$t_expected"
    if [[ -z "$t_visited" ]]; then
        t_expect "$t_label: exit status" "$T_STATUS" 1
    else
        t_expect "$t_label: exit status" "$T_STATUS" 0
    fi
done
t_conclude "$check"

check="trustedLocation_pathNotResolved_failsWithoutAPath"
# A path with a newline in it, which no line-based read of it could name again, and a directory
# that does not exist cannot be resolved to a physical path, so neither gives one; the case
# directory, as the physical path it is, gives itself.
for t_label in "a name with a newline" "a directory that does not exist" "the case directory"; do
    t_new_case
    case "$t_label" in
        "a name with a newline")
            t_path="$T_CASE_DIR/a"$'\n'"b"
            t_want="1|[]|[could not be resolved to a physical path]"
            ;;
        "a directory that does not exist")
            t_path="$T_CASE_DIR/missing"
            t_want="1|[]|[could not be resolved to a physical path]"
            ;;
        *)
            t_path="$T_CASE_DIR"
            t_want="0|[$T_CASE_DIR]|[]"
            ;;
    esac
    t_status=0
    trusted_location "$t_path" || t_status=$?
    t_expect "$t_label" "$t_status|[$TRUST_PATH]|[$TRUST_PROBLEM]" "$t_want"
done
t_conclude "$check"


check="main_resumeCleanupRefused_exitsTwoBeforeAnyRequest"
# Each row breaks one rule the run directory of a resume must keep; T_MODES, T_OWNERS,
# T_STEP_FAILS and the Windows ACL stubs stand in for what the host cannot set up
# (t_main_checking), and T_SYSTEM picks the rules of the system the row is about. A row the host
# cannot set up at all is skipped with its reason. Under Git Bash, ln makes a real symlink only
# with winsymlinks:sys; other systems ignore MSYS. A resume refused before it copies the run
# directory's files leaves no copies; one refused once it has made the directory for them leaves
# it.
for row in "another project" "another base URL" "no record" "record not JSON" "two records" \
    "record field mistyped" "owned list missing" "deleted list missing" "deleted list read-only" \
    "run dir missing" "run dir a file" "run dir a symbolic link" \
    "run dir a symbolic link, named with a trailing slash" "run dir writable by others" \
    "parent writable by others, not sticky" "parent not inspectable" \
    "parent owned by another user than root" "directory above the parent writable by others" \
    "run dir reached through a link another user owns" \
    "run dir reached through a link with a shared Windows ACL" \
    "run dir reached through a link that cannot be inspected" \
    "run dir reached through a link whose directory cannot be resolved" \
    "run dir not resolved to a physical path" \
    "run dir with a shared Windows ACL" "owned list with a shared Windows ACL" \
    "parent with a shared Windows ACL" "drive root with a shared Windows ACL" \
    "run dir Windows ACL unreadable" "run dir Windows ACL unparsable" "account SID unreadable" \
    "Windows path of the parent unreadable" \
    "recovery record a symbolic link" "owned list a symbolic link" "owned list a hard link" \
    "owned list writable by its group" "owned list made group-writable by chmod" \
    "owned list owned by another user" "deleted list not inspectable" \
    "observed set a symbolic link" "window log a hard link" "window log not a regular file" \
    "copies directory not made" "copies directory writable by others" "deleted list not copied" \
    "owned list replaced while copied" "observed set replaced while copied" \
    "creation evidence not read" "copies not compared" \
    "no owned id left shown created" "owned ids left shown created only at start" \
    "owned lines left not ids"; do
    t_new_case
    t_resumable_run_dir
    T_MODES=()
    T_OWNERS=()
    T_STEP_FAILS=""
    T_SWAP_FILE=""
    T_PWD_FAILS=""
    t_dir="$RUN_DIR"
    t_skip=""
    t_copies="no copies"
    t_project="et-test"
    t_base="$T_RESUME_BASE"
    t_reason="its recovery record is not one this script writes"
    case "$row" in
        # The record is judged from its checked copy, once the directory of the copies is made.
        "another project")
            t_project="et-other"
            t_copies="copies"
            t_reason="its run was against another Compose project than --project"
            ;;
        "another base URL")
            t_base="http://other.invalid"
            t_copies="copies"
            t_reason="its run was against another base URL than --base-url"
            ;;
        "no record")
            rm -f "$RUN_DIR/recovery"
            t_reason="it holds no readable recovery record"
            ;;
        "record not JSON")
            echo "project=et-test" >"$RUN_DIR/recovery"
            t_copies="copies"
            ;;
        "two records")
            cat "$RUN_DIR/recovery" "$RUN_DIR/recovery" >"$RUN_DIR/recovery.twice"
            mv "$RUN_DIR/recovery.twice" "$RUN_DIR/recovery"
            chmod go-w "$RUN_DIR/recovery"
            t_copies="copies"
            ;;
        "record field mistyped")
            printf '%s\n' '{"project":"et-test","baseUrl":"http://stub.invalid","composeFiles":[1]}' \
                >"$RUN_DIR/recovery"
            t_copies="copies"
            ;;
        "owned list missing")
            rm -f "$RUN_DIR/owned"
            t_reason="its owned list is missing or unreadable"
            ;;
        "deleted list missing")
            rm -f "$RUN_DIR/deleted"
            t_reason="its deleted list is missing or unreadable"
            ;;
        "deleted list read-only")
            chmod a-w "$RUN_DIR/deleted"
            t_reason="it is not writable, so no deletion could be recorded"
            # A user who can write a read-only file, as root can, cannot set up this row.
            if [[ -w "$RUN_DIR/deleted" ]]; then
                t_reasons+=("$row: chmod a-w left $RUN_DIR/deleted writable")
            fi
            ;;
        "run dir missing")
            t_dir="$T_CASE_DIR/none"
            t_reason="the run directory does not exist"
            ;;
        "run dir a file")
            t_dir="$RUN_DIR/owned"
            t_reason="the run directory is not a directory"
            ;;
        "run dir a symbolic link"*)
            mv "$RUN_DIR" "$T_CASE_DIR/run.target"
            MSYS=winsymlinks:sys ln -s "$T_CASE_DIR/run.target" "$RUN_DIR"
            t_expect "$row: entry made" "$(t_entry_kind "$RUN_DIR")" symlink
            if [[ "$row" == *"trailing slash" ]]; then
                t_dir="$RUN_DIR/"
            fi
            t_reason="the run directory is a symbolic link"
            ;;
        "run dir writable by others")
            T_MODES["$RUN_DIR"]=757
            t_reason="the run directory is writable by its group or others"
            ;;
        "parent writable by others, not sticky")
            T_SYSTEM="posix"
            T_MODES["$T_CASE_DIR"]=777
            t_reason="the run directory is under $T_CASE_DIR, which its group or others may write and which is not sticky"
            ;;
        "parent not inspectable")
            T_SYSTEM="posix"
            T_MODES["$T_CASE_DIR"]=fail
            t_reason="the run directory is under $T_CASE_DIR, which could not be inspected"
            ;;
        "parent owned by another user than root")
            T_SYSTEM="posix"
            T_OWNERS["$T_CASE_DIR"]=65534
            t_reason="the run directory is under $T_CASE_DIR, which a user other than this one or root owns"
            ;;
        "directory above the parent writable by others")
            # Every directory up to / is walked, not only the one holding the run directory.
            T_SYSTEM="posix"
            T_MODES["$T_TMP"]=777
            t_reason="the run directory is under $T_TMP, which its group or others may write and which is not sticky"
            ;;
        "run dir reached through a link"*)
            # A link to the case directory, through which the given path reaches the run directory.
            MSYS=winsymlinks:sys ln -s "$T_CASE_DIR" "$T_CASE_DIR/via"
            t_expect "$row: entry made" "$(t_entry_kind "$T_CASE_DIR/via")" symlink
            t_dir="$T_CASE_DIR/via/run"
            if [[ "$row" == *"another user owns" ]]; then
                T_SYSTEM="posix"
                T_OWNERS["$T_CASE_DIR/via"]=65534
                t_reason="the run directory is reached through the symbolic link $T_CASE_DIR/via, which a user other than this one or root owns"
            elif [[ "$row" == *"cannot be inspected" ]]; then
                T_SYSTEM="posix"
                T_MODES["$T_CASE_DIR/via"]=fail
                t_reason="the run directory is reached through the symbolic link $T_CASE_DIR/via, which could not be inspected"
            elif [[ "$row" == *"cannot be resolved" ]]; then
                # The directory holding the link, the case directory, is where pwd -P fails.
                T_PWD_FAILS="$T_CASE_DIR"
                t_reason="the run directory is reached through the symbolic link $T_CASE_DIR/via, whose directory could not be resolved"
            else
                T_SYSTEM="windows"
                T_DACLS["link:$T_CASE_DIR/via"]="$T_SHARED_SDDL"
                t_reason="the run directory is reached through the symbolic link $T_CASE_DIR/via, whose Windows ACL lets an account other than this user, SYSTEM, Administrators or TrustedInstaller change it"
            fi
            ;;
        "run dir not resolved to a physical path")
            T_PWD_FAILS="$RUN_DIR"
            t_reason="the run directory could not be resolved to a physical path"
            ;;
        "run dir with a shared Windows ACL")
            T_SYSTEM="windows"
            T_DACLS["$RUN_DIR"]="$T_SHARED_DIR_SDDL"
            t_reason="the run directory has a Windows ACL that lets an account other than this user, SYSTEM, Administrators or TrustedInstaller change it"
            ;;
        "owned list with a shared Windows ACL")
            T_SYSTEM="windows"
            T_DACLS["$RUN_DIR/owned"]="$T_SHARED_SDDL"
            t_reason="its owned list has a Windows ACL that lets an account other than this user, SYSTEM, Administrators or TrustedInstaller change it"
            ;;
        "parent with a shared Windows ACL" | "drive root with a shared Windows ACL")
            T_SYSTEM="windows"
            t_win="$(t_win_path "$T_CASE_DIR")"
            if [[ "$row" == "drive root"* ]]; then
                # Every directory up to the drive's root is walked.
                t_win="${t_win%%/*}/"
            fi
            T_DACLS["$t_win"]="$T_SHARED_DIR_SDDL"
            t_reason="the run directory is under $t_win, whose Windows ACL lets an account other than this user, SYSTEM, Administrators or TrustedInstaller delete, rename or reassign what it holds"
            ;;
        "run dir Windows ACL unreadable")
            T_SYSTEM="windows"
            T_DACLS["$RUN_DIR"]="fail"
            t_reason="the run directory has a Windows ACL that could not be read"
            ;;
        "run dir Windows ACL unparsable")
            # A right code that is no file right: the ACL cannot be read in full.
            T_SYSTEM="windows"
            T_DACLS["$RUN_DIR"]="D:(A;;FA;;;SY)(A;;KA;;;BU)"
            t_reason="the run directory has a Windows ACL that could not be parsed"
            ;;
        "account SID unreadable")
            T_SYSTEM="windows"
            T_SID_FAILS=1
            t_reason="the run directory has a Windows ACL that could not be read"
            ;;
        "Windows path of the parent unreadable")
            T_SYSTEM="windows"
            T_STEP_FAILS="cygpath"
            t_reason="the run directory is under $T_CASE_DIR, whose Windows path could not be read"
            ;;
        "recovery record a symbolic link")
            mv "$RUN_DIR/recovery" "$T_CASE_DIR/recovery.target"
            MSYS=winsymlinks:sys ln -s "$T_CASE_DIR/recovery.target" "$RUN_DIR/recovery"
            t_expect "$row: entry made" "$(t_entry_kind "$RUN_DIR/recovery")" symlink
            t_reason="its recovery record is a symbolic link"
            ;;
        "owned list a symbolic link")
            mv "$RUN_DIR/owned" "$T_CASE_DIR/owned.target"
            MSYS=winsymlinks:sys ln -s "$T_CASE_DIR/owned.target" "$RUN_DIR/owned"
            t_expect "$row: entry made" "$(t_entry_kind "$RUN_DIR/owned")" symlink
            t_reason="its owned list is a symbolic link"
            ;;
        "owned list a hard link")
            ln "$RUN_DIR/owned" "$T_CASE_DIR/owned.other"
            t_reason="its owned list has another hard link"
            ;;
        "owned list writable by its group")
            # The run directory open to others, so the file's own mode counts.
            T_MODES["$RUN_DIR"]=755
            T_MODES["$RUN_DIR/owned"]=664
            t_reason="its owned list is writable by its group or others"
            ;;
        "owned list made group-writable by chmod")
            chmod 755 "$RUN_DIR"
            chmod g+w "$RUN_DIR/owned"
            t_mode="$(stat -c %a "$RUN_DIR/owned")"
            if (((8#$t_mode & 8#020) == 0)); then
                t_skip="chmod g+w left $RUN_DIR/owned at mode $t_mode, as on an NTFS volume Git Bash mounts without ACLs (noacl)"
            fi
            t_reason="its owned list is writable by its group or others"
            ;;
        "owned list owned by another user")
            chown 65534 "$RUN_DIR/owned" 2>/dev/null || true
            if [[ -O "$RUN_DIR/owned" ]]; then
                t_skip="only root can give $RUN_DIR/owned another owner"
            fi
            t_reason="its owned list is not owned by this user"
            ;;
        "deleted list not inspectable")
            T_MODES["$RUN_DIR/deleted"]=fail
            t_reason="its deleted list could not be inspected"
            ;;
        "observed set a symbolic link")
            mv "$RUN_DIR/observed-created-B" "$T_CASE_DIR/observed.target"
            MSYS=winsymlinks:sys ln -s "$T_CASE_DIR/observed.target" "$RUN_DIR/observed-created-B"
            t_expect "$row: entry made" "$(t_entry_kind "$RUN_DIR/observed-created-B")" symlink
            t_reason="its file observed-created-B is a symbolic link"
            ;;
        "window log a hard link")
            t_visit_line v2 "Created alert [$ID2] threshold [1000000.12345672]" >"$RUN_DIR/B.log"
            chmod go-w "$RUN_DIR/B.log"
            ln "$RUN_DIR/B.log" "$T_CASE_DIR/B.log.other"
            t_reason="its file B.log has another hard link"
            ;;
        "window log not a regular file")
            mkdir "$RUN_DIR/B-flag-off.log"
            t_reason="its file B-flag-off.log is not a regular file"
            ;;
        "copies directory not made")
            T_STEP_FAILS="mktemp"
            t_reason="no directory for the copies of its lists could be made in it"
            ;;
        "copies directory writable by others")
            T_STEP_FAILS="journal"
            T_MODES["$RUN_DIR/resume.fixed"]=777
            t_copies="copies"
            t_reason="the directory $RUN_DIR/resume.fixed made for the copies of its lists is writable by its group or others"
            ;;
        "creation evidence not read")
            T_STEP_FAILS="evidence"
            t_copies="copies"
            t_reason="its creation evidence could not be read from the copies in @COPIES@"
            ;;
        "deleted list not copied")
            T_STEP_FAILS="cat"
            t_copies="copies"
            t_reason="its deleted list could not be copied"
            ;;
        "owned list replaced while copied" | "observed set replaced while copied")
            # Another list that owns ID4 and ID5 and shows them created, as trusted as the first.
            T_STEP_FAILS="swap"
            T_SWAP_FILE="$RUN_DIR/owned"
            t_reason="its owned list was replaced while it was copied"
            if [[ "$row" == "observed set"* ]]; then
                T_SWAP_FILE="$RUN_DIR/observed-created-B"
                t_reason="its file observed-created-B was replaced while it was copied"
            fi
            printf '%s\n' "$ID4" "$ID5" >"$T_SWAP_FILE.swap"
            chmod go-w "$T_SWAP_FILE.swap"
            t_copies="copies"
            ;;
        "copies not compared")
            T_STEP_FAILS="comm"
            t_copies="copies"
            t_reason="the copies of its lists in @COPIES@ could not be compared"
            ;;
        "no owned id left shown created")
            # ID2 and ID3 are left; no kept output or observed set shows any of them created.
            rm "$RUN_DIR/observed-created-B"
            t_copies="copies"
            t_reason="none of the owned alerts it has not deleted is shown created by a kept output or observed set of run A, run B or the flag-off phase"
            ;;
        "owned ids left shown created only at start")
            # The alerts found at start are reported, never owned, so that output is no evidence.
            mv "$RUN_DIR/observed-created-B" "$RUN_DIR/observed-created-at-start"
            t_visit_line v2 "Created alert [$ID2] threshold [1000000.12345672]" >"$RUN_DIR/at-start.log"
            t_copies="copies"
            t_reason="none of the owned alerts it has not deleted is shown created by a kept output or observed set of run A, run B or the flag-off phase"
            ;;
        "owned lines left not ids")
            # Only ID1 is an id, and it is deleted; the lines left are no ids, so none is shown.
            printf '%s\n' "$ID1" "not-an-id" "$ID2 $ID3" >"$RUN_DIR/owned"
            t_copies="copies"
            t_reason="none of the owned alerts it has not deleted is shown created by a kept output or observed set of run A, run B or the flag-off phase"
            ;;
    esac
    if [[ -n "$t_skip" ]]; then
        echo "INFO $check: row [$row] skipped: $t_skip"
        continue
    fi
    t_run_sub t_main_checking --compose-file "$T_CASE_DIR/compose.yaml" --project "$t_project" \
        --base-url "$t_base" --resume-cleanup "$t_dir"
    t_made="no copies"
    if t_journal="$(compgen -G "$RUN_DIR/resume.*")"; then
        t_made="copies"
        t_reason="${t_reason//@COPIES@/$t_journal}"
    fi
    t_expect "$row" "$T_STATUS|$(<"$T_CASE_DIR/err")|$(<"$STUB_DIR/http.calls")|$t_made" \
        "2|Cannot resume the cleanup of $t_dir: $t_reason.||$t_copies"
    if [[ -f "$RUN_DIR/deleted" ]]; then
        chmod u+w "$RUN_DIR/deleted"
    fi
done
t_conclude "$check"

check="main_resumeCleanupOwnerOnlyState_proceeds"
# ROW|RUN|FILES|PARENT|SYSTEM: run directory states only this user can write, with the modes
# stat shows (t_main_checking) for the run directory, for the files a resume checks and for the
# case directory holding the run directory, under the rules of SYSTEM, the host's when empty. In
# the Windows rows the run directory and those files, or the case directory, have an ACL that
# grants other accounts what lets them change none of it: a deny ACE, an ACE inherit-only (IO),
# which applies only to entries made later, or, on a directory above, only the rights to add
# entries and to read.
for row in "modes as Git Bash shows every entry|755|644|755|" \
    "run directory as mktemp -d makes it, its files writable by their group|700|664|755|" \
    "parent writable by all, but sticky as /tmp is|700|600|1777|posix" \
    "Windows ACLs that deny others or grant them only inherit-only rights|755|644|755|windows" \
    "parent whose Windows ACL lets others only add entries and read|755|644|755|windows"; do
    IFS='|' read -r t_label t_run t_files t_parent t_system <<<"$row"
    t_new_case
    t_resumable_run_dir
    T_SYSTEM="$t_system"
    T_MODES=(["$RUN_DIR"]="$t_run" ["$T_CASE_DIR"]="$t_parent")
    for t_file in recovery owned deleted observed-created-B; do
        T_MODES["$RUN_DIR/$t_file"]="$t_files"
    done
    case "$t_label" in
        "Windows ACLs that deny"*)
            for t_entry in "$RUN_DIR" "$RUN_DIR"/{recovery,owned,deleted,observed-created-B}; do
                T_DACLS["$t_entry"]="D:(D;;FA;;;BU)(A;OICIIO;FA;;;BU)(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;$T_SID)"
            done
            ;;
        "parent whose Windows ACL"*)
            T_DACLS["$(t_win_path "$T_CASE_DIR")"]="D:(A;;FA;;;SY)(A;OICIID;FA;;;BA)(A;OICIID;0x1200a9;;;BU)(A;CIID;LC;;;BU)(A;CIID;DC;;;BU)"
            ;;
    esac
    T_OWNERS=()
    T_STEP_FAILS=""
    t_respond GET "$FLAG_URL" 200 "$T_FLAG_ON"
    t_respond DELETE "$ALERTS_URL/$ID2" 204
    t_respond DELETE "$ALERTS_URL/$ID3" 204
    t_run_sub t_main_checking --compose-file "$T_CASE_DIR/compose.yaml" --project et-test \
        --base-url "$T_RESUME_BASE" --resume-cleanup "$RUN_DIR"
    t_expect "$t_label: exit status and deleted list" "$T_STATUS|$(t_lines "$RUN_DIR/deleted")" \
        "0|$ID1 $ID2 $ID3"
done
T_MODES=()
t_conclude "$check"

check="main_resumeCleanupCreationEvidence_deletesOnlyOwnedIdsAWindowShowsCreated"
# ROW|FILE|OUTCOME: the one file of the run directory that shows ID2 created, none in the last
# row, and whether the resume sends ID2's DELETE or refuses it. Only the observed sets and kept
# output of runs A and B and the flag-off phase count, since the alerts found at start are
# reported, never owned. A refused id is left and never sent; the other owned ids are deleted.
for row in "observed set of run A|observed-created-A|sent" \
    "observed set of run B|observed-created-B|sent" \
    "observed set of the flag-off phase|observed-created-B-flag-off|sent" \
    "kept output of run A|A.log|sent" "kept output of run B|B.log|sent" \
    "kept output of the flag-off phase|B-flag-off.log|sent" \
    "observed set at start|observed-created-at-start|refused" \
    "kept output at start|at-start.log|refused" "no file||refused"; do
    IFS='|' read -r t_label t_file t_outcome <<<"$row"
    t_new_case
    t_resumable_run_dir
    printf '%s\n' "$ID1" "$ID3" >"$RUN_DIR/observed-created-B"
    case "$t_file" in
        "") ;;
        observed-created-*) echo "$ID2" >>"$RUN_DIR/$t_file" ;;
        *) t_visit_line v2 "Created alert [$ID2] threshold [1000000.12345672]" >>"$RUN_DIR/$t_file" ;;
    esac
    if [[ -n "$t_file" ]]; then
        chmod go-w "$RUN_DIR/$t_file"
    fi
    t_respond GET "$FLAG_URL" 200 '@flag'
    t_respond PUT "$FLAG_URL" 200 '@flag'
    t_respond DELETE "$ALERTS_URL/$ID2" 204
    t_respond DELETE "$ALERTS_URL/$ID3" 204
    t_run_sub t_resume --project et-test --base-url "$T_RESUME_BASE"
    t_deletes="$(grep '^DELETE ' "$STUB_DIR/http.calls" | join_lines)"
    if [[ "$t_outcome" == "sent" ]]; then
        t_expect "$t_label: exit status, DELETEs and deleted list" \
            "$T_STATUS|$t_deletes|$(t_lines "$RUN_DIR/deleted")" \
            "0|DELETE $ALERTS_URL/$ID2 DELETE $ALERTS_URL/$ID3|$ID1 $ID2 $ID3"
    else
        t_expect "$t_label: exit status, DELETEs and deleted list" \
            "$T_STATUS|$t_deletes|$(t_lines "$RUN_DIR/deleted")" \
            "1|DELETE $ALERTS_URL/$ID3|$ID1 $ID3"
        t_expect_line "$t_label: refusal" "$T_CASE_DIR/out" \
            "INFO cleanup refused alert $ID2: no kept output or observed set of run A, run B or the flag-off phase shows it created, never sent"
        t_expect_line "$t_label: ids deleted" "$T_CASE_DIR/out" \
            "INFO cleanup: 1 of 2 owned alerts deleted or already absent"
        t_expect_line "$t_label: cleanup verdict" "$T_CASE_DIR/out" \
            "FAIL cleanup: 1 owned alerts left in place"
        t_expect_no_match "$t_label: no resume command" "$T_CASE_DIR/out" '^INFO cleanup: to delete'
    fi
done
t_conclude "$check"

# t_resume_replacing_lists ARGS...: t_resume ARGS, for the subshell t_run_sub makes, with the run
# directory's owned list, deleted list and run B's observed set replaced, once the resume has
# checked and copied them and before its first Docker or HTTP call, by lists that own ID4 and ID5,
# show them created and record no deletion. The resume names the run directory RUN_HOME then.
t_resume_replacing_lists() {
    eval "t_resume_origin_bound() $(declare -f resume_origin_bound | sed 1d)"
    # shellcheck disable=SC2329 # Invoked by resume_cleanup.
    resume_origin_bound() {
        printf '%s\n' "$ID4" "$ID5" >"$RUN_HOME/owned.new"
        mv -f "$RUN_HOME/owned.new" "$RUN_HOME/owned"
        : >"$RUN_HOME/deleted"
        printf '%s\n' "$ID4" "$ID5" >"$RUN_HOME/observed-created-B"
        t_resume_origin_bound
    }
    t_resume "$@"
}

check="main_resumeCleanupListsReplacedAfterChecks_deletesOnlyWhatTheCheckedCopiesHold"
# The resume deletes from the copies it made of the lists it checked, which it leaves in the run
# directory, and records each deletion in the run directory's deleted list.
t_new_case
t_resumable_run_dir
t_respond GET "$FLAG_URL" 200 '@flag'
t_respond PUT "$FLAG_URL" 200 '@flag'
for t_id in "$ID2" "$ID3" "$ID4" "$ID5"; do
    t_respond DELETE "$ALERTS_URL/$t_id" 204
done
t_run_sub t_resume_replacing_lists --project et-test --base-url "$T_RESUME_BASE"
t_expect "exit status and DELETEs" "$T_STATUS|$(grep '^DELETE ' "$STUB_DIR/http.calls" | join_lines)" \
    "0|DELETE $ALERTS_URL/$ID2 DELETE $ALERTS_URL/$ID3"
if t_journal="$(compgen -G "$RUN_DIR/resume.*")"; then
    t_expect "checked copies kept" \
        "$(t_lines "$t_journal/owned")|$(t_lines "$t_journal/deleted")|$(t_lines "$t_journal/created")" \
        "$ID3 $ID1 $ID2 $ID1|$ID1|$ID1 $ID2 $ID3"
else
    t_reasons+=("checked copies kept: no $RUN_DIR/resume.* directory")
fi
t_expect "deleted list" "$(t_lines "$RUN_DIR/deleted")" "$ID2 $ID3"
t_conclude "$check"

check="main_resumeCleanupThroughTrustedLink_worksAtThePhysicalPath"
# The run directory named through a link only this user can change, to the case directory: the
# resume checks, copies and records at the physical path, which it names from then on.
t_new_case
t_resumable_run_dir
MSYS=winsymlinks:sys ln -s "$T_CASE_DIR" "$T_CASE_DIR/via"
t_expect "entry made" "$(t_entry_kind "$T_CASE_DIR/via")" symlink
t_respond GET "$FLAG_URL" 200 "$T_FLAG_ON"
t_respond DELETE "$ALERTS_URL/$ID2" 204
t_respond DELETE "$ALERTS_URL/$ID3" 204
t_run_sub main --compose-file "$T_CASE_DIR/compose.yaml" --project et-test --base-url "$T_RESUME_BASE" \
    --resume-cleanup "$T_CASE_DIR/via/run"
t_expect "exit status and deleted list" "$T_STATUS|$(t_lines "$RUN_DIR/deleted")" "0|$ID1 $ID2 $ID3"
t_expect_line "run dir named by its physical path" "$T_CASE_DIR/out" "INFO run dir $RUN_DIR"
t_expect "copies at the physical path" "$(compgen -G "$RUN_DIR/resume.*/owned" | wc -l)" 1
t_conclude "$check"

check="main_resumeCleanupWorkFiles_writtenOnlyInTheDirectoryItMakes"
# Each working file a resume writes, its requests' bodies, headers and errors, Docker's errors, the
# sorted lists and the ids it deletes, is planted in the run directory as a link to one file: the
# resume writes them all in the directory it makes, never through those links, and adds the ids it
# deletes to the run directory's own deleted list.
t_new_case
t_resumable_run_dir
echo planted >"$T_CASE_DIR/planted"
t_work_files=(body headers curl-error compose.log owned.sorted deleted.sorted to-delete)
for t_file in "${t_work_files[@]}"; do
    rm -f "$RUN_DIR/$t_file"
    MSYS=winsymlinks:sys ln -s "$T_CASE_DIR/planted" "$RUN_DIR/$t_file"
done
t_respond GET "$FLAG_URL" 200 '@flag'
t_respond PUT "$FLAG_URL" 200 '@flag'
t_respond DELETE "$ALERTS_URL/$ID2" 204
t_respond DELETE "$ALERTS_URL/$ID3" 204
t_run_sub t_resume --project et-test --base-url "$T_RESUME_BASE"
t_expect "exit status and deleted list" "$T_STATUS|$(t_lines "$RUN_DIR/deleted")" "0|$ID1 $ID2 $ID3"
t_expect "planted file untouched" "$(<"$T_CASE_DIR/planted")" planted
t_kinds=""
t_journal_kinds=""
t_journal="$(compgen -G "$RUN_DIR/resume.*")" || t_journal="$RUN_DIR/resume.?"
for t_file in "${t_work_files[@]}"; do
    t_kinds+="$t_file=$(t_entry_kind "$RUN_DIR/$t_file") "
    t_journal_kinds+="$t_file=$(t_entry_kind "$t_journal/$t_file") "
done
t_expect "planted links kept" "$t_kinds" \
    "body=symlink headers=symlink curl-error=symlink compose.log=symlink owned.sorted=symlink deleted.sorted=symlink to-delete=symlink "
t_expect "working files in the directory the resume made" "$t_journal_kinds" \
    "body=file headers=file curl-error=file compose.log=file owned.sorted=file deleted.sorted=file to-delete=file "
t_conclude "$check"

check="openResumedRunDir_realWindowsAcl_refusesRunDirOthersMayModify"
# The one case that reads a real Windows ACL, with whoami.exe and icacls.exe: the run directory
# grants the Users group modify access, as every directory under a folder that grants it does, so
# the resume is refused for it before any request. Skipped off Windows.
t_new_case
if [[ $T_HOST_WINDOWS -eq 1 ]]; then
    t_resumable_run_dir
    t_system="$(cygpath -u -S)"
    if MSYS2_ARG_CONV_EXCL='*' "$t_system/icacls.exe" "$(cygpath -w -- "$RUN_DIR")" \
        /grant '*S-1-5-32-545:(OI)(CI)M' /q >"$T_CASE_DIR/icacls.out" 2>&1; then
        T_REAL_ACL=1
        t_run_sub t_resume --project et-test --base-url "$T_RESUME_BASE"
        t_expect "exit status, message and requests" \
            "$T_STATUS|$(<"$T_CASE_DIR/err")|$(<"$STUB_DIR/http.calls")" \
            "2|Cannot resume the cleanup of $RUN_DIR: the run directory has a Windows ACL that lets an account other than this user, SYSTEM, Administrators or TrustedInstaller change it.|"
        T_REAL_ACL=0
    else
        t_reasons+=("icacls /grant failed: $(t_text "$(<"$T_CASE_DIR/icacls.out")")")
    fi
else
    echo "INFO $check: skipped: only Windows has Windows ACLs"
fi
t_conclude "$check"

check="main_resumeCleanup_deletesOnlyOwnedIdsNotDeletedAndRestoresFlag"
t_new_case
t_resumable_run_dir
echo "earlier verdict" >"$RUN_DIR/verdicts"
t_respond GET "$FLAG_URL" 200 '@flag'
t_respond PUT "$FLAG_URL" 200 '@flag'
t_respond DELETE "$ALERTS_URL/$ID2" 204
t_respond DELETE "$ALERTS_URL/$ID3" 404 '{"error":"not_found"}'
# A trailing slash on --base-url is the origin the record holds.
t_run_sub t_resume --project et-test --base-url "$T_RESUME_BASE/"
t_expect "exit status" "$T_STATUS" 0
t_expect "requests" "$(<"$STUB_DIR/http.calls")" "GET $FLAG_URL
GET $FLAG_URL
PUT $FLAG_URL {\"enabled\": true}
GET $FLAG_URL
DELETE $ALERTS_URL/$ID2
DELETE $ALERTS_URL/$ID3
PUT $FLAG_URL {\"enabled\": false}
GET $FLAG_URL"
t_expect_line "flag read" "$T_CASE_DIR/out" "PASS resume flag: enabled=false"
t_expect_line "ids left" "$T_CASE_DIR/out" \
    "INFO resume: 2 owned alerts of this run directory are not deleted yet"
t_expect_line "ids deleted" "$T_CASE_DIR/out" "INFO cleanup: 2 of 2 owned alerts deleted or already absent"
t_expect_line "flag restored" "$T_CASE_DIR/out" "INFO cleanup: flag $FLAG_ID restored to enabled=false"
t_expect_line "cleanup verdict" "$T_CASE_DIR/out" "PASS cleanup"
t_expect_line "summary" "$T_CASE_DIR/out" "SUMMARY 3 passed, 0 failed"
t_expect "deleted list" "$(t_lines "$RUN_DIR/deleted")" "$ID1 $ID2 $ID3"
# Besides check_tools's docker compose version, the only Docker calls are the two reads that bind
# --base-url to the project: no loadgen or database call.
t_calls="$(<"$STUB_DIR/docker.calls")"
t_expect "docker calls: the origin's two reads alone" "${t_calls#*$'\n'version$'\n'--$'\n'}" "MSYS_NO_PATHCONV=1
compose
-p
et-test
-f
$T_CASE_DIR/compose.yaml
ps
--status
running
--services
--
MSYS_NO_PATHCONV=1
compose
-p
et-test
-f
$T_CASE_DIR/compose.yaml
port
reverse-proxy
80
--"
t_expect_line "origin bound" "$T_CASE_DIR/out" \
    "INFO resume: reverse-proxy of project [et-test] has port 80 published at $T_RESUME_PUBLISHED, matching --base-url"
t_expect "earlier evidence" \
    "$(<"$RUN_DIR/verdicts")|$([[ -e "$RUN_DIR/loadgen-families.md" ]] && echo table || echo no table)" \
    "earlier verdict|no table"
# A second resume goes on from the deleted list: nothing is left, so it only reads the flag.
: >"$STUB_DIR/http.calls"
t_run_sub t_resume --project et-test --base-url "$T_RESUME_BASE"
t_expect "second resume: exit status and requests" "$T_STATUS|$(<"$STUB_DIR/http.calls")" \
    "0|GET $FLAG_URL"
t_expect_line "second resume: ids left" "$T_CASE_DIR/out" \
    "INFO resume: 0 owned alerts of this run directory are not deleted yet"
t_expect_line "second resume: cleanup verdict" "$T_CASE_DIR/out" "PASS cleanup"
t_conclude "$check"

check="main_resumeCleanupFlagUnreadable_exitsOneWithoutDeleting"
# ROW|ANSWER|REASON: the flag read's status and body, a 200 body being T_FLAG_OFF with one rule
# broken (t_flag_body), and the reason the check gives.
for row in "flag service fails|500 {\"error\":\"internal\"}|GET $FLAG_ID gave status 500" \
    "enabled a string|200 $(t_flag_body '.enabled = "false"')|GET $FLAG_ID gave status 200 with a reply that is not the flag: enabled is not a boolean" \
    "another flag|200 $(t_flag_body '.id = "other"')|GET $FLAG_ID gave status 200 with a reply that is not the flag: id is not $FLAG_ID"; do
    IFS='|' read -r t_label t_answer t_reason <<<"$row"
    t_new_case
    t_resumable_run_dir
    t_respond GET "$FLAG_URL" "${t_answer%% *}" "${t_answer#* }"
    t_respond DELETE "$ALERTS_URL/$ID2" 204
    t_run_sub t_resume --project et-test --base-url "$T_RESUME_BASE"
    t_expect "$t_label: exit status and requests" "$T_STATUS|$(<"$STUB_DIR/http.calls")" "1|GET $FLAG_URL"
    t_expect_line "$t_label: verdict" "$T_CASE_DIR/out" "FAIL resume flag: $t_reason; nothing was deleted"
    t_expect_line "$t_label: summary" "$T_CASE_DIR/out" "SUMMARY 1 passed, 1 failed"
    t_expect "$t_label: deleted list" "$(t_lines "$RUN_DIR/deleted")" "$ID1"
done
t_conclude "$check"

# t_resume_with_unwritable_ledger ARGS...: t_resume ARGS, for the subshell t_run_sub makes, with
# the sorted owned list in the directory the resume works in, its RUN_DIR then, made a directory,
# so it cannot be written, once the resume has checked and copied the run directory's files.
t_resume_with_unwritable_ledger() {
    eval "t_resume_origin_bound() $(declare -f resume_origin_bound | sed 1d)"
    # shellcheck disable=SC2329 # Invoked by resume_cleanup.
    resume_origin_bound() {
        rm -f "$RUN_DIR/owned.sorted"
        mkdir "$RUN_DIR/owned.sorted"
        t_resume_origin_bound
    }
    t_resume "$@"
}

check="main_resumeCleanupLedgerUnwritable_printsNoCountAndFailsCleanup"
# The sorted owned list cannot be written, here because it is a directory, so remaining_owned
# fails: the resume prints no count of the ids left, and cleanup deletes none, switches no flag
# and fails on the lists, printing the resume command again.
t_new_case
t_resumable_run_dir
t_respond GET "$FLAG_URL" 200 '@flag'
t_respond PUT "$FLAG_URL" 200 '@flag'
t_respond DELETE "$ALERTS_URL/$ID2" 204
t_respond DELETE "$ALERTS_URL/$ID3" 204
t_run_sub t_resume_with_unwritable_ledger --project et-test --base-url "$T_RESUME_BASE"
t_expect "exit status and requests" "$T_STATUS|$(<"$STUB_DIR/http.calls")" "1|GET $FLAG_URL"
t_expect_line "flag read" "$T_CASE_DIR/out" "PASS resume flag: enabled=false"
t_expect_no_match "no count of the ids left" "$T_CASE_DIR/out" '^INFO resume: .*owned alerts'
t_expect_line "cleanup verdict" "$T_CASE_DIR/out" \
    "FAIL cleanup: owned-alert lists of the run dir could not be read or written, owned alerts not deleted"
printf -v t_line 'INFO cleanup: to delete the owned alerts left, and only those, run: %s --project %q --base-url %q --compose-file %q --resume-cleanup %q' \
    scripts/portfolio-insights/loadgen-check.sh et-test "$T_RESUME_BASE" "$T_CASE_DIR/compose.yaml" \
    "$RUN_DIR"
t_expect_line "resume command" "$T_CASE_DIR/out" "$t_line"
t_expect_line "summary" "$T_CASE_DIR/out" "SUMMARY 2 passed, 1 failed"
t_expect "deleted list" "$(t_lines "$RUN_DIR/deleted")" "$ID1"
t_conclude "$check"

check="main_resumeCleanupOriginServedByProject_proceeds"
# ROW|BASE|PUBLISHED: --base-url, and where the project's reverse-proxy has its port 80 published
# as docker compose port prints it, IPv6 hosts unbracketed.
for row in "wildcard binding, localhost|http://localhost:20480|0.0.0.0:20480" \
    "IPv6 wildcard binding, [::1]|http://[::1]:20480|:::20480" \
    "IPv4 wildcard binding, [::1]|http://[::1]:20480|0.0.0.0:20480" \
    "IPv6 wildcard binding, 127.0.0.1|http://127.0.0.1:20480|:::20480" \
    "loopback binding, localhost|http://localhost:20480|127.0.0.1:20480" \
    "IPv6 loopback binding, localhost in capitals|http://LOCALHOST:20480|::1:20480" \
    "binding on the address the base URL names|http://192.0.2.10:20480|192.0.2.10:20480" \
    "default http port|http://127.0.0.1|0.0.0.0:80" \
    "default https port|https://localhost|0.0.0.0:443"; do
    IFS='|' read -r t_label t_base t_published <<<"$row"
    t_new_case
    t_resumable_run_dir "$t_base" "$t_published"
    t_respond GET "$FLAG_URL" 200 "$T_FLAG_ON"
    t_respond DELETE "$ALERTS_URL/$ID2" 204
    t_respond DELETE "$ALERTS_URL/$ID3" 204
    t_run_sub t_resume --project et-test --base-url "$t_base"
    t_expect "$t_label: exit status and deleted list" "$T_STATUS|$(t_lines "$RUN_DIR/deleted")" \
        "0|$ID1 $ID2 $ID3"
    t_expect_line "$t_label: origin bound" "$T_CASE_DIR/out" \
        "INFO resume: reverse-proxy of project [et-test] has port 80 published at $t_published, matching --base-url"
done
t_conclude "$check"

check="main_resumeCleanupOriginNotShownToBeProjects_exitsTwoBeforeAnyRequest"
for row in "reverse-proxy not running in --project" "running services unreadable" \
    "port call fails" "port call cut off" "no HOST:PORT printed" "published host not an address" \
    "published port differs" "default port differs" "non-loopback base URL host, wildcard binding" \
    "IPv4 loopback base URL, IPv6 loopback binding" "binding on another host address"; do
    t_new_case
    t_base="$T_RESUME_BASE"
    t_published="$T_RESUME_PUBLISHED"
    t_reason="port 80 of reverse-proxy in --project is published on a host address that --base-url is not shown to reach"
    case "$row" in
        "published host not an address") t_published="localhost:20480" ;;
        "published port differs") t_published="0.0.0.0:20481" ;;
        "default port differs") t_base="http://localhost" ;;
        "non-loopback base URL host, wildcard binding") t_base="http://192.0.2.10:20480" ;;
        "IPv4 loopback base URL, IPv6 loopback binding")
            t_base="http://127.0.0.1:20480"
            t_published="::1:20480"
            ;;
        "binding on another host address") t_published="192.0.2.10:20480" ;;
    esac
    t_resumable_run_dir "$t_base" "$t_published"
    t_respond GET "$FLAG_URL" 200 "$T_FLAG_ON"
    t_respond DELETE "$ALERTS_URL/$ID2" 204
    t_respond DELETE "$ALERTS_URL/$ID3" 204
    case "$row" in
        "reverse-proxy not running in --project")
            # The origin is another project's: this one runs no reverse proxy.
            printf '%s\n' broker-service db db-adapter feature-flag-service >"$STUB_DIR/running"
            t_reason="reverse-proxy is not running in --project, so the stack at --base-url may be another project's"
            ;;
        # Docker's errors go to compose.log in the directory the resume works in (@JOURNAL@).
        "running services unreadable")
            STUB_PS_STATUS=1
            t_reason="listing the running services of --project failed, exit 1 (see @JOURNAL@/compose.log)"
            ;;
        "port call fails")
            STUB_PORT_STATUS=1
            t_reason="reading where --project publishes port 80 of reverse-proxy failed, exit 1 (see @JOURNAL@/compose.log)"
            ;;
        "port call cut off")
            STUB_PORT_STATUS=124
            t_reason="reading where --project publishes port 80 of reverse-proxy timed out after $DOCKER_CALL_TIMEOUT_SECONDS s (Docker did not answer)"
            ;;
        "no HOST:PORT printed" | "published host not an address")
            if [[ "$row" == "no HOST:PORT printed" ]]; then
                : >"$STUB_DIR/port.reverse-proxy"
            fi
            t_reason="docker compose port printed no HOST:PORT for port 80 of reverse-proxy in --project"
            ;;
        "published port differs" | "default port differs")
            t_reason="port 80 of reverse-proxy in --project is published on another port than --base-url names"
            ;;
    esac
    t_run_sub t_resume --project et-test --base-url "$t_base"
    t_journal="$(compgen -G "$RUN_DIR/resume.*")" || t_journal="$RUN_DIR/resume.?"
    t_expect "$row" "$T_STATUS|$(<"$T_CASE_DIR/err")|$(<"$STUB_DIR/http.calls")|$(t_lines "$RUN_DIR/deleted")" \
        "2|Cannot resume the cleanup of $RUN_DIR: ${t_reason//@JOURNAL@/$t_journal}.||$ID1"
    if [[ "$row" == "port call fails" ]]; then
        t_expect_line "$row: Docker's error kept in compose.log" "$t_journal/compose.log" \
            'service "reverse-proxy" is not running'
        t_expect "$row: no compose.log in the run directory" "$(t_entry_kind "$RUN_DIR/compose.log")" absent
    fi
done
t_conclude "$check"

check="main_resumeCleanupRunLockHeld_failsBeforeFlagReadAndKeepsTheLock"
# Another run on the project holds its lock, with an owner file as acquire_run_lock writes it: the
# resume stops at the lock, before it reads the flag or deletes anything, and leaves that run's
# lock as it was.
t_new_case
t_resumable_run_dir
mkdir "$(t_lock_dir)"
t_owner_fields >"$(t_lock_dir)/owner"
t_respond GET "$FLAG_URL" 200 "$T_FLAG_OFF"
t_respond PUT "$FLAG_URL" 200 '@flag'
t_respond DELETE "$ALERTS_URL/$ID2" 204
t_respond DELETE "$ALERTS_URL/$ID3" 204
t_run_sub t_resume --project et-test --base-url "$T_RESUME_BASE"
t_expect "exit status and requests" "$T_STATUS|$(<"$STUB_DIR/http.calls")" "1|"
t_expect_line "verdict" "$T_CASE_DIR/out" \
    "FAIL run lock: $(t_refusal "started 2026-01-01T00:00:00Z, pid 1, host other-host.invalid, run dir /tmp/pi-loadgen.AbC123")"
t_expect_line "summary" "$T_CASE_DIR/out" "SUMMARY 0 passed, 1 failed"
t_expect_no_match "no flag read, cleanup or release" "$T_CASE_DIR/out" '^PASS |^INFO cleanup|resume flag'
t_expect "deleted list" "$(t_lines "$RUN_DIR/deleted")" "$ID1"
t_expect "holder's lock kept" "$(t_lock_presence "$(t_lock_dir)")|$(<"$(t_lock_dir)/owner")" \
    "present|$(t_owner_fields)"
t_conclude "$check"

check="main_resumeCleanup_runLock_releasedOnEveryEnd"
# ROW|STATUS|BODY|EXIT: the flag read answers STATUS with BODY, @flag being the flag off, so that
# cleanup takes over and deletes, and the resume exits EXIT. Either way the resume takes the
# project's lock under the case's LOCK_ROOT, never under the /tmp the script names, and releases
# it: through cleanup, or through resume_exit when it ends at the flag read.
for row in "cleanup ran|200|@flag|0" "flag read failed|500|{\"error\":\"internal\"}|1"; do
    IFS='|' read -r t_label t_status t_body t_exit <<<"$row"
    t_new_case
    t_resumable_run_dir
    t_respond GET "$FLAG_URL" "$t_status" "$t_body"
    t_respond PUT "$FLAG_URL" 200 '@flag'
    t_respond DELETE "$ALERTS_URL/$ID2" 204
    t_respond DELETE "$ALERTS_URL/$ID3" 204
    t_run_sub t_resume --project et-test --base-url "$T_RESUME_BASE"
    t_expect "$t_label: exit status" "$T_STATUS" "$t_exit"
    t_expect_line "$t_label: lock taken under LOCK_ROOT" "$T_CASE_DIR/out" \
        "PASS run lock: $T_CASE_DIR/pi-loadgen-check.et-test.lock"
    t_expect_line "$t_label: released" "$T_CASE_DIR/out" "INFO cleanup: run lock $(t_lock_dir) released"
    t_expect "$t_label: lock removed" "$(t_lock_presence "$(t_lock_dir)")" absent
    t_expect "$t_label: no lock under /tmp" "$(t_lock_presence /tmp/pi-loadgen-check.et-test.lock)" absent
done
t_conclude "$check"

check="cleanup_alertsLeft_printsResumeCommandOnlyForIdsLeft"
# ROW: which owned alerts cleanup leaves, and the Compose files of the run.
for row in "one left" "one left, compose file with a space" "only a refused line left" "none left"; do
    t_new_case
    FLAG_INITIAL="true"
    t_respond GET "$FLAG_URL" 200 "$T_FLAG_ON"
    t_respond DELETE "$ALERTS_URL/$ID1" 500 '{"error":"internal"}'
    t_respond DELETE "$ALERTS_URL/$ID2" 204
    t_extra=""
    case "$row" in
        "one left") printf '%s\n' "$ID1" "$ID2" >"$RUN_DIR/owned" ;;
        "one left, compose file with a space")
            printf '%s\n' "$ID1" "$ID2" >"$RUN_DIR/owned"
            COMPOSE_FILES=("compose.dev.yaml" "my override.yaml")
            t_extra=" --compose-file my\\ override.yaml"
            ;;
        "only a refused line left") printf '%s\n' "not-an-id" "$ID2" >"$RUN_DIR/owned" ;;
        "none left") printf '%s\n' "$ID2" >"$RUN_DIR/owned" ;;
    esac
    t_run_sub t_exit_through_cleanup 0
    printf -v t_line '%s%s --resume-cleanup %q' \
        "INFO cleanup: to delete the owned alerts left, and only those, run: scripts/portfolio-insights/loadgen-check.sh --project et-test --base-url http://stub.invalid --compose-file compose.dev.yaml" \
        "$t_extra" "$RUN_DIR"
    case "$row" in
        "one left"*)
            t_expect_line "$row: command" "$T_CASE_DIR/out" "$t_line"
            t_expect_line "$row: verdict" "$T_CASE_DIR/out" "FAIL cleanup: 1 owned alerts left in place"
            ;;
        "only a refused line left")
            t_expect_no_match "$row: command" "$T_CASE_DIR/out" '^INFO cleanup: to delete'
            t_expect_line "$row: verdict" "$T_CASE_DIR/out" "FAIL cleanup: 1 owned alerts left in place"
            ;;
        "none left")
            t_expect_no_match "$row: command" "$T_CASE_DIR/out" '^INFO cleanup: to delete'
            t_expect_line "$row: verdict" "$T_CASE_DIR/out" "PASS cleanup"
            ;;
    esac
done
t_conclude "$check"

check="cleanup_leftThenResumed_resumeDeletesOnlyTheIdLeft"
# A run's cleanup leaves ID1 while the broker fails; the resume after the broker recovers sends
# one DELETE, of ID1, and passes.
t_new_case
t_resumable_run_dir
: >"$RUN_DIR/deleted"
printf '%s\n' "$ID1" "$ID2" >"$RUN_DIR/owned"
FLAG_INITIAL="true"
t_respond GET "$FLAG_URL" 200 "$T_FLAG_ON"
t_respond DELETE "$ALERTS_URL/$ID2" 204
t_respond_transient DELETE "$ALERTS_URL/$ID1" 3
t_respond DELETE "$ALERTS_URL/$ID1" 204
t_run_sub t_exit_through_cleanup 0
t_expect "run: exit status and deleted list" "$T_STATUS|$(t_lines "$RUN_DIR/deleted")" "1|$ID2"
: >"$STUB_DIR/http.calls"
t_run_sub t_resume --project et-test --base-url "$T_RESUME_BASE"
t_expect "resume: exit status and requests" "$T_STATUS|$(<"$STUB_DIR/http.calls")" "0|GET $FLAG_URL
GET $FLAG_URL
DELETE $ALERTS_URL/$ID1"
t_expect "resume: deleted list" "$(t_lines "$RUN_DIR/deleted")" "$ID2 $ID1"
t_expect_line "resume: cleanup verdict" "$T_CASE_DIR/out" "PASS cleanup"
t_conclude "$check"

echo "SUMMARY ${cases_passed} passed, ${cases_failed} failed"
if [[ $cases_failed -ne 0 ]]; then
    exit 1
fi
