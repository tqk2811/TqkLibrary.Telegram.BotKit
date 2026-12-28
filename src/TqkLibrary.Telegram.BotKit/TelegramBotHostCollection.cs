namespace TqkLibrary.Telegram.BotKit
{
    /// <summary>
    /// Manages many <see cref="TelegramBotHost"/> instances — one per token.
    /// Thread-safe; registered as a singleton.
    /// </summary>
    public sealed class TelegramBotHostCollection : IAsyncDisposable
    {
        // key = BotToken
        readonly ConcurrentDictionary<string, TelegramBotHost> _hosts = new(StringComparer.OrdinalIgnoreCase);
        // key = WebhookPath (resolved from token via IBotWebhookPathResolver) — used to route incoming webhooks
        readonly ConcurrentDictionary<string, TelegramBotHost> _webhookHosts = new(StringComparer.Ordinal);
        // Per-token in-flight start. The first caller to GetOrAdd publishes the Lazy that wraps
        // StartHostAsync; concurrent callers for the same token await the same Task. Callers for
        // different tokens never block each other (was: a single global SemaphoreSlim).
        readonly ConcurrentDictionary<string, Lazy<Task<TelegramBotHost>>> _startTasks =
            new(StringComparer.OrdinalIgnoreCase);

        readonly IServiceProvider _serviceProvider;
        readonly ModuleActionRegistry _registry;
        readonly ILoggerFactory _loggerFactory;
        readonly ILogger<TelegramBotHostCollection> _logger;
        readonly IBotWebhookPathResolver _pathResolver;
        readonly IBotWebhookSecretResolver _secretResolver;

        public TelegramBotHostCollection(
            IServiceProvider serviceProvider,
            ModuleActionRegistry registry,
            ILoggerFactory loggerFactory,
            IBotWebhookPathResolver pathResolver,
            IBotWebhookSecretResolver secretResolver)
        {
            _serviceProvider = serviceProvider;
            _registry = registry;
            _loggerFactory = loggerFactory;
            _logger = loggerFactory.CreateLogger<TelegramBotHostCollection>();
            _pathResolver = pathResolver;
            _secretResolver = secretResolver;
        }

        // ── Public API ─────────────────────────────────────────────────────────

        /// <summary>
        /// Add a bot and start it in long-polling mode. If the bot is already added,
        /// the existing host is returned (mode is whatever it was first started with).
        /// </summary>
        public Task<TelegramBotHost> AddAndStartPollingAsync(string token, CancellationToken cancellationToken = default)
            => AddAndStartCoreAsync(token, webhookBaseUrl: null, cancellationToken);

        /// <summary>
        /// Add a bot and start it in webhook mode. The full webhook URL is built as
        /// <c>{webhookBaseUrl}/{path}</c> where <c>path</c> comes from
        /// <see cref="IBotWebhookPathResolver"/>; Telegram's <c>secret_token</c> comes from
        /// <see cref="IBotWebhookSecretResolver"/> (exposed as <see cref="TelegramBotHost.WebhookSecret"/>). If the bot is already added, the existing host is
        /// returned (mode + URL come from the first registration).
        /// </summary>
        public Task<TelegramBotHost> AddAndStartWebhookAsync(string token, string webhookBaseUrl, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(webhookBaseUrl))
                throw new ArgumentException("webhookBaseUrl must not be empty.", nameof(webhookBaseUrl));
            return AddAndStartCoreAsync(token, webhookBaseUrl, cancellationToken);
        }

        Task<TelegramBotHost> AddAndStartCoreAsync(string token, string? webhookBaseUrl, CancellationToken cancellationToken)
        {
            if (_hosts.TryGetValue(token, out TelegramBotHost? existing))
                return Task.FromResult(existing);

            Lazy<Task<TelegramBotHost>> lazy = _startTasks.GetOrAdd(
                token,
                t => new Lazy<Task<TelegramBotHost>>(
                    () => StartHostAsync(t, webhookBaseUrl, cancellationToken),
                    LazyThreadSafetyMode.ExecutionAndPublication));

            return AwaitStartAsync(token, lazy, cancellationToken);
        }

        async Task<TelegramBotHost> AwaitStartAsync(string token, Lazy<Task<TelegramBotHost>> lazy, CancellationToken cancellationToken)
        {
            // The Lazy captures the FIRST caller's cancellation token. Subsequent callers wait on
            // the same Task and would otherwise ignore their own cancellation. Wrap with
            // Task.WaitAsync so each caller can bail when its own CT cancels — without disturbing
            // the start itself, which keeps running for callers that haven't cancelled.
            Task<TelegramBotHost> task = lazy.Value;
            try
            {
#if NET6_0_OR_GREATER
                TelegramBotHost host = await task.WaitAsync(cancellationToken);
#else
                TelegramBotHost host = await WaitAsyncShim(task, cancellationToken);
#endif
                EvictStartLazy(token, lazy);
                return host;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Caller-side cancel: the underlying start task may still be running for other
                // waiters. Don't evict — let them succeed (or fail and evict themselves).
                throw;
            }
            catch
            {
                // Real start failure: evict so the next call can retry.
                EvictStartLazy(token, lazy);
                throw;
            }
        }

#if !NET6_0_OR_GREATER
        static async Task<T> WaitAsyncShim<T>(Task<T> task, CancellationToken cancellationToken)
        {
            if (!cancellationToken.CanBeCanceled || task.IsCompleted) return await task;
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(s => ((TaskCompletionSource<T>)s!).TrySetCanceled(), tcs))
            {
                Task<T> winner = await Task.WhenAny(task, tcs.Task);
                if (winner == tcs.Task) throw new OperationCanceledException(cancellationToken);
            }
            return await task;
        }
