using System.ComponentModel;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace ZiggyCreatures.Caching.Fusion.Backplane.StackExchangeRedis;

/// <summary>
/// Represents the options available for the Redis backplane.
/// </summary>
public class RedisBackplaneOptions
	: IOptions<RedisBackplaneOptions>
{
	/// <summary>
	/// The configuration used to connect to Redis.
	/// </summary>
	public string? Configuration { get; set; }

	/// <summary>
	/// The configuration used to connect to Redis.
	/// This is preferred over Configuration.
	/// </summary>
	public ConfigurationOptions? ConfigurationOptions { get; set; }

	/// <summary>
	/// A delegate to create the ConnectionMultiplexer instance.
	/// </summary>
	public Func<Task<IConnectionMultiplexer>>? ConnectionMultiplexerFactory { get; set; }

	/// <summary>
	/// The flags used to subscribe to the backplane channel.
	/// <br/><br/>
	/// The default, <see cref="CommandFlags.DemandMaster"/>, keeps the subscription on the primary. Without it, after a
	/// failover StackExchange.Redis can leave the subscription on a server that has become a replica, where it no longer
	/// receives what other nodes publish on the primary.
	/// </summary>
	public CommandFlags SubscribeFlags { get; set; } = CommandFlags.DemandMaster;

	/// <summary>
	/// The flags used to publish to the backplane channel.
	/// <br/><br/>
	/// The default, <see cref="CommandFlags.DemandMaster"/>, sends a publish to the primary. Without it, a publish follows
	/// the subscription: after a failover that can be a replica, which does not forward the message to the other nodes.
	/// </summary>
	public CommandFlags PublishFlags { get; set; } = CommandFlags.DemandMaster;

	/// <summary>
	/// DEPRECATED: verify that at least one client received the notifications after each publish.
	/// </summary>
	[EditorBrowsable(EditorBrowsableState.Never)]
	[Obsolete("Please stop using this, it is now obsolete.", true)]
	public bool VerifyReceivedClientsCountAfterPublish { get; set; } = false;

	RedisBackplaneOptions IOptions<RedisBackplaneOptions>.Value
	{
		get { return this; }
	}
}
