using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace SwiftMail.Infrastructure.Logging;

/// <summary>
/// Diagnostic log files (one per day, 7 days kept) with redaction of e-mail addresses, tokens and passwords.
/// Message contents are never logged by SwiftMail.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _directory;
    private readonly LogLevel _minLevel;
    private readonly BlockingCollection<string> _queue = new(new ConcurrentQueue<string>(), 10_000);
    private readonly Thread _writer;

    public FileLoggerProvider(string directory, LogLevel minLevel = LogLevel.Information)
    {
        _directory = directory;
        _minLevel = minLevel;
        Directory.CreateDirectory(directory);
        CleanupOldFiles();
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = "SwiftMail log writer" };
        _writer.Start();
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    internal void Enqueue(string line)
    {
        if (!_queue.IsAddingCompleted) _queue.TryAdd(line);
    }

    private void WriteLoop()
    {
        foreach (var line in _queue.GetConsumingEnumerable())
        {
            try
            {
                File.AppendAllText(Path.Combine(_directory, $"swiftmail-{DateTime.Now:yyyyMMdd}.log"), line + Environment.NewLine, Encoding.UTF8);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private void CleanupOldFiles()
    {
        try
        {
            foreach (var f in new DirectoryInfo(_directory).EnumerateFiles("swiftmail-*.log").Where(f => f.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-7)))
                f.Delete();
        }
        catch (IOException) { }
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _writer.Join(TimeSpan.FromSeconds(2));
    }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        private readonly string _category = category[(category.LastIndexOf('.') + 1)..];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= provider._minLevel && logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var sb = new StringBuilder();
            sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(' ').Append(logLevel.ToString()[..4].ToUpperInvariant())
              .Append(' ').Append(_category).Append(": ").Append(LogRedactor.Redact(formatter(state, exception)));
            if (exception is not null)
                sb.Append(Environment.NewLine).Append("  ").Append(exception.GetType().FullName).Append(": ").Append(LogRedactor.Redact(exception.Message))
                  .Append(Environment.NewLine).Append(exception.StackTrace);
            provider.Enqueue(sb.ToString());
        }
    }
}

public static partial class LogRedactor
{
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        text = Secrets().Replace(text, m => m.Groups[1].Value + "=[REDACTED]");
        text = Bearer().Replace(text, "Bearer [REDACTED]");
        text = LongTokens().Replace(text, "[REDACTED]");
        text = Emails().Replace(text, m => m.Value[0] + "***@" + m.Groups[1].Value);
        return text;
    }

    [GeneratedRegex(@"(?i)\b(password|passwd|pwd|senha|access_token|refresh_token|client_secret|token|code|code_verifier)\s*[=:]\s*[^\s&,;""]+")]
    private static partial Regex Secrets();

    [GeneratedRegex(@"(?i)bearer\s+[A-Za-z0-9\-\._~\+/]+=*")]
    private static partial Regex Bearer();

    [GeneratedRegex(@"[A-Za-z0-9\-_\.\+/]{40,}={0,2}")]
    private static partial Regex LongTokens();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@([A-Za-z0-9.\-]+\.[A-Za-z]{2,})")]
    private static partial Regex Emails();
}
