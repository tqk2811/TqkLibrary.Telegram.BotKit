using System.Globalization;
using Microsoft.Extensions.Localization;

namespace TqkLibrary.Telegram.BotKit
{
    /// <summary>
    /// Manages the lifecycle of a single bot. Mode (polling vs webhook) is fixed at
    /// construction time by <see cref="TelegramBotHostCollection"/> and stored on the
    /// instance, so <see cref="StartAsync"/> can restart with the original mode.
    /// </summary>
    public sealed class TelegramBotHost : IAsyncDisposable
    {
        readonly string _token;
        readonly TelegramBotClient _botClient;
        readonly IServiceProvider _serviceProvider;
        readonly ModuleActionRegistry _registry;
        readonly ILoggerFactory _loggerFactory;
        readonly ILogger<TelegramBotHost> _logger;
        readonly string? _webhookUrl;

        // Non-null only while running; read lock-free by ProcessUpdateAsync on webhook threads.
        volatile BotUpdateDispatcher? _dispatcher;
        CancellationTokenSource? _cts;
        Task? _receiveTask;
        // Serializes StartAsync/StopAsync. Never disposed: SemaphoreSlim holds no unmanaged
        // resource unless AvailableWaitHandle is touched, and disposing would break late callers.
        readonly SemaphoreSlim _lifecycleLock = new(1, 1);
        // Set for the duration of an update handler run by this host (polling loop or webhook), so
        // StopAsync can detect it is being called from inside a handler and avoid awaiting the very
        // polling task that is awaiting that handler.
        static readonly AsyncLocal<TelegramBotHost?> _currentHandlerHost = new();
        // A handler asked to stop while another lifecycle call held the lock (typically StartAsync
        // still finishing while the first update already runs). Applied by whoever gets the lock next.
        volatile bool _stopRequestedFromHandler;

        /// <summary>Telegram UserId of the bot — populated after a successful <see cref="StartAsync"/>.</summary>
        public long BotId { get; private set; }

        public bool IsRunning { get; private set; }

        public bool IsWebhookMode => _webhookUrl is not null;

        /// <summary>
        /// Webhook URL path segment / Telegram <c>secret_token</c> derived from the bot
        /// token by <see cref="IBotWebhookPathResolver"/>. <c>null</c> in polling mode.
        /// </summary>
        public string? WebhookPath { get; }

        internal TelegramBotHost(
            string token,
            string? webhookUrl,
            string? webhookPath,
            IServiceProvider serviceProvider,
            ModuleActionRegistry registry,
            ILoggerFactory loggerFactory,
            HttpClient? httpClient = null)
        {
            _token = token;
            _webhookUrl = webhookUrl;
            WebhookPath = webhookPath;
            _botClient = new TelegramBotClient(token, httpClient);
            _serviceProvider = serviceProvider;
            _registry = registry;
            _loggerFactory = loggerFactory;
            _logger = loggerFactory.CreateLogger<TelegramBotHost>();
        }

        /// <summary>
        /// Starts (or restarts) the bot using the mode chosen at construction.
        ///   - Webhook → registers the URL with Telegram; <see cref="WebhookPath"/> is sent as <c>secret_token</c>.
        ///   - Polling → calls <c>StartReceiving</c> against Telegram.
        /// </summary>
        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            // Serialize start/stop: two concurrent StartAsync calls on the same host would otherwise
            // both pass the IsRunning check, create two dispatchers and two polling loops (409 from
            // Telegram) and leak the first CancellationTokenSource.
            await _lifecycleLock.WaitAsync(cancellationToken);
            try
            {
                if (IsRunning) return;
                _stopRequestedFromHandler = false;

                User me = await _botClient.GetMe(cancellationToken);
                BotId = me.Id;

                // Published to _dispatcher only after every Telegram call succeeded, so a failed
                // start leaves the host fully stopped (ProcessUpdateAsync keeps rejecting updates).
                BotUpdateDispatcher dispatcher = new(
                    _botClient, _token, BotId,
                    _serviceProvider, _registry,
                    _loggerFactory,
                    botUsername: me.Username);

                TelegramBotKitOptions? kitOptions = _serviceProvider.GetService<TelegramBotKitOptions>();
                IEnumerable<UpdateType>? allowedUpdates = kitOptions?.AllowedUpdates;

                if (_webhookUrl is not null)
                {
                    await _botClient.SetWebhook(
                        _webhookUrl,
                        allowedUpdates: allowedUpdates,
                        secretToken: WebhookPath,
                        cancellationToken: cancellationToken);
                    _logger.LogInformation("Bot {BotId} (@{Username}) webhook set: {Url}", BotId, me.Username, _webhookUrl);
                }
                else
                {
                    await _botClient.DeleteWebhook(dropPendingUpdates: true, cancellationToken: cancellationToken);
                    // CTS created only after the last call that can throw, so a failed start doesn't leak it.
                    _cts = new CancellationTokenSource();
                    // ReceiveAsync (vs fire-and-forget StartReceiving) returns the polling Task so
                    // StopAsync can await it before disposing the CTS — otherwise an in-flight handler
                    // touching _cts.Token after Dispose would throw ObjectDisposedException.
                    _receiveTask = _botClient.ReceiveAsync(
                        updateHandler: new HostUpdateHandler(this, dispatcher),
                        receiverOptions: new ReceiverOptions { AllowedUpdates = allowedUpdates?.ToArray() },
                        cancellationToken: _cts.Token);
                    _logger.LogInformation("Bot {BotId} (@{Username}) started polling", BotId, me.Username);
                }
                _dispatcher = dispatcher;
                IsRunning = true;
            }
            finally
            {
                _lifecycleLock.Release();
            }
            // A handler may have asked to stop while this start still held the lock.
            ApplyPendingStopFromHandler();
        }

