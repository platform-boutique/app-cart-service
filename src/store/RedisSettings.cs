using StackExchange.Redis;

namespace cartservice.store
{
    /// <summary>
    /// <c>REDIS_ADDR</c> as StackExchange.Redis options, read once at startup. TLS, the user and the password come from the
    /// string itself (<c>host:6379,ssl=true,user=...,password=...</c>).
    /// </summary>
    public static class RedisSettings
    {
        /// <summary>
        /// Parses <paramref name="redisAddr"/>. A bad string is a startup error whose text never repeats any part of it: a
        /// password containing a comma or an equals sign would otherwise be echoed as an "unsupported keyword".
        /// <see cref="ConfigurationOptions.IncludeDetailInExceptions"/> is switched off, because the client otherwise puts the
        /// keys of the current and of queued commands (user ids, OB-13) into its exception texts.
        /// </summary>
        public static ConfigurationOptions Parse(string redisAddr)
        {
            ArgumentNullException.ThrowIfNull(redisAddr);

            ConfigurationOptions options;
            try
            {
                options = ConfigurationOptions.Parse(redisAddr);
            }
#pragma warning disable CA1031 // whatever the parser throws, its text may quote the string
            catch (Exception ex)
#pragma warning restore CA1031
            {
                throw Invalid(ex.GetType().Name);
            }

            if (options.EndPoints.Count == 0)
            {
                throw Invalid("no host");
            }

            options.IncludeDetailInExceptions = false;
            return options;
        }

        private static InvalidOperationException Invalid(string reason) =>
            new($"REDIS_ADDR is not a valid StackExchange.Redis configuration string ({reason}; its content is not shown, it may hold the password)");
    }
}
