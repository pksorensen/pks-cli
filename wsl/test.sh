#!/bin/bash
# Tests the finished tar.gz the way WSL gets it: imported, with no image ENV left.
#   wsl/test.sh <agentics-runner_<version>_amd64.tar.gz>
# Needs Docker with --privileged and internet. pks itself is replaced by a stand-in for the sign-in
# steps, so no account is used.
set -u # no pipefail: grep -q closes the pipe early, and that is not an error
[ -f "${1:-}" ] || { sed -n '3p' "$0" >&2; exit 2; }
version=$(basename "$1" | sed -E 's/^agentics-runner_(.*)_amd64\.tar\.gz$/\1/')
name=agentics-runner-test-$$
trap 'docker rm -fv "$name" >/dev/null 2>&1; docker image rm -f "$name:t" >/dev/null 2>&1' EXIT
docker import "$1" "$name:t" >/dev/null || exit 1
# Docker needs a real file system under its data; WSL gives it an ext4 disk.
docker run -d --privileged --name "$name" -v /var/lib/docker -v /var/lib/containerd "$name:t" /bin/sleep infinity >/dev/null || exit 1

failed=0
X() { docker exec "$name" /usr/bin/env -i "$@"; }
sh_() { X /bin/bash -c "export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin HOME=/root; $1"; }
check() { if eval "$2"; then echo "ok    $1"; else echo "FEJL  $1"; failed=1; fi; }
screen() { sh_ "tmux capture-pane -p -J -S -200 -t $1"; }
# open <tmux session> <project>: a real terminal, like the PowerShell window
open() { sh_ "tmux kill-session -t $1 2>/dev/null; tmux new-session -d -s $1 -x 120 -y 50 'env -i TERM=xterm-256color /usr/local/bin/agentics-runner start ${2:-}; echo EXIT=\$?; sleep 600'"; }
keys() { sh_ "tmux send-keys -t $1 $2"; }
wait_for() { for _ in $(seq "${3:-60}"); do screen "$1" | grep -qF -- "$2" && return 0; sleep 1; done; echo "--- skærm $1, venter på: $2"; screen "$1" | grep -v '^ *$'; return 1; }
calls() { sh_ 'cat /root/calls 2>/dev/null; rm -f /root/calls' | paste -sd'|'; }

echo "== Filer"
check "version $version" '[ "$(sh_ "cat /etc/agentics-runner-release")" = "$version" ]'
check "pks svarer med samme version" 'sh_ "pks --no-logo --version </dev/null" | grep -qE "^${version//./\\.}(\+|$)"'
check "pks kender claude-login --check og unregister --all" \
    'sh_ "pks --no-logo agentics runner claude-login --help" | grep -q -- --check && sh_ "pks --no-logo agentics runner unregister --help" | grep -q -- --all'
check "wsl.conf har ingen [boot]" '! sh_ "cat /etc/wsl.conf" | grep -qiE "^\[boot\]|^command"'
check "wsl.conf slår drev og Windows-programmer fra" '[ "$(sh_ "grep -c \"^enabled = false\" /etc/wsl.conf")" = 2 ]'
check "devcontainer-erstatning" '[ "$(sh_ "devcontainer --version")" = 0.80.3 ]'

echo "== Docker fra tomt miljø"
docker exec -d "$name" /usr/bin/env -i /usr/local/bin/start-dockerd
for _ in $(seq 60); do sh_ "docker info" >/dev/null 2>&1 && break; sleep 1; done
check "docker info" 'sh_ "docker info" >/dev/null 2>&1 || { sh_ "tail -n 20 /var/log/dockerd.log"; false; }'
check "en container med åben port kører" 'sh_ "docker run --rm -p 18080:80 hello-world" | grep -q "Hello from Docker"'
sh_ 'pkill -x dockerd; while pgrep -x dockerd >/dev/null; do sleep 0.2; done; mkdir -p /run/docker; echo 1 > /var/run/docker.pid'

