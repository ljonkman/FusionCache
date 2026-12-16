**Title:** [BUG] Redis backplane stops delivering notifications after a Sentinel failover, until restart

## Describe the bug

With Redis Sentinel (one master, replicas), after a `SENTINEL FAILOVER` some nodes stop exchanging backplane
notifications: their notifications don't reach the other nodes, and/or they no longer receive notifications from the
others. It does not recover on its own. It stays that way until the next failover or until the app is restarted, so L1
entries on those nodes are no longer invalidated.

The cause is that `RedisBackplane` subscribes and publishes without `CommandFlags`:

- `RedisBackplane_Async.cs` line 91: `await _subscriber.SubscribeAsync(_channel, (rc, value) => ...)`
- line 128: `await _subscriber!.PublishAsync(_channel, value)`
- the sync versions are the same.

After a failover StackExchange.Redis can leave a subscription on a **replica**, and it does not move it back while that
connection stays up. A publish without flags is sent to the endpoint that holds the subscription, so it goes to that
replica. There it only reaches that replica's own subscribers, because replicas don't forward pub/sub upstream. The
publish succeeds without an error, so FusionCache's auto-recovery doesn't kick in either.

The StackExchange.Redis maintainers recommend `CommandFlags.DemandMaster` for this
(seredis/StackExchange.Redis#3358). However, `DemandMaster` only works reliably from StackExchange.Redis **3.5.0**,
which fixed:

- a `DemandMaster` publish following a subscription onto a replica (#3380);
- a failed subscribe not being retried while its connection stays up (#3387);
- overlapping restores subscribing on two servers, which causes duplicate messages (#3336 / #3353).

With 3.4.35, the version the backplane references now, `DemandMaster` does not help (results below).

This reproduces on current `main`, which already has the RESP3 reconnect fix (856c04c) and no longer disposes a
multiplexer from `ConnectionMultiplexerFactory`.

## To Reproduce

Here's an MRE in a fork, built against the FusionCache sources so a change to `RedisBackplane` can be checked right
away:

https://github.com/ljonkman/FusionCache/tree/repro/backplane-sentinel-failover/tests/ZiggyCreatures.FusionCache.BackplaneSentinelRepro

```
cd tests/ZiggyCreatures.FusionCache.BackplaneSentinelRepro
docker compose up --build --abort-on-container-exit --exit-code-from app-se350
docker compose down
```

`docker compose` starts Redis 7.0.15 (1 master, 2 replicas, 3 Sentinels) and two copies of a console app, one built
against StackExchange.Redis 3.4.35 and one against 3.5.0. Both see the same failovers.

Each app runs two groups of three FusionCache instances. Each instance has its own `ConnectionMultiplexer`, connected
through Sentinel (`serviceName=mymaster`). The groups differ only in the backplane:

- `RedisBackplane`: the backplane from `src/`.
- `DemandMaster`: a minimal copy of its subscribe/publish logic, with `CommandFlags.DemandMaster` on subscribe and
  publish.

Every ~2.5 s each instance removes a key, and the other two must receive the notification. Every ~50 s a
`SENTINEL FAILOVER` is triggered. A run takes about 13 minutes. Results of one run with 10 failovers:

| StackExchange.Redis | Backplane | Still broken when the next failover happened | Missed notifications |
|---|---|---|---|
| 3.4.35 | `RedisBackplane` | 4 of 10 | 277 |
| 3.4.35 | `DemandMaster` | 3 of 10 | 318 |
| 3.5.0 | `RedisBackplane` | 4 of 10 | 446 |
| 3.5.0 | `DemandMaster` | **0 of 10** | 66 (only right after a failover) |

## Expected behavior

After a failover, once the new master is in place, backplane notifications keep flowing between all nodes, without a
restart.

## Versions

I've encountered this issue on:

- FusionCache 2.9.0 and 2.10.0 / `main`, with `ZiggyCreatures.FusionCache.Backplane.StackExchangeRedis`
- StackExchange.Redis 3.3.1, 3.4.35 and 3.5.0
- .NET 10
- OS:
  - production: Linux (Ubuntu, kernel 6.8);
  - repro: Docker Desktop on Windows 11 with Linux containers.
- Redis 7.0.12 on-prem in production, 7.0.15 in the repro. Sentinel with 1 master and replicas, non-cluster, RESP3
  (the StackExchange.Redis default).

## Screenshots

No screenshots, but console output of the repro after a failover, with the stock backplane on StackExchange.Redis
3.4.35. Node A's notifications no longer reach node B until the next failover, ~60 s later:

```
09:16:23 --- [se3435] failover 3: master 172.30.0.11:6379 -> 172.30.0.13:6379
09:16:39 [se3435-RedisBackplane] round 63: missing A->B  (stuck: A->B)
09:16:41 [se3435-RedisBackplane] round 64: missing A->B  (stuck: A->B)
...
09:17:19 [se3435-RedisBackplane] round 79: missing A->B  (stuck: A->B)
09:17:21 [se3435-RedisBackplane] round 80: missing A->B  (stuck: A->B)
09:17:41 --- [se3435] failover 4: master 172.30.0.13:6379 -> 172.30.0.11:6379
```

## Additional context

Proposed fix, on a branch in the same fork:
https://github.com/ZiggyCreatures/FusionCache/compare/main...ljonkman:FusionCache:fix/backplane-demandmaster

1. Subscribe and publish with `CommandFlags.DemandMaster` by default, configurable via the new
   `RedisBackplaneOptions.SubscribeFlags` / `PublishFlags`.
2. Unsubscribe **without** flags: unsubscribing a `DemandMaster` subscription throws after the primary was demoted
   (seredis/StackExchange.Redis#3465).
3. Raise the backplane's StackExchange.Redis reference to 3.5.0; with 3.4.35, point 1 does not help reliably.

With this fix, the same repro run against the fix branch (StackExchange.Redis 3.5.0, 10 failovers ~50 s apart):

| Backplane | Still broken when the next failover happened | Missed notifications |
|---|---|---|
| `RedisBackplane` with the fix | **0 of 10** | 40 (only right after a failover) |

The existing backplane tests (`*Backplane*`, 250 tests) pass against a local Redis.

Things we tried that did **not** fix it:
- forcing RESP2 or RESP3;
- publishing through a separate multiplexer (no lasting breakage, but still gaps);
- recreating the multiplexer when a node goes silent.

Related: #685 (RESP3 reconnect handling). Its fix on `main` is needed as well, so auto-recovery knows about the
reconnect, but on its own it does not solve this.

We are happy to open a PR from that branch if you agree with the approach.
