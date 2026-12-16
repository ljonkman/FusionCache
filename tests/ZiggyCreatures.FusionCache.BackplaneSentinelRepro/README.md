# Repro: RedisBackplane stops delivering notifications after a Sentinel failover

After a Redis Sentinel failover, `RedisBackplane` on some nodes stops delivering (and/or receiving) backplane
notifications. It stays that way until the next failover or an application restart.

This app builds against the FusionCache sources in this repository (`src/ZiggyCreatures.FusionCache` and
`src/ZiggyCreatures.FusionCache.Backplane.StackExchangeRedis`). A change to `RedisBackplane` can therefore be checked
with the same repro straight away.

## What it does

`docker compose` starts Redis 7.0.15 with one master, two replicas and three Sentinels, plus two copies of this console
app:

| Service | StackExchange.Redis | Role |
|---|---|---|
| `app-se3435` | 3.4.35 (what the backplane in `src/` references) | **driver**: triggers `SENTINEL FAILOVER` every 20 rounds (~50 s) |
| `app-se350` | 3.5.0 | **observer**: only watches the same failovers |

Each app runs two groups of three FusionCache instances. Each instance has its own `ConnectionMultiplexer`, connected
through Sentinel (`serviceName=mymaster`), as if they were three app nodes:

| Group | Backplane |
|---|---|
| `RedisBackplane` | the `RedisBackplane` from `src/` |
| `DemandMaster` | a minimal copy of its subscribe/publish logic, with `CommandFlags.DemandMaster` on subscribe and publish (`DemandMasterBackplane` at the bottom of `Program.cs`) |

Every round (~2.5 s), each instance removes a key, so the backplane has to deliver one notification to each of the two
other instances. A pair of instances that misses notifications for 3 rounds in a row counts as **stuck**. Each app
detects failovers from Sentinel's master address, and counts after how many failovers a group was **still broken when
the next failover happened**: broken for the whole ~50 s.

## Run

From this folder:

```
docker compose up --build --abort-on-container-exit --exit-code-from app-se350
docker compose down
```

This takes about 13 minutes (10 failovers). After the last failover the observer stops, and docker compose then stops
everything. The driver may show exit code 143; that is expected, because its summary is already printed. To see the results again afterwards (before `down`):

```
docker compose logs app-se3435 app-se350 | grep -A3 SUMMARY
```

Settings are in `docker-compose.yml`:
- `FAILOVERS` and `ROUNDS_PER_FAILOVER` on the driver.
- `STACKEXCHANGE_REDIS_VERSION` build args. It can't be lower than the version the backplane in `src/` references.

Outside Docker, against any Sentinel setup whose advertised addresses the app can reach:

```
SENTINELS=host1:26379,host2:26379,host3:26379 MASTER_NAME=mymaster FAILOVERS=10 dotnet run -f net10.0
```

## Results

One run with Redis 7.0.15: 10 failovers, ~50 s apart, the same failovers for both apps.

| StackExchange.Redis | Backplane | Still broken when the next failover happened | Stuck 3+ rounds at some point | Missed notifications |
|---|---|---|---|---|
| 3.4.35 | `RedisBackplane` | 4 of 10 | 7 of 10 | 277 |
| 3.4.35 | `DemandMaster` | 3 of 10 | 6 of 10 | 318 |
| 3.5.0 | `RedisBackplane` | 4 of 10 | 6 of 10 | 446 |
| 3.5.0 | `DemandMaster` | **0 of 10** | 2 of 10 | 66 |

In short:
- The stock backplane breaks on both versions.
- `DemandMaster` alone does not help on 3.4.35.
- `DemandMaster` on 3.5.0 recovers within seconds after every failover.

3.5.0 contains the StackExchange.Redis fixes for publishes and re-subscribes after a role change
(seredis/StackExchange.Redis#3380, #3353, #3387).

## Why

`RedisBackplane` subscribes and publishes without `CommandFlags` (`RedisBackplane_Async.cs` / `RedisBackplane_Sync.cs`).

1. After a failover, StackExchange.Redis can leave a subscription on a replica.
2. A publish without flags follows the subscription, so it goes to that replica.
3. Replicas don't forward pub/sub upstream, so the message only reaches that replica's own subscribers.

The publish succeeds, so auto-recovery doesn't kick in either. See seredis/StackExchange.Redis#3358 and #3380.