        /// <summary>
        /// Stops the bot.
        /// Webhook mode → deletes the webhook on Telegram.
        /// Polling mode → cancels the StartReceiving token.
        /// After this returns, <see cref="ProcessUpdateAsync"/> rejects updates until the next start.
        /// <para>
        /// May be called from inside an update handler of this same host (e.g. a <c>/stop</c> command).
        /// In that case the polling loop cannot be awaited (it is waiting for the calling handler), so
        /// the host is marked stopped and the polling token is cancelled, then the call returns
        /// immediately without waiting for the loop to finish; the loop ends once the handler returns.
        /// </para>
        /// </summary>
        public async Task StopAsync()
        {
            if (ReferenceEquals(_currentHandlerHost.Value, this))
            {
                StopFromHandler();
                return;
            }
            await _lifecycleLock.WaitAsync();
            try
            {
                if (!IsRunning) return;

                // Stop accepting webhook updates first: a stopped host must not run handlers.
                _dispatcher = null;

                if (IsWebhookMode)
                {
                    try
                    {
                        await _botClient.DeleteWebhook(cancellationToken: default);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Bot {BotId}: failed to delete webhook on stop", BotId);
                    }
                }
                else if (_cts is not null)
                {
#if NET8_0_OR_GREATER
                    await _cts.CancelAsync();
#else
                    _cts.Cancel();
#endif
                    if (_receiveTask is not null)
                    {
                        try { await _receiveTask; }
                        catch (OperationCanceledException) { /* expected on cancel */ }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Bot {BotId}: polling task ended with exception during stop", BotId);
                        }
                        _receiveTask = null;
                    }
                    _cts.Dispose();
                    _cts = null;
                }

                IsRunning = false;
                _logger.LogInformation("Bot {BotId} stopped", BotId);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        void StopFromHandler()
        {
            // Cancel first and without the lifecycle lock: if another thread is inside StopAsync
            // awaiting the polling task, taking the lock here would deadlock against it.
            _stopRequestedFromHandler = true;
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { /* a concurrent stop already disposed it */ }
            ApplyPendingStopFromHandler();
        }

        void ApplyPendingStopFromHandler()
        {
            if (!_stopRequestedFromHandler || !_lifecycleLock.Wait(0))
                return; // nothing pending, or another lifecycle call holds the lock and re-checks after release.
            try
            {
                if (!_stopRequestedFromHandler) return;
                _stopRequestedFromHandler = false;
                try { _cts?.Cancel(); } catch (ObjectDisposedException) { /* a concurrent stop already disposed it */ }
                if (!IsRunning) return;
                _dispatcher = null;
                // The cancelled CTS is dropped without Dispose: the loop still reads its token.
                _cts = null;
                _receiveTask = null;
                IsRunning = false;
                _logger.LogInformation("Bot {BotId} stopped from inside its own handler", BotId);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        sealed class HostUpdateHandler(TelegramBotHost host, BotUpdateDispatcher dispatcher) : IUpdateHandler
        {
            public async Task HandleUpdateAsync(ITelegramBotClient botClient, Update update, CancellationToken cancellationToken)
            {
                _currentHandlerHost.Value = host;
                try { await dispatcher.HandleUpdateAsync(botClient, update, cancellationToken); }
                finally { _currentHandlerHost.Value = null; }
            }

            public Task HandleErrorAsync(ITelegramBotClient botClient, Exception exception, HandleErrorSource source, CancellationToken cancellationToken)
                => dispatcher.HandleErrorAsync(botClient, exception, source, cancellationToken);
        }

        /// <summary>
        /// Push /command list to Telegram (SetMyCommands) from a specific <typeparamref name="TCommand"/>
        /// class registered in <see cref="ModuleActionRegistry"/>. Call manually after
        /// <see cref="StartAsync"/> — not automatic. If the class has no commands with descriptions, no-op.
        ///
        /// <paramref name="scope"/> and <paramref name="languageCode"/> map to Telegram's SetMyCommands
        /// parameters: pass <see cref="BotCommandScope"/> subclasses (BotCommandScopeChat, etc.) to
        /// target a specific chat/user, and a BCP-47 tag to publish a per-language menu.
        /// </summary>
        public Task SetCommandsAsync<TCommand>(
            CultureInfo? culture = null,
            BotCommandScope? scope = null,
            string? languageCode = null,
            CancellationToken cancellationToken = default)
            where TCommand : Handlers.CommandModule
            => SetCommandsAsync(typeof(TCommand), culture, scope, languageCode, cancellationToken);

        /// <inheritdoc cref="SetCommandsAsync{TCommand}"/>
        public async Task SetCommandsAsync(
            Type commandType,
            CultureInfo? culture = null,
            BotCommandScope? scope = null,
            string? languageCode = null,
            CancellationToken cancellationToken = default)
        {
            if (commandType is null) throw new ArgumentNullException(nameof(commandType));
            if (!IsRunning) throw new InvalidOperationException($"Bot {BotId} is not started.");
            // IStringLocalizer (when registered) lets attributes that omit DescriptionResourceType
            // still resolve via the registered fallback localizer, with culture flipped per request.
            // Resolve through a temporary scope so a user who registered IStringLocalizer as Scoped
            // (rare but legal) doesn't trip the "Cannot resolve scoped from root" guard.
            using IServiceScope diScope = _serviceProvider.CreateScope();
            IStringLocalizer? localizer = diScope.ServiceProvider.GetService<IStringLocalizer>();
            List<BotCommand> commands = _registry.GetBotCommands(commandType, culture, localizer).ToList();
            if (commands.Count == 0)
            {
                _logger.LogWarning(
                    "Bot {BotId}: SetCommandsAsync({Type}, culture={Culture}, languageCode={Lang}) resolved 0 commands — " +
                    "attribute Description/DescriptionResourceName missing, or the fallback IStringLocalizer is not registered. " +
                    "Telegram menu unchanged.",
                    BotId, commandType.Name, culture?.Name ?? "(null)", languageCode ?? "(null)");
                return;
            }
            await _botClient.SetMyCommands(commands, scope: scope, languageCode: languageCode, cancellationToken: cancellationToken);
            _logger.LogInformation(
                "Bot {BotId}: published {Count} command(s) for {Type} (culture={Culture}, languageCode={Lang}, scope={Scope}): {Commands}",
                BotId, commands.Count, commandType.Name, culture?.Name ?? "(null)", languageCode ?? "(null)",
                scope?.GetType().Name ?? "(default)",
                string.Join(", ", commands.Select(c => $"/{c.Command}={c.Description}")));
        }

        /// <summary>
        /// Push a pre-built <see cref="BotCommand"/> list to Telegram (SetMyCommands). Use when the
        /// caller wants full control over the description text — bypasses <see cref="ModuleActionRegistry"/>
        /// and any attribute-based localization. Useful when descriptions come from a non-resx source
        /// (e.g. a custom dictionary, database, or runtime-built per-user catalog).
        /// </summary>
        public async Task SetCommandsAsync(
            IEnumerable<BotCommand> commands,
            BotCommandScope? scope = null,
            string? languageCode = null,
            CancellationToken cancellationToken = default)
        {
            if (commands is null) throw new ArgumentNullException(nameof(commands));
            if (!IsRunning) throw new InvalidOperationException($"Bot {BotId} is not started.");
            await _botClient.SetMyCommands(commands, scope: scope, languageCode: languageCode, cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Delete the registered /command list on Telegram (DeleteMyCommands). When <paramref name="scope"/>
        /// is null Telegram clears the default scope; pass a scope to clear only that scope.
        /// </summary>
        public async Task ClearCommandsAsync(
            BotCommandScope? scope = null,
            string? languageCode = null,
            CancellationToken cancellationToken = default)
        {
            if (!IsRunning) throw new InvalidOperationException($"Bot {BotId} is not started.");
            await _botClient.DeleteMyCommands(scope: scope, languageCode: languageCode, cancellationToken: cancellationToken);
        }

        /// <summary>
        /// Process an update received from the webhook endpoint.
        /// Webhook-mode only; polling mode receives updates automatically via StartReceiving.
        /// </summary>
        public Task ProcessUpdateAsync(Update update, CancellationToken cancellationToken = default)
        {
            BotUpdateDispatcher? dispatcher = _dispatcher;
            if (dispatcher is null)
                throw new InvalidOperationException($"Bot {BotId} is not started.");
            return dispatcher.HandleUpdateAsync(_botClient, update, cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
        }
    }
}
