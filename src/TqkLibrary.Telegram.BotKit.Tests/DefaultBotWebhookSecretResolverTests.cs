namespace TqkLibrary.Telegram.BotKit.Tests;

[TestClass]
public class DefaultBotWebhookSecretResolverTests
{
    [TestMethod]
    public void ResolveSecret_ProducesLowercaseHex64()
    {
        var r = new DefaultBotWebhookSecretResolver();
        string actual = r.ResolveSecret("123456:ABC");
        Assert.AreEqual(64, actual.Length);
        Assert.IsTrue(actual.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')));
        BotWebhookSecretValidator.Validate(actual, nameof(DefaultBotWebhookSecretResolver));
    }

    [TestMethod]
    public void ResolveSecret_Stable_PerTokenInSameInstance()
    {
        var r = new DefaultBotWebhookSecretResolver();
        Assert.AreEqual(r.ResolveSecret("token"), r.ResolveSecret("token"));
    }

    [TestMethod]
    public void ResolveSecret_DifferentTokens_DifferentSecrets()
    {
        var r = new DefaultBotWebhookSecretResolver();
        Assert.AreNotEqual(r.ResolveSecret("a"), r.ResolveSecret("b"));
    }

    [TestMethod]
    public void ResolveSecret_DifferentInstances_DifferentSecrets()
    {
        Assert.AreNotEqual(
            new DefaultBotWebhookSecretResolver().ResolveSecret("token"),
            new DefaultBotWebhookSecretResolver().ResolveSecret("token"));
    }

    [TestMethod]
    public void ResolveSecret_DiffersFromPath()
    {
        const string token = "123456:ABC";
        Assert.AreNotEqual(
            new DefaultBotWebhookPathResolver().ResolvePath(token),
            new DefaultBotWebhookSecretResolver().ResolveSecret(token));
    }

    [TestMethod]
    public void ResolveSecret_Null_Throws()
    {
        var r = new DefaultBotWebhookSecretResolver();
        Assert.ThrowsExactly<ArgumentNullException>(() => r.ResolveSecret(null!));
    }

    [TestMethod]
    public void Validator_IllegalChar_MessageDoesNotLeakSecret()
    {
        const string secret = "abc$SECRETVALUE";
        var ex = Assert.ThrowsExactly<InvalidOperationException>(
            () => BotWebhookSecretValidator.Validate(secret, "X"));
        Assert.IsFalse(ex.Message.Contains("SECRETVALUE"));
    }
}
