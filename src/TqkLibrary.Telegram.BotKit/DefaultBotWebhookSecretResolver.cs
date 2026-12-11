using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace TqkLibrary.Telegram.BotKit
{
    /// <summary>
    /// Default <see cref="IBotWebhookSecretResolver"/>: 32 random bytes (lowercase hex, 64 chars)
    /// drawn once per bot token per resolver instance and cached for the process lifetime.
    /// The secret changes on every process restart, which is fine because <c>setWebhook</c>
    /// runs on every start. Several processes serving the same bot would overwrite each
    /// other's secret: register your own resolver (e.g. read from configuration) in that case.
    /// </summary>
    public sealed class DefaultBotWebhookSecretResolver : IBotWebhookSecretResolver
    {
        readonly ConcurrentDictionary<string, string> _secrets = new(StringComparer.Ordinal);

        public string ResolveSecret(string botToken)
        {
            if (botToken is null) throw new ArgumentNullException(nameof(botToken));
            return _secrets.GetOrAdd(botToken, _ => CreateSecret());
        }

        static string CreateSecret()
        {
            byte[] bytes = new byte[32];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
                rng.GetBytes(bytes);

            char[] chars = new char[bytes.Length * 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                int b = bytes[i];
                chars[i * 2] = ToHexLower(b >> 4);
                chars[i * 2 + 1] = ToHexLower(b & 0xF);
            }
            return new string(chars);
        }

        static char ToHexLower(int v) => (char)(v < 10 ? '0' + v : 'a' + (v - 10));
    }
}
