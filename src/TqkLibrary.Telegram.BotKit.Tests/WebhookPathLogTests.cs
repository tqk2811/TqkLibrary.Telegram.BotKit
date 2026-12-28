using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace TqkLibrary.Telegram.BotKit.Tests;

/// <summary>The webhook path must never reach the log: whoever reads the log would learn the webhook address.</summary>
[TestClass]
public class WebhookPathLogTests
{
    const string Token = "123456:ABCdefGHIjkl";
    const string Path = "0123456789abcdefPATH";

    readonly CapturingLoggerFactory _logs = new();

    static ModuleActionRegistry CreateRegistry() => new(Array.Empty<Assembly>(), Array.Empty<Type>(), Array.Empty<Type>());

    TelegramBotHostCollection CreateCollection(IServiceCollection services) => new(
        services.BuildServiceProvider(), CreateRegistry(), _logs,
        new DefaultBotWebhookPathResolver(), new DefaultBotWebhookSecretResolver());

    void AssertLoggedWithoutPath()
    {
        Assert.HasCount(1, _logs.Entries);
        Assert.IsFalse(_logs.Entries[0].Contains(Path), _logs.Entries[0]);
    }

    [TestMethod]
    [DataRow("https://example.com/tg")]
    [DataRow("https://example.com/" + Path)]
    public void WebhookSet_LogsBaseUrlOnly(string baseUrl)
    {
        var host = new TelegramBotHost(Token, baseUrl + "/" + Path, Path, "secret_1",
            new ServiceCollection().BuildServiceProvider(), CreateRegistry(), _logs);

        host.LogWebhookSet("my_bot");

        Assert.HasCount(1, _logs.Entries);
        string entry = _logs.Entries[0];
        Assert.IsTrue(entry.Contains("webhook set: " + baseUrl + "/***"), entry);
        Assert.IsFalse(entry.Contains("/" + Path + "/" + Path), entry);
        Assert.IsFalse(entry.Contains("secret_1"), entry);
    }

    [TestMethod]
    public async Task UnregisteredPath_IsNotLogged()
    {
        await using TelegramBotHostCollection bots = CreateCollection(new ServiceCollection());
        await bots.HandleWebhookUpdateAsync(Path, new Update());
        AssertLoggedWithoutPath();
    }

    [TestMethod]
    public async Task UnknownPathWithoutTokenResolver_IsNotLogged()
    {
        await using TelegramBotHostCollection bots = CreateCollection(new ServiceCollection());
        await bots.HandleWebhookUpdateAsync(Path, "https://example.com/tg", new Update());
        AssertLoggedWithoutPath();
    }

    [TestMethod]
    public async Task PathNotFoundByTokenResolver_IsNotLogged()
    {
        await using TelegramBotHostCollection bots = CreateCollection(
            new ServiceCollection().AddSingleton<IBotTokenResolver, EmptyTokenResolver>());
        await bots.HandleWebhookUpdateAsync(Path, "https://example.com/tg", new Update());
        AssertLoggedWithoutPath();
    }

    sealed class EmptyTokenResolver : IBotTokenResolver
    {
        public Task<string?> GetBotTokenAsync(string webhookPath, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);
    }

    /// <summary>Keeps the message and the structured values of each entry (a sink may store either).</summary>
    sealed class CapturingLoggerFactory : ILoggerFactory, ILogger
    {
        public List<string> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            string values = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join("; ", pairs.Select(x => $"{x.Key}={x.Value}"))
                : string.Empty;
            Entries.Add($"{formatter(state, exception)} | {values}");
        }
    }
}
