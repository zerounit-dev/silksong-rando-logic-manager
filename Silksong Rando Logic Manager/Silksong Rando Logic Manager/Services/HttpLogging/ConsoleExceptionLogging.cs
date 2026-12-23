using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

namespace Silksong_Rando_Logic_Manager.Services.HttpLogging;

internal static class ConsoleExceptionLogging
{
    internal static void CaptureConsoleExceptions(this ILoggingBuilder logging)
    {
        // Decorate the host's existing console registration in place. Leave its
        // native option, formatter and change-token registrations where they are.
        var services = logging.Services;
        var console = services.Single(descriptor => descriptor.ServiceType == typeof(ILoggerProvider) &&
            descriptor.ImplementationType == typeof(ConsoleLoggerProvider));
        services[services.IndexOf(console)] =
            ServiceDescriptor.Singleton<ILoggerProvider, ConsoleExceptionProvider>();

        services.PostConfigure<LoggerFilterOptions>(options =>
        {
            var nativeName = typeof(ConsoleLoggerProvider).FullName!;
            var decoratedName = typeof(ConsoleExceptionProvider).FullName!;
            // LoggerFactory keys rules by the outer provider's runtime type and alias.
            // Translate identity only, on every native options creation/reload. Keep the
            // rule order, defaults, category matches, thresholds and original predicates.
            for (var i = 0; i < options.Rules.Count; i++)
            {
                var rule = options.Rules[i];
                if (rule.ProviderName == decoratedName)
                {
                    options.Rules.RemoveAt(i--); // No new configurable provider identity.
                    continue;
                }
                if (rule.ProviderName is not (null or "Console") && rule.ProviderName != nativeName)
                    continue;
                if (rule.ProviderName == nativeName || rule.Filter is not null)
                    options.Rules[i] = new(
                        rule.ProviderName == nativeName ? decoratedName : rule.ProviderName,
                        rule.CategoryName, rule.LogLevel,
                        rule.Filter is { } filter
                            ? (provider, category, level) =>
                                filter(provider == decoratedName ? nativeName : provider, category, level)
                            : null);
            }
        });
    }
}

[ProviderAlias("Console")]
internal sealed class ConsoleExceptionProvider(
    IOptionsMonitor<ConsoleLoggerOptions> options, IEnumerable<ConsoleFormatter> formatters,
    IHttpContextAccessor http, HttpLogWriter sink) : ILoggerProvider, ISupportExternalScope
{
    private readonly ConsoleLoggerProvider console = new(options, formatters);

    public ILogger CreateLogger(string categoryName) => new Observer(console.CreateLogger(categoryName), categoryName, http, sink);
    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => console.SetScopeProvider(scopeProvider);
    public void Dispose() => console.Dispose();

    private sealed class Observer(ILogger native, string category, IHttpContextAccessor http, HttpLogWriter sink)
        : ILogger, IBufferedLogger
    {
        [ThreadStatic]
        private static bool detaching;

        public bool IsEnabled(LogLevel logLevel) => native.IsEnabled(logLevel);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => native.BeginScope(state);

        // The native batch path receives preformatted records, not Exception arguments.
        public void LogRecords(IEnumerable<BufferedLogRecord> records) => ((IBufferedLogger)native).LogRecords(records);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            // LoggerFactory already made the console decision; ConsoleLogger itself
            // additionally ignores None. Do not introduce a second level/predicate.
            if (exception is null || logLevel == LogLevel.None || formatter is null)
            {
                native.Log(logLevel, eventId, state, exception, formatter!);
                return;
            }
            if (detaching)
            {
                // A virtual Message/StackTrace getter must not recursively capture.
                sink.DropCapture();
                native.Log(logLevel, eventId, state, exception, formatter);
                return;
            }

            var occurred = DateTime.UtcNow;
            string? requestId;
            try { requestId = http.HttpContext?.TraceIdentifier; }
            catch (Exception)
            {
                sink.DropCapture();
                native.Log(logLevel, eventId, state, exception, formatter);
                return;
            }

            string? message = null;
            try
            {
                // Native formatters call the delegate themselves. Remember that exact
                // result, without calling the formatter again or changing its arguments.
                native.Log(logLevel, eventId, state, exception, (current, error) =>
                    message = formatter(current, error));
            }
            finally
            {
                // Do not touch exception getters inside the native formatter/writer,
                // and never replace a native formatter/console exception.
                try
                {
                    detaching = true;
                    if (message is null || logLevel is < LogLevel.Trace or > LogLevel.Critical)
                        sink.DropCapture();
                    else
                    {
                        var detail = HttpExceptionDetail.Snapshot(exception);
                        sink.Submit(new ServerExceptionEvent(occurred, category, logLevel, eventId.Id, eventId.Name,
                            message, detail.Type, detail.Message, detail.Text, requestId));
                    }
                }
                catch (Exception) { sink.DropCapture(); }
                finally { detaching = false; }
            }
        }
    }
}