echo "== Guiden (med en stand-in for pks)"
docker exec -i "$name" /bin/bash -c 'mv /usr/local/bin/pks /usr/local/bin/pks.real; cat > /usr/local/bin/pks; chmod 755 /usr/local/bin/pks' <<'PKS'
#!/bin/bash
d=/root/.pks-cli; mkdir -p $d
[ "$1" = --no-logo ] && shift
echo "$*" >> /root/calls
case "$*" in
    'agentics init --no-browser') echo LINK; [ ! -e /root/hang ] || sleep 600; echo '{}' > $d/agentics-auth.json ;;
    'agentics projects') [ ! -e /root/expired ] || { rm /root/expired; exit 2; }
        cat /root/projects ;;
    *'claude-login'*'--check') [ -e /root/claude ] ;;
    *'claude-login'*) read -rp 'Paste code: ' c; [ "$c" = good ] && touch /root/claude ;;
    *'runner run'*) [ ! -e /root/refuse ] || { echo refused; exit 1; }
        [ ! -e /root/dead ] || { echo dead; exit 77; }
        echo '{"registrations":[{"owner":"Demo","project":"side"}]}' > $d/agentics-runners.json
        trap 'docker info >/dev/null 2>&1 && echo DOCKER-UP; exit 0' INT; echo POLLING; while :; do sleep 0.2; done ;;
    *'unregister demo/side') echo '{"registrations":[]}' > $d/agentics-runners.json; rm -f /root/dead ;;
    *'unregister --all') [ ! -e /root/offline ] || exit 1; echo '{"registrations":[]}' > $d/agentics-runners.json ;;
esac
PKS
for bad in '' demo 'demo/side;id' 'demo/../x' '-a/b' 'a/b/c' 'demo/$(id)'; do
    check "afviser projektet \"$bad\"" '! docker exec "$name" /usr/bin/env -i /usr/local/bin/agentics-runner start "$bad" >/dev/null 2>&1 && [ -z "$(calls)" ]'
done

sh_ 'mkdir -p /root/.pks-cli; echo "{\"other\":\"kept\"}" > /root/.pks-cli/settings.json'
Q='Accepterer du det'
open a demo/side
check "advarslen er på dansk" 'wait_for a "$Q" && screen a | grep -q "AI kan lave fejl"'
keys a C-c
check "Ctrl+C ved spørgsmålet virker uden Enter" 'wait_for a EXIT=130 10'
for no in n '' nix; do
    open a demo/side; wait_for a "$Q"; keys a "$no Enter"
    check "\"$no\" er ikke et ja" 'wait_for a EXIT=1 && screen a | grep -q "accepterede ikke" && ! sh_ "grep -q acknowledged /root/.pks-cli/settings.json"'
done
check "pks er ikke spurgt om noget endnu" '[ -z "$(calls)" ]'

open a demo/side; wait_for a "$Q" && keys a 'j Enter'
wait_for a 'Paste code' && keys a 'bad Enter'
check "forkert kode: prøv igen" 'wait_for a "prøve igen med et nyt link"'
check "andre indstillinger er bevaret, og kun root kan læse dem" 'sh_ "grep -q kept /root/.pks-cli/settings.json" && [ "$(sh_ "stat -c %a /root/.pks-cli/settings.json")" = 600 ]'
check "den rigtige pks spørger ikke igen" 'sh_ "timeout 60 pks.real --version </dev/null 2>&1" | grep -qv "accept these terms" && ! sh_ "timeout 60 pks.real --version </dev/null 2>&1" | grep -qi "disclaimer"'
keys a C-c
check "Ctrl+C mellem to forsøg virker" 'wait_for a EXIT=130 10'
open a demo/side
for n in 1 2 3; do
    for _ in $(seq 30); do [ "$(screen a | grep -c "Paste code")" -ge $n ] && break; sleep 0.5; done
    keys a 'bad Enter'
    [ $n = 3 ] || { for _ in $(seq 30); do [ "$(screen a | grep -c "prøve igen med et nyt link")" -ge $n ] && break; sleep 0.5; done; keys a Enter; }
done
check "tre forkerte koder forklares" 'wait_for a EXIT=1 && screen a | grep -q "claude.ai i din browser"'
calls >/dev/null

open a demo/side; wait_for a 'Paste code' && keys a 'good Enter'
check "så når den frem til runneren" 'wait_for a POLLING'
check "og springer det færdige over" '[ "$(calls)" = "agentics runner claude-login --local --project demo/side --check|agentics runner claude-login --local --project demo/side|agentics runner run --project demo/side --no-prompt" ]'
open b DEMO/side
check "samme projekt i to vinduer afvises" 'wait_for b EXIT=1 && screen b | grep -q "allerede i et andet vindue"'
keys a C-c
check "Ctrl+C slutter pænt" 'wait_for a EXIT=0 && screen a | grep -q "Var en opgave i gang"'
check "Docker lever, mens pks rydder op" 'screen a | grep -q DOCKER-UP'
calls >/dev/null

open a demo/side
check "næste start spørger ikke om noget" 'wait_for a POLLING && [ "$(calls)" = "agentics runner claude-login --local --project demo/side --check|agentics runner run --project demo/side --no-prompt" ]'
keys a C-c; wait_for a EXIT=0

