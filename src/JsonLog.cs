using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace cartservice
{
    /// <summary>
    /// The one log line shape (OBS-30, same as the Go services): a single JSON object per line with
    /// timestamp (RFC3339 UTC), severity (debug|info|warning|error), message, service, version and, only when present,
    /// trace_id/span_id, request_id, error, stack and the allow-listed extra fields.
    /// </summary>
    public static class JsonLog
    {
        /// <summary>Extra structured fields that may reach the line: state key (case-insensitive) to output name. Everything else stays out (no PII by accident).</summary>
        public static readonly IReadOnlyDictionary<string, string> AllowedFields =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["request_id"] = "request_id",
                ["RequestId"] = "request_id",
                ["commit"] = "commit",
                ["Commit"] = "commit",
                ["port"] = "port",
                ["Port"] = "port",
                ["telemetry"] = "telemetry",
                ["Telemetry"] = "telemetry",
                ["profiling"] = "profiling",
                ["Profiling"] = "profiling",
                ["session"] = "session", // SessionFingerprint.Of(user_id), never the id
            };

        public static string Severity(LogLevel level) => level switch
        {
            LogLevel.Trace or LogLevel.Debug => "debug",
            LogLevel.Information => "info",
            LogLevel.Warning => "warning",
            _ => "error",
        };

        public static string Timestamp(DateTimeOffset now) =>
            now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);

        /// <summary>The <c>error</c> field of an exception: type and message (the stack trace goes into <c>stack</c>).</summary>
        public static string ErrorString(Exception exception)
        {
            ArgumentNullException.ThrowIfNull(exception);
            Type type = exception is RedactedException redacted ? redacted.OriginalType : exception.GetType();
            return $"{type.Name}: {exception.Message}";
        }

        /// <summary>
        /// The <c>stack</c> field: the whole exception text (stack frames and inner exceptions, newlines escaped inside the JSON
        /// string), or null when neither the exception nor an inner one was ever thrown and so has no frames.
        /// </summary>
        public static string? StackString(Exception exception)
        {
            ArgumentNullException.ThrowIfNull(exception);
            return HasStack(exception) ? exception.ToString() : null;
        }

        internal static bool HasStack(Exception exception)
        {
            if (exception is RedactedException redacted)
            {
                return redacted.HasStack;
            }

            for (Exception? e = exception; e is not null; e = e.InnerException)
            {
                if (!string.IsNullOrEmpty(e.StackTrace))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Hex ids of the current activity, or null outside a span (never empty or all zeros).</summary>
        public static (string TraceId, string SpanId)? CurrentIds()
        {
            Activity? activity = Activity.Current;
            if (activity is null || activity.IdFormat != ActivityIdFormat.W3C || activity.TraceId == default || activity.SpanId == default)
            {
                return null;
            }

            return (activity.TraceId.ToHexString(), activity.SpanId.ToHexString());
        }

        public static string Build(
            DateTimeOffset now,
            LogLevel level,
            string message,
            ServiceIdentity identity,
            (string TraceId, string SpanId)? ids,
            string? requestId,
            string? error,
            IEnumerable<KeyValuePair<string, string>>? extra = null,
            string? stack = null)
        {
            ArgumentNullException.ThrowIfNull(identity);

            using MemoryStream stream = new();
            // Relaxed escaping keeps quotes and plus signs readable; the output is a log line, never embedded in HTML.
            using (Utf8JsonWriter writer = new(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                writer.WriteStartObject();
                writer.WriteString("timestamp", Timestamp(now));
                writer.WriteString("severity", Severity(level));
                writer.WriteString("message", message);
                writer.WriteString("service", identity.Name);
                writer.WriteString("version", identity.Version);
                if (ids is { } i)
                {
                    writer.WriteString("trace_id", i.TraceId);
                    writer.WriteString("span_id", i.SpanId);
                }

                if (!string.IsNullOrEmpty(requestId))
                {
                    writer.WriteString("request_id", requestId);
                }

                if (!string.IsNullOrEmpty(error))
                {
                    writer.WriteString("error", error);
                }

                if (!string.IsNullOrEmpty(stack))
                {
                    writer.WriteString("stack", stack);
                }

                if (extra is not null)
                {
                    foreach (KeyValuePair<string, string> kv in extra)
                    {
                        writer.WriteString(kv.Key, kv.Value);
                    }
                }

                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }

        /// <summary>An uncaught startup error as a JSON line on stdout (the process logger may not exist yet).</summary>
        public static void WriteStartupError(Exception exception, ServiceIdentity identity, TextWriter output) =>
            WriteError("startup failed", exception, identity, output);

        /// <summary>An error line written directly to <paramref name="output"/>, past the logger: startup failures and crashes.</summary>
        public static void WriteError(string message, Exception exception, ServiceIdentity identity, TextWriter output)
        {
            ArgumentNullException.ThrowIfNull(exception);
            ArgumentNullException.ThrowIfNull(output);
            output.WriteLine(Build(DateTimeOffset.UtcNow, LogLevel.Error, message, identity, null, null, ErrorString(exception), stack: StackString(exception)));
            output.Flush();
        }

        /// <summary>
        /// An exception nobody caught on any thread would be printed by the runtime as several lines of text on stderr:
        /// write it as one JSON line instead and exit with code 1 (the exit stops the runtime before it prints its dump).
        /// A runtime crash (out of memory, native fault) cannot be caught here.
        /// </summary>
        public static void ReportUnhandledExceptions(ServiceIdentity identity) =>
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            {
                if (args.ExceptionObject is Exception exception)
                {
                    WriteError("uncaught exception", exception, identity, Console.Out);
                    Environment.Exit(1);
                }
            };
    }
}
