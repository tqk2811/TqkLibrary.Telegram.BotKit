namespace TqkLibrary.Telegram.BotKit
{
    /// <summary>
    /// Produces the Telegram <c>secret_token</c> sent with <c>setWebhook</c>. Telegram echoes it
    /// back in the <c>X-Telegram-Bot-Api-Secret-Token</c> header of every webhook request, so the
    /// app can reject forged updates.
    ///
    /// The secret MUST differ from the webhook path (<see cref="IBotWebhookPathResolver"/>) and
    /// MUST NOT be derivable from the bot token: anyone holding the token can call
    /// <c>getWebhookInfo</c> (which returns the full URL, path included) or hash the token
    /// themselves. Same format rules as the path: 1-256 chars in <c>[A-Za-z0-9_-]</c>.
    /// </summary>
    public interface IBotWebhookSecretResolver
    {
        string ResolveSecret(string botToken);
    }

    /// <summary>
    /// Validation helpers for secrets returned by <see cref="IBotWebhookSecretResolver"/>.
    /// Error messages never include the secret value.
    /// </summary>
    public static class BotWebhookSecretValidator
    {
        public const int MaxLength = 256;

        public static void Validate(string secret, string resolverName)
        {
            if (secret is null)
                throw new InvalidOperationException(
                    $"IBotWebhookSecretResolver '{resolverName}' returned null. " +
                    $"Webhook secret must be 1-{MaxLength} chars in [A-Za-z0-9_-].");
            if (secret.Length == 0 || secret.Length > MaxLength)
                throw new InvalidOperationException(
                    $"IBotWebhookSecretResolver '{resolverName}' returned a secret of length {secret.Length}. " +
                    $"Webhook secret must be 1-{MaxLength} chars in [A-Za-z0-9_-].");
            for (int i = 0; i < secret.Length; i++)
            {
                char c = secret[i];
                bool ok = (c >= 'A' && c <= 'Z')
                       || (c >= 'a' && c <= 'z')
                       || (c >= '0' && c <= '9')
                       || c == '_' || c == '-';
                if (!ok)
                    throw new InvalidOperationException(
                        $"IBotWebhookSecretResolver '{resolverName}' returned a secret containing an illegal char " +
                        $"at index {i}. Allowed chars: [A-Za-z0-9_-].");
            }
        }
    }
}
