#!/usr/bin/env bash
# Starts disposable Redis 8 servers for the integration tests:
#   standalone on localhost:6399 and a 3-shard cluster on localhost:7101-7103.
# Then run:  AMR_TEST_REDIS=localhost:6399 AMR_TEST_REDIS_CLUSTER=localhost:7101 dotnet test
# Stop with: docker rm -f amr-test-redis amr-test-cluster
set -euo pipefail

docker rm -f amr-test-redis amr-test-cluster >/dev/null 2>&1 || true

docker run -d --name amr-test-redis -p 127.0.0.1:6399:6379 redis:8 >/dev/null

# Cluster bus ports are not published; protected mode is relaxed only inside this throwaway container.
docker run -d --name amr-test-cluster -p 127.0.0.1:7101-7103:7101-7103 redis:8 sh -c '
  for p in 7101 7102 7103; do
    redis-server --port $p --cluster-enabled yes --cluster-bus-port-protected-mode no \
      --cluster-config-file /tmp/nodes-$p.conf --cluster-announce-ip 127.0.0.1 \
      --save "" --appendonly no --daemonize yes
  done
  sleep 1
  yes yes | redis-cli --cluster create 127.0.0.1:7101 127.0.0.1:7102 127.0.0.1:7103 --cluster-replicas 0
  tail -f /dev/null' >/dev/null

for _ in $(seq 1 30); do
  if docker exec amr-test-cluster redis-cli -p 7101 cluster info 2>/dev/null | grep -q 'cluster_state:ok' \
     && docker exec amr-test-redis redis-cli ping 2>/dev/null | grep -q PONG; then
    echo "Redis ready: AMR_TEST_REDIS=localhost:6399 AMR_TEST_REDIS_CLUSTER=localhost:7101"
    exit 0
  fi
  sleep 1
done
echo "Redis did not become ready" >&2
exit 1
