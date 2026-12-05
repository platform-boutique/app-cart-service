using StackExchange.Redis;

namespace cartservice.store
{
    /// <summary>
    /// Opens the Redis connection for the cache client and logs why it fails. The RPC that waits for a connection gives up
    /// at its own deadline and can only report "a task was canceled"; the reason (wrong password, untrusted certificate,
    /// host unreachable) is only known here. The connection options are never written: they hold the password.
    /// </summary>
    public static partial class RedisConnection
    {
        [LoggerMessage(Level = LogLevel.Error, Message = "Redis connection attempt failed")]
        private static partial void LogConnectFailed(ILogger logger, Exception ex);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Redis connection lost ({ConnectionType}): {FailureType}")]
        private static partial void LogConnectionLost(ILogger logger, Exception? ex, string connectionType, string failureType);

        [LoggerMessage(Level = LogLevel.Information, Message = "Redis connection restored ({ConnectionType})")]
        private static partial void LogConnectionRestored(ILogger logger, string connectionType);

        public static async Task<IConnectionMultiplexer> ConnectAsync(ConfigurationOptions options, ILogger logger)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(logger);

            ConnectionMultiplexer connection;
            try
            {
                connection = await ConnectionMultiplexer.ConnectAsync(options);
            }
            catch (Exception ex)
            {
                LogConnectFailed(logger, ex);
                throw;
            }

            // raised once per node and connection type when an established connection breaks, not per command
            connection.ConnectionFailed += (_, e) => LogConnectionLost(logger, e.Exception, e.ConnectionType.ToString(), e.FailureType.ToString());
            connection.ConnectionRestored += (_, e) => LogConnectionRestored(logger, e.ConnectionType.ToString());
            return connection;
        }
    }
}
