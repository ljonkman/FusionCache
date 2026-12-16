// Repro: FusionCache's RedisBackplane stops delivering notifications after a Redis Sentinel failover, until restart.
//
// Two groups of three FusionCache instances run side by side, each instance with its own ConnectionMultiplexer
// (as if they were three app nodes):
//   - "RedisBackplane":    the stock RedisBackplane
//   - "DemandMaster":      the same backplane logic, but subscribe and publish use CommandFlags.DemandMaster
// Every round each instance removes a key, so the backplane must deliver one notification to the two other instances.
// Every 20 rounds (~50 s) the "driver" app triggers SENTINEL FAILOVER. Any number of "observer" apps (for example the
// same app built against another StackExchange.Redis version) watch the same failovers. Each app detects a failover
// from Sentinel's master address, and its summary shows after how many failovers a group was still broken (some pair
// of instances still missing notifications) when the next failover happened.
//
// Configuration (environment variables):
//   SENTINELS            comma separated sentinel endpoints             (default: sentinel-1:26379,sentinel-2:26379,sentinel-3:26379)
//   MASTER_NAME          sentinel master name                           (default: mymaster)
//   ROLE                 driver (triggers failovers) or observer        (default: driver)
//   APP_LABEL            label in the output and the cache names        (default: app)
//   FAILOVERS            failovers the driver triggers                  (default: 10)
//   ROUNDS_PER_FAILOVER  rounds (~2.5 s each) between failovers         (default: 20)

using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using StackExchange.Redis;
using ZiggyCreatures.Caching.Fusion;
using ZiggyCreatures.Caching.Fusion.Backplane;
using ZiggyCreatures.Caching.Fusion.Backplane.StackExchangeRedis;

var sentinels = Environment.GetEnvironmentVariable("SENTINELS") ?? "sentinel-1:26379,sentinel-2:26379,sentinel-3:26379";
var masterName = Environment.GetEnvironmentVariable("MASTER_NAME") ?? "mymaster";
var isDriver = !string.Equals(Environment.GetEnvironmentVariable("ROLE"), "observer", StringComparison.OrdinalIgnoreCase);
var label = Environment.GetEnvironmentVariable("APP_LABEL") ?? "app";
var failoversToRun = int.TryParse(Environment.GetEnvironmentVariable("FAILOVERS"), out var f) ? f : 10;
var roundsPerFailover = int.TryParse(Environment.GetEnvironmentVariable("ROUNDS_PER_FAILOVER"), out var r) ? r : 20;

const int stuckAfter = 3;
const string doneKey = "repro:done";
var probeWait = TimeSpan.FromSeconds(1.5);
var connectionString = $"{sentinels},serviceName={masterName},abortConnect=false";
var redisVersion = typeof(ConnectionMultiplexer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];

Log($"[{label}] {(isDriver ? "driver" : "observer")}, StackExchange.Redis {redisVersion}, sentinels {sentinels} (master '{masterName}')");
var groups = new[]
{
    await Group.CreateAsync($"{label}-RedisBackplane", connectionString, mux => new RedisBackplane(new RedisBackplaneOptions { ConnectionMultiplexerFactory = () => Task.FromResult(mux) })),
    await Group.CreateAsync($"{label}-DemandMaster", connectionString, mux => new DemandMasterBackplane(mux))
};

var sentinelOptions = ConfigurationOptions.Parse(sentinels);
sentinelOptions.CommandMap = CommandMap.Sentinel;
sentinelOptions.TieBreaker = "";
sentinelOptions.AbortOnConnectFail = false;
await using var sentinelAdmin = await ConnectionMultiplexer.ConnectAsync(sentinelOptions);

// Used by the driver to tell the observers that the run is over
await using var control = await ConnectionMultiplexer.ConnectAsync($"{connectionString},name=repro-{label}-control");
if (isDriver)
{
    await TryAsync(() => control.GetDatabase().KeyDeleteAsync(doneKey, CommandFlags.DemandMaster));
}