#endif

        void EvictStartLazy(string token, Lazy<Task<TelegramBotHost>> lazy)
        {
            // Compare-then-remove via the KeyValuePair overload (or its ICollection equivalent on
            // netstandard2.0) ensures we don't drop a fresh Lazy that another thread just installed.
#if NET5_0_OR_GREATER
            _startTasks.TryRemove(new KeyValuePair<string, Lazy<Task<TelegramBotHost>>>(token, lazy));
#else
            ((ICollection<KeyValuePair<string, Lazy<Task<TelegramBotHost>>>>)_startTasks)
                .Remove(new KeyValuePair<string, Lazy<Task<TelegramBotHost>>>(token, lazy));
#endif
        }

        async Task<TelegramBotHost> StartHostAsync(string token, string? webhookBaseUrl, CancellationToken cancellationToken)
        {
            string? webhookPath = null;
            string? webhookUrl = null;
            string? webhookSecret = null;
            if (webhookBaseUrl is not null)
            {
                webhookPath = _pathResolver.ResolvePath(token);
                BotWebhookPathValidator.Validate(webhookPath, _pathResolver.GetType().Name);
                webhookUrl = $"{webhookBaseUrl.TrimEnd('/')}/{webhookPath}";
                webhookSecret = _secretResolver.ResolveSecret(token);
                BotWebhookSecretValidator.Validate(webhookSecret, _secretResolver.GetType().Name);
            }

            TelegramBotHost host = new(
                token, webhookUrl, webhookPath, webhookSecret,
                _serviceProvider, _registry, _loggerFactory);

            await host.StartAsync(cancellationToken);

            // StartAsync already registered the webhook with Telegram (or started polling). If
            // installing into the dictionaries throws after that point, Telegram still believes
            // it should push updates here — clean up before bubbling, otherwise the webhook is
            // an orphan we have no record of.
            try
            {
                _hosts[token] = host;
                if (webhookPath is not null)
                    _webhookHosts[webhookPath] = host;
            }
            catch
            {
                try { await host.StopAsync(); }
                catch (Exception stopEx)
                {
                    _logger.LogWarning(stopEx, "Bot {BotId}: rollback after failed registration also failed", host.BotId);
                }
                throw;
            }

            return host;
        }

        /// <summary>Stop the bot and remove it from the collection.</summary>
        public async Task StopAsync(string token)
        {
            if (_hosts.TryRemove(token, out TelegramBotHost? host))
            {
                await host.StopAsync();
                if (host.WebhookPath is not null)
                    _webhookHosts.TryRemove(host.WebhookPath, out _);
            }
            else
            {
                _logger.LogWarning("StopAsync: token not found in collection");
            }
        }

        public bool Contains(string token) => _hosts.ContainsKey(token);

        /// <summary>Returns the host for the given token, or null if not added.</summary>
        public TelegramBotHost? GetHost(string token)
            => _hosts.TryGetValue(token, out TelegramBotHost? h) ? h : null;

        /// <summary>
        /// Returns the webhook-mode host registered under <paramref name="webhookPath"/>, or null.
        /// Use it in the webhook endpoint to check the secret header via
        /// <see cref="TelegramBotHost.IsValidSecretToken"/> before calling <see cref="HandleWebhookUpdateAsync(string, Update, CancellationToken)"/>.
        /// </summary>
        public TelegramBotHost? GetHostByWebhookPath(string webhookPath)
            => _webhookHosts.TryGetValue(webhookPath, out TelegramBotHost? h) ? h : null;

        public bool IsRunning(string token)
            => _hosts.TryGetValue(token, out TelegramBotHost? h) && h.IsRunning;

        /// <summary>Number of bots currently running.</summary>
        public int RunningCount => _hosts.Values.Count(h => h.IsRunning);

        /// <summary>
        /// Routes a webhook update to the correct bot. The bot must already be registered
        /// via <see cref="AddAndStartWebhookAsync"/>; if it isn't, the update is dropped
        /// (warning logged). Use the overload with <c>webhookBaseUrl</c> if you want
        /// on-demand auto-start via <see cref="IBotTokenResolver"/>.
        /// </summary>
        public async Task HandleWebhookUpdateAsync(string webhookPath, Update update, CancellationToken cancellationToken = default)
        {
            if (_webhookHosts.TryGetValue(webhookPath, out TelegramBotHost? host))
            {
                await host.ProcessUpdateAsync(update, cancellationToken);
            }
            else
            {
                // The path itself is never logged (here and below): readers of the log must not learn a webhook address.
                _logger.LogWarning(
                    "HandleWebhookUpdateAsync: webhookPath not registered. " +
                    "Use the overload with webhookBaseUrl to enable on-demand auto-start.");
            }
        }

        /// <summary>
        /// Routes a webhook update to the correct bot, auto-starting via
        /// <see cref="IBotTokenResolver"/> if the bot is not yet registered.
        /// <paramref name="webhookBaseUrl"/> is required only for the auto-start path so
        /// the lib can register the webhook URL with Telegram.
        /// </summary>
        public async Task HandleWebhookUpdateAsync(string webhookPath, string webhookBaseUrl, Update update, CancellationToken cancellationToken = default)
        {
            if (!_webhookHosts.TryGetValue(webhookPath, out TelegramBotHost? host))
            {
                using IServiceScope scope = _serviceProvider.CreateScope();
                IBotTokenResolver? resolver = scope.ServiceProvider.GetService<IBotTokenResolver>();
                if (resolver is null)
                {
                    _logger.LogWarning("HandleWebhookUpdateAsync: unknown webhookPath and IBotTokenResolver not registered");
                    return;
                }

                string? token = await resolver.GetBotTokenAsync(webhookPath, cancellationToken);
                if (token is null)
                {
                    _logger.LogWarning("HandleWebhookUpdateAsync: webhookPath not found by IBotTokenResolver");
                    return;
                }

                host = await AddAndStartWebhookAsync(token, webhookBaseUrl, cancellationToken);
                _logger.LogInformation("Bot {BotId} started on-demand from a webhook update", host.BotId);
            }

            await host.ProcessUpdateAsync(update, cancellationToken);
        }

        // ── Dispose ────────────────────────────────────────────────────────────

        public async ValueTask DisposeAsync()
        {
            foreach (TelegramBotHost host in _hosts.Values)
                await host.DisposeAsync();
            _hosts.Clear();
            _webhookHosts.Clear();
        }
    }
}
