#!/usr/bin/env bash
# Starts a real upsd with dummy-ups for NutSharp's real-server tests, on Linux with NUT's packages
# (apt-get install nut-server libnss3-tools), and controls it for the tests that stop or pause its processes.
#
#   start-upsd.sh [start]     start, and print the variables the tests read (KEY=value lines, for $GITHUB_ENV)
#   start-upsd.sh stop
#   start-upsd.sh pause-driver|resume-driver|stop-driver|start-driver <ups>
#   start-upsd.sh restart-upsd
#
# Everything lives in $NUTSHARP_UPSD_WORK (/tmp/nutsharp-upsd); upsd listens on 127.0.0.1:$NUTSHARP_UPSD_PORT (34930)
# only, with a self-signed certificate for STARTTLS. Runs as the current user; no NUT service is touched.
set -euo pipefail

here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
work=${NUTSHARP_UPSD_WORK:-/tmp/nutsharp-upsd}
port=${NUTSHARP_UPSD_PORT:-34930}
export NUT_CONFPATH=$work/etc NUT_STATEPATH=$work/state NUT_ALTPIDPATH=$work/state

find_first() { for f in "$@"; do if [ -x "$f" ]; then echo "$f"; return; fi; done; echo "NUT isn't installed: none of $*" >&2; exit 1; }
upsd() { find_first /usr/sbin/upsd /sbin/upsd /usr/local/ups/sbin/upsd; }
dummy_ups() { find_first /lib/nut/dummy-ups /usr/lib/nut/dummy-ups /usr/libexec/nut/dummy-ups /usr/local/ups/bin/dummy-ups; }

start_driver() { nohup "$(dummy_ups)" -a "$1" -F >>"$work/$1.log" 2>&1 & echo $! >"$work/pid.$1"; }
start_upsd() { nohup "$(upsd)" -F >>"$work/upsd.log" 2>&1 & echo $! >"$work/pid.upsd"; }

stop_process() {
    local file=$work/pid.$1
    [ -f "$file" ] || return 0
    local pid
    pid=$(cat "$file")
    kill -CONT "$pid" 2>/dev/null || true
    kill "$pid" 2>/dev/null || true
    for _ in $(seq 50); do kill -0 "$pid" 2>/dev/null || break; sleep 0.1; done
    rm -f "$file"
}

wait_for_upsd() {
    for _ in $(seq 100); do
        if (exec 3<>"/dev/tcp/127.0.0.1/$port") 2>/dev/null; then return 0; fi
        sleep 0.1
    done
    echo "upsd isn't listening on port $port:" >&2
    tail -n 30 "$work/upsd.log" >&2
    exit 1
}

make_certificate() {
    local etc=$work/etc
    openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj "/CN=localhost" \
        -addext "subjectAltName=IP:127.0.0.1,DNS:localhost" -keyout "$etc/key.pem" -out "$etc/cert.pem" 2>/dev/null
    # upsd is built with OpenSSL or with NSS, which want the certificate in different forms.
    if ldd "$(upsd)" | grep -q libnss3; then
        mkdir -p "$etc/certdb"
        certutil -N -d "sql:$etc/certdb" --empty-password
        openssl pkcs12 -export -in "$etc/cert.pem" -inkey "$etc/key.pem" -name upsd -passout pass: -out "$etc/upsd.p12"
        pk12util -i "$etc/upsd.p12" -d "sql:$etc/certdb" -W '' >/dev/null
        printf 'CERTPATH %s\nCERTIDENT "upsd" ""\n' "$etc/certdb" >>"$etc/upsd.conf"
    else
        cat "$etc/cert.pem" "$etc/key.pem" >"$etc/upsd.pem"
        chmod 600 "$etc/upsd.pem"
        printf 'CERTFILE %s\n' "$etc/upsd.pem" >>"$etc/upsd.conf"
    fi
    openssl x509 -in "$etc/cert.pem" -outform der | sha256sum | cut -d' ' -f1
}

start() {
    stop
    mkdir -p "$work/etc" "$work/state"
    cp "$here"/ups.conf "$here"/upsd.users "$here"/*.dev "$here"/*.seq "$work/etc/"
    chmod 600 "$work/etc/upsd.users"
    printf 'MODE=standalone\n' >"$work/etc/nut.conf"
    printf 'LISTEN 127.0.0.1 %s\nMAXAGE 5\n' "$port" >"$work/etc/upsd.conf"
    local sha256
    sha256=$(make_certificate)

    for ups in office steady stale; do start_driver "$ups"; done
    sleep 2
    start_upsd
    wait_for_upsd
    echo "$("$(upsd)" -V 2>&1 | head -n 1), on 127.0.0.1:$port" >&2

    echo "NUTSHARP_TEST_SERVER=127.0.0.1:$port"
    echo "NUTSHARP_TEST_SERVER_CERT_SHA256=$sha256"
    echo "NUTSHARP_TEST_SERVER_CONTROL=$here/start-upsd.sh"
}

stop() {
    [ -d "$work" ] || return 0
    stop_process upsd
    for ups in office steady stale; do stop_process "$ups"; done
}

case "${1:-start}" in
    start) start ;;
    stop) stop ;;
    pause-driver) kill -STOP "$(cat "$work/pid.$2")" ;;
    resume-driver) kill -CONT "$(cat "$work/pid.$2")" ;;
    stop-driver) stop_process "$2" ;;
    start-driver) start_driver "$2" ;;
    restart-upsd) stop_process upsd; start_upsd; wait_for_upsd ;;
    *) echo "Unknown: $1" >&2; exit 2 ;;
esac
