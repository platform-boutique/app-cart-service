namespace cartservice
{
    /// <summary>
    /// Telemetry contract (same as the Go services): traces, metrics and logs are exported over OTLP/gRPC only when
    /// OTEL_EXPORTER_OTLP_ENDPOINT is an absolute http(s) URL; empty or malformed means off (never a crash);
    /// OTEL_SDK_DISABLED=true (trimmed, case-insensitive) forces it off. There is no localhost default.
    /// OTEL_LOGS_EXPORTER=none keeps the logs off OTLP while traces and metrics are still pushed (<see cref="PushLogs"/>).
    /// The legacy COLLECTOR_SERVICE_ADDR and ENABLE_TRACING are no longer read.
    /// </summary>
    public static class TelemetryConfig
    {
        /// <summary>The OTLP/gRPC endpoint, or <c>null</c> when telemetry is off.</summary>
        public static Uri? OtlpEndpoint(Func<string, string?> getEnv)
        {
            ArgumentNullException.ThrowIfNull(getEnv);

            string Value(string name) => (getEnv(name) ?? string.Empty).Trim();

            if (string.Equals(Value("OTEL_SDK_DISABLED"), "true", StringComparison.OrdinalIgnoreCase)
               )
            {
                return null;
            }

            string endpoint = Value("OTEL_EXPORTER_OTLP_ENDPOINT");
            return endpoint.Length > 0 ? HttpUri(endpoint) : null;
        }

        /// <summary>
        /// False with <c>OTEL_LOGS_EXPORTER=none</c> (trimmed, case-insensitive): log records are not pushed over OTLP, they are
        /// only on stdout (OB-7). Traces and metrics are not affected. Unset or any other value: logs are pushed.
        /// </summary>
        public static bool PushLogs(Func<string, string?> getEnv)
        {
            ArgumentNullException.ThrowIfNull(getEnv);
            return !string.Equals((getEnv("OTEL_LOGS_EXPORTER") ?? string.Empty).Trim(), "none", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The value of the "telemetry" field of the "starting" log line.</summary>
        public static string Describe(Uri? endpoint, bool pushLogs) =>
            endpoint is null ? "off"
            : pushLogs ? $"on (OTLP {endpoint})"
            : $"on (OTLP {endpoint}, logs not pushed: OTEL_LOGS_EXPORTER=none)";

        // An endpoint that is not an absolute http(s) URI ("foo", "alloy:4317" without the scheme) cannot be exported
        // to; treat it as telemetry off instead of crashing startup (new Uri("foo")) or exporting to a bogus scheme.
        private static Uri? HttpUri(string value) =>
            Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                ? uri
                : null;
    }
}
