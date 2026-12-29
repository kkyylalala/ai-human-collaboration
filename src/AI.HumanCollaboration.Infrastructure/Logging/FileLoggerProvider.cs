using System.Globalization;
using Microsoft.Extensions.Logging;

namespace AI.HumanCollaboration.Infrastructure.Logging;

/// <summary>Small file logger; no log message should ever contain credentials because callers never log headers/keys.</summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _directory;
    private readonly LogLevel _minimumLevel;
    private readonly object _sync = new();

    public FileLoggerProvider(string directory, LogLevel minimumLevel = LogLevel.Information)
    {
        _directory = Path.GetFullPath(directory);
        _minimumLevel = minimumLevel;
        Directory.CreateDirectory(_directory);
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose()
    {
    }

    private void Write(string category, LogLevel level, EventId eventId, string message, Exception? exception)
    {
        if (level < _minimumLevel)
        {
            return;
        }

        var now = DateTimeOffset.Now;
        var line = $"{now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)} [{level}] {category} {message}"
            + (exception is null ? string.Empty : Environment.NewLine + exception);
        var path = Path.Combine(_directory, $"ai-collaboration-{now:yyyyMMdd}.log");
        lock (_sync)
        {
            File.AppendAllText(path, line + Environment.NewLine);
        }
    }

    private sealed class FileLogger : ILogger
    {
        private readonly FileLoggerProvider _provider;
        private readonly string _category;

        public FileLogger(FileLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= _provider._minimumLevel;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            _provider.Write(_category, logLevel, eventId, formatter(state, exception), exception);
        }
    }
}

public static class FileLoggingExtensions
{
    public static ILoggingBuilder AddAiFileLogger(this ILoggingBuilder builder, string directory, LogLevel minimumLevel = LogLevel.Information)
    {
        builder.AddProvider(new FileLoggerProvider(directory, minimumLevel));
        return builder;
    }
}