var round = 0;
var failovers = 0;
var triggered = 0;
var roundsSinceFailover = 0;
var lastMaster = await GetMasterAsync();
while (true)
{
    round++;
    roundsSinceFailover++;

    // A failover happened since the last round: record whether a group was still broken until then
    var master = await GetMasterAsync();
    if (master is not null && lastMaster is not null && !master.Equals(lastMaster))
    {
        foreach (var group in groups)
        {
            group.CheckStillBroken(failovers, stuckAfter);
        }

        failovers++;
        roundsSinceFailover = 0;
        Log($"--- [{label}] failover {failovers}: master {lastMaster} -> {master}");
    }

    lastMaster = master ?? lastMaster;

    foreach (var group in groups)
    {
        await group.PublishAsync(round);
    }

    await Task.Delay(probeWait);
    foreach (var group in groups)
    {
        group.Evaluate(round, failovers, stuckAfter);
    }

    if (isDriver)
    {
        if (triggered < failoversToRun && round % roundsPerFailover == 0)
        {
            triggered++;
            await TriggerFailoverAsync();
        }
        else if (triggered == failoversToRun && roundsSinceFailover >= roundsPerFailover)
        {
            await TryAsync(() => control.GetDatabase().StringSetAsync(doneKey, "1", flags: CommandFlags.DemandMaster));
            break;
        }
    }
    else if (failovers > 0 && await TryAsync(() => control.GetDatabase().KeyExistsAsync(doneKey)) == true)
    {
        break;
    }

    await Task.Delay(TimeSpan.FromSeconds(1));
}

foreach (var group in groups)
{
    group.CheckStillBroken(failovers, stuckAfter);
}

Log("");
Log($"SUMMARY [{label}] StackExchange.Redis {redisVersion}, {failovers} failovers, {roundsPerFailover} rounds of ~2.5 s between failovers");
foreach (var group in groups)
{
    Log($"  {group.Name,-28} still broken when the next failover happened: {group.StillBrokenAfterFailover.Count(x => x > 0),2} of {failovers}" +
        $" | stuck {stuckAfter}+ rounds at some point: {group.StuckAfterFailover.Count(x => x > 0),2} of {failovers} | missed notifications: {group.Missed}");
}

if (isDriver)
{
    // Give the observers time to print their summary before docker compose stops everything
    await Task.Delay(TimeSpan.FromSeconds(15));
}

return;

// Sentinel can be slow or unreachable right after a failover: try every connected sentinel, never throw
async Task<EndPoint?> GetMasterAsync()
{
    foreach (var sentinel in sentinelAdmin.GetServers().Where(s => s.IsConnected))
    {
        try
        {
            if (await sentinel.SentinelGetMasterAddressByNameAsync(masterName) is { } endPoint)
            {
                return endPoint;
            }
        }
        catch (Exception)
        {
            // try the next sentinel
        }
    }

    return null;
}

async Task TriggerFailoverAsync()
{
    var before = await GetMasterAsync();
    var accepted = false;
    foreach (var sentinel in sentinelAdmin.GetServers().Where(s => s.IsConnected))
    {
        try
        {
            await sentinel.SentinelFailoverAsync(masterName);
            accepted = true;
            break;
        }
        catch (Exception e)
        {
            Log($"[{label}] failover via {sentinel.EndPoint} refused: {e.Message}");
        }
    }

    if (!accepted)
    {
        return;
    }

    for (var i = 0; i < 75; i++)
    {
        var after = await GetMasterAsync();
        if (after is not null && !after.Equals(before))
        {
            return;
        }

        await Task.Delay(200);
    }

    Log($"[{label}] no new master 15 s after SENTINEL FAILOVER");
}

async Task<T?> TryAsync<T>(Func<Task<T>> action)
{
    try
    {
        return await action();
    }
    catch (Exception e)
    {
        Log($"[{label}] control command failed: {e.Message}");
        return default;
    }
}

static void Log(string message) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {message}");

/// <summary>Three FusionCache instances that should see each other's notifications</summary>
sealed class Group
{
    private readonly List<Node> _nodes = [];
    private readonly Dictionary<string, int> _failingRounds = [];

    public required string Name { get; init; }
    public HashSet<int> StuckAfterFailover { get; } = [];
    public HashSet<int> StillBrokenAfterFailover { get; } = [];
    public int Missed { get; private set; }