calls >/dev/null; sh_ 'touch /root/dead'
open a demo/side
check "afvist token: runneren oprettes igen uden nyt login" 'wait_for a POLLING && [ "$(calls)" = "agentics runner claude-login --local --project demo/side --check|agentics runner run --project demo/side --no-prompt|agentics runner unregister demo/side|agentics runner run --project demo/side --no-prompt" ]'
keys a C-c; wait_for a EXIT=0
sh_ 'touch /root/dead; rm /root/.pks-cli/agentics-auth.json'
open a demo/side
check "afvist token uden gemt login: ét login, så kører den" 'wait_for a POLLING && [ "$(calls | grep -o "agentics init" | wc -l)" = 1 ]'
keys a C-c; wait_for a EXIT=0

sh_ 'touch /root/refuse; rm /root/.pks-cli/agentics-runners.json'
open a demo/side
check "afvist runner: nyt login én gang, så besked" 'wait_for a EXIT=1 && screen a | grep -q "kunne ikke oprettes til" && [ "$(calls | grep -o "agentics init" | wc -l)" = 1 ] && ! sh_ "test -e /root/.pks-cli/agentics-auth.json"'
sh_ 'rm /root/refuse; touch /root/hang'
open a demo/side; wait_for a LINK && keys a C-c
check "Ctrl+C under login" 'wait_for a EXIT=130 && screen a | grep -q "Du stoppede, før alt var klar"'

echo "== Vælg projekt"
sh_ 'printf "demo/vinter\tVinterklargøring\ndemo/side\tForårseftersyn\ndemo/kunder\tKunder\n" > /root/projects; rm -f /root/hang /root/.pks-cli/agentics-*'; calls >/dev/null
open a
check "uden projekt: login først, så listen" 'wait_for a "Projekt:" && screen a | grep -q "1  Forårseftersyn  (demo/side)" && [ "$(calls)" = "agentics init --no-browser|agentics projects" ]'
keys a '9 Enter'
check "forkert nummer" 'wait_for a "ikke på listen"'
keys a 'findes-ikke Enter'
check "ukendt navn" 'wait_for a "ikke et projekt med det navn"'
keys a 'er Enter'
check "flere hits giver en kort liste" 'wait_for a "2  Kunder"'
keys a '1 Enter'
check "nummeret vælger projektet" 'wait_for a POLLING && screen a | grep -q "Agentics Runner til demo/side"'
keys a C-c; wait_for a EXIT=0
sh_ 'touch /root/expired'; calls >/dev/null
open a
check "udløbet login: log ind igen, og husk sidste projekt" 'wait_for a "vælger du demo/side igen" && [ "$(calls)" = "agentics projects|agentics init --no-browser|agentics projects" ]'
keys a Enter
check "kun Enter vælger det sidste" 'wait_for a POLLING'
keys a C-c; wait_for a EXIT=0
open a; wait_for a 'Projekt:'; keys a "'https://agentics.dk/da/p/anna/delt/assembly-lines' Enter"
check "adressen på et delt projekt virker" 'wait_for a "Agentics Runner til anna/delt"'
keys a C-c; wait_for a EXIT=
sh_ ': > /root/projects; rm -f /root/.pks-cli/agentics-last-project'
open a
check "ingen projekter forklares" 'wait_for a "Du har ingen projekter endnu"'
sh_ 'printf "demo/ny\tNy side\n" > /root/projects'; keys a Enter
check "og listen hentes igen" 'wait_for a "1  Ny side"'
keys a C-c
check "Ctrl+C ved listen" 'wait_for a EXIT=130 10'

echo "== Fjern"
fjern() { docker exec "$name" /usr/bin/env -i /usr/local/bin/agentics-runner fjern; }
sh_ 'rm -f /root/.pks-cli/agentics-runners.json'; calls >/dev/null
check "intet at fjerne" 'fjern | grep -q "ikke forbundet til et projekt" && [ -z "$(calls)" ]'
sh_ 'echo "{\"registrations\":[{\"owner\":\"demo\",\"project\":\"side\"}]}" > /root/.pks-cli/agentics-runners.json; touch /root/offline'
check "uden forbindelse: besked og exit 0" 'out=$(fjern) && grep -q "kunne ikke fjernes" <<<"$out"'
sh_ 'rm /root/offline'
check "fjerner runneren" 'out=$(fjern) && grep -q "er fjernet" <<<"$out"'

[ $failed -eq 0 ] && echo "Alt bestået" || echo "Mindst én test fejlede"
exit $failed
