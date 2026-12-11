using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace TqkLibrary.Telegram.BotKit.Tests;

[TestClass]
public class TelegramBotHostSecretTests
{
    const string Token = "123456:ABCdefGHIjkl";

    static TelegramBotHost CreateHost(string? path, string? secret)
    {
        var registry = new ModuleActionRegistry(Array.Empty<Assembly>(), Array.Empty<Type>(), Array.Empty<Type>());
        var sp = new ServiceCollection().BuildServiceProvider();
        string? url = path is null ? null : "https://example.com/tg/" + path;
        return new TelegramBotHost(Token, url, path, secret, sp, registry, NullLoggerFactory.Instance);
    }

    [TestMethod]
    public void WebhookSecret_DiffersFromWebhookPath()
    {
        string path = new DefaultBotWebhookPathResolver().ResolvePath(Token);
        string secret = new DefaultBotWebhookSecretResolver().ResolveSecret(Token);
        TelegramBotHost host = CreateHost(path, secret);
        Assert.AreEqual(secret, host.WebhookSecret);
        Assert.AreNotEqual(host.WebhookPath, host.WebhookSecret);
    }

    [TestMethod]
    public void IsValidSecretToken_ComparesExactly()
    {
        TelegramBotHost host = CreateHost("path", "secret_1");
        Assert.IsTrue(host.IsValidSecretToken("secret_1"));
        Assert.IsFalse(host.IsValidSecretToken("secret_2"));
        Assert.IsFalse(host.IsValidSecretToken("secret"));
        Assert.IsFalse(host.IsValidSecretToken("path"));
        Assert.IsFalse(host.IsValidSecretToken(null));
    }

    [TestMethod]
    public void IsValidSecretToken_PollingMode_AlwaysFalse()
    {
        TelegramBotHost host = CreateHost(null, null);
        Assert.IsNull(host.WebhookSecret);
        Assert.IsFalse(host.IsValidSecretToken(""));
    }
}