    public static async Task<Group> CreateAsync(string name, string connectionString, Func<IConnectionMultiplexer, IFusionCacheBackplane> backplaneFactory)
    {
        var group = new Group { Name = name };
        foreach (var nodeName in new[] { "A", "B", "C" })
        {
            var mux = await ConnectionMultiplexer.ConnectAsync($"{connectionString},name=repro-{name}-{nodeName}");
            var cache = new FusionCache(new FusionCacheOptions { CacheName = $"repro-{name}" });
            var node = new Node(nodeName, mux, cache);
            cache.SetupBackplane(backplaneFactory(mux));
            cache.Events.Backplane.MessageReceived += (_, e) =>
            {
                if (e.Message.CacheKey is { } key)
                {
                    node.Received[key] = true;
                }
            };
            group._nodes.Add(node);
        }

        return group;
    }

    public async Task PublishAsync(int round)
    {
        foreach (var node in _nodes)
        {
            try
            {
                await node.Cache.RemoveAsync(Key(round, node.Name));
            }
            catch (Exception e)
            {
                Console.WriteLine($"[{Name}] {node.Name} publish failed: {e.Message}");
            }
        }
    }

    public void Evaluate(int round, int failoverIndex, int stuckAfter)
    {
        var missing = new List<string>();
        foreach (var sender in _nodes)
        {
            foreach (var receiver in _nodes.Where(n => n != sender))
            {
                var pair = $"{sender.Name}->{receiver.Name}";
                if (receiver.Received.ContainsKey(Key(round, sender.Name)))
                {
                    _failingRounds.Remove(pair);
                    continue;
                }

                missing.Add(pair);
                Missed++;
                _failingRounds[pair] = _failingRounds.GetValueOrDefault(pair) + 1;
                if (_failingRounds[pair] == stuckAfter)
                {
                    StuckAfterFailover.Add(failoverIndex);
                }
            }
        }

        if (missing.Count > 0)
        {
            var stuck = _failingRounds.Where(p => p.Value >= stuckAfter).Select(p => p.Key).ToList();
            Console.WriteLine($"{DateTime.Now:HH:mm:ss} [{Name}] round {round}: missing {string.Join(", ", missing)}{(stuck.Count > 0 ? $"  (stuck: {string.Join(", ", stuck)})" : "")}");
        }

        foreach (var node in _nodes)
        {
            node.Received.Clear();
        }
    }

    /// <summary>Called right before the next failover: is any pair of this group still stuck?</summary>
    public void CheckStillBroken(int failoverIndex, int stuckAfter)
    {
        if (_failingRounds.Any(p => p.Value >= stuckAfter))
        {
            StillBrokenAfterFailover.Add(failoverIndex);
        }
    }

    private static string Key(int round, string node) => $"probe:{round}:{node}";

    private sealed record Node(string Name, IConnectionMultiplexer Mux, FusionCache Cache)
    {
        public ConcurrentDictionary<string, bool> Received { get; } = new();
    }
}

/// <summary>
/// Minimal copy of RedisBackplane's subscribe/publish logic, with CommandFlags.DemandMaster on subscribe and publish.
/// </summary>
sealed class DemandMasterBackplane(IConnectionMultiplexer mux) : IFusionCacheBackplane
{
    private BackplaneSubscriptionOptions? _options;
    private RedisChannel _channel;

    public void Subscribe(BackplaneSubscriptionOptions options) => SubscribeAsync(options).AsTask().GetAwaiter().GetResult();

    public async ValueTask SubscribeAsync(BackplaneSubscriptionOptions options)
    {
        _options = options;
        _channel = RedisChannel.Literal(options.ChannelName!);
        await mux.GetSubscriber().SubscribeAsync(_channel, (_, value) =>
        {
            var message = BackplaneMessage.FromByteArray(value);
            Task.Run(async () => await _options!.IncomingMessageHandlerAsync!(message));
        }, CommandFlags.DemandMaster);
    }

    public void Unsubscribe() => mux.GetSubscriber().Unsubscribe(_channel);

    public async ValueTask UnsubscribeAsync() => await mux.GetSubscriber().UnsubscribeAsync(_channel);

    public void Publish(BackplaneMessage message, FusionCacheEntryOptions options, CancellationToken token = default) =>
        mux.GetSubscriber().Publish(_channel, BackplaneMessage.ToByteArray(message), CommandFlags.DemandMaster);

    public async ValueTask PublishAsync(BackplaneMessage message, FusionCacheEntryOptions options, CancellationToken token = default) =>
        await mux.GetSubscriber().PublishAsync(_channel, BackplaneMessage.ToByteArray(message), CommandFlags.DemandMaster);
}
