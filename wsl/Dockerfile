# The root file system of the AgenticsRunner WSL distro. build.sh exports it as a tar.gz that
# `wsl --import` takes. ENV and CMD do not survive that export, so nothing here may rely on them.
FROM debian:trixie-slim
RUN apt-get update && apt-get install -y --no-install-recommends ca-certificates curl \
 && curl -fsSL https://download.docker.com/linux/debian/gpg -o /etc/apt/keyrings/docker.asc \
 && echo "deb [signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/debian trixie stable" > /etc/apt/sources.list.d/docker.list \
 && apt-get update && apt-get install -y --no-install-recommends \
      docker-ce docker-ce-cli containerd.io docker-buildx-plugin git iptables jq libicu76 procps tmux util-linux \
 && find /usr/share/doc -type f ! -name copyright -delete \
 && rm -rf /var/lib/apt/lists/* /var/cache/apt/* /usr/share/man/* /usr/share/locale/* /usr/bin/ctr
COPY wsl.conf /etc/wsl.conf
COPY daemon.json /etc/docker/daemon.json
COPY agentics-runner-release /etc/agentics-runner-release
COPY pks devcontainer start-dockerd agentics-runner /usr/local/bin/
