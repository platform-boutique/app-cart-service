namespace cartservice
{
    /// <summary>
    /// Stands in for an exception whose text contains a value that must not reach logs or spans (OB-13). It carries the
    /// original type name and the same text (message, inner exceptions, stack frames) with the value replaced.
    /// </summary>
    public sealed class RedactedException : Exception
    {
        private readonly string _text;

        private RedactedException(Exception original, string secret, string replacement)
            : base(original.Message.Replace(secret, replacement, StringComparison.Ordinal))
        {
            OriginalType = original.GetType();
            _text = original.ToString().Replace(secret, replacement, StringComparison.Ordinal);
            HasStack = JsonLog.HasStack(original);
        }

        public Type OriginalType { get; }

        public bool HasStack { get; }

        public override string ToString() => _text;

        /// <summary>The exception itself when its text does not contain <paramref name="secret"/>, otherwise a redacted stand-in.</summary>
        public static Exception Without(Exception exception, string secret, string replacement)
        {
            ArgumentNullException.ThrowIfNull(exception);
            ArgumentNullException.ThrowIfNull(secret);
            return secret.Length > 0 && exception.ToString().Contains(secret, StringComparison.Ordinal)
                ? new RedactedException(exception, secret, replacement)
                : exception;
        }
    }
}
